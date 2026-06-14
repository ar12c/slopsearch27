using System.Numerics;
using System.Runtime.InteropServices;
using System.Collections.Concurrent;
using System.Threading;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
using Spotlight.Core.Ai;
using Spotlight.Core.Settings;
using Spotlight.Shell.App;
using Spotlight.Shell.Input;
using Spotlight.Shell.Interop;
using Spotlight.Shell.Motion;
using Spotlight.Shell.Render;

namespace Spotlight.Shell.Composition;

/// <summary>
/// Hosts a SYSTEM <see cref="Windows.UI.Composition.Compositor"/> inside a transparent,
/// frameless, always-on-top, taskbar-less Win32 window and draws a single rounded
/// "glass" pill via the WGC-capture + HLSL refraction swapchain (<see cref="GlassRenderer"/>).
/// </summary>
internal sealed class CompositorHost : IDisposable
{
    private const string ClassName = "SpotlightSpikeWindow";
    private const int TimerRender = 2;
    private const int HotkeyDump = 1;        // Ctrl+Alt+S -> dump composite preview BMP
    private const int HotkeyToggle = 2;      // Alt+Space  -> summon/hide the overlay

    // Tray icon + its context-menu command ids.
    private const int TrayIconId = 1;
    private const uint TrayCallbackMessage = Win32.WM_APP + 1; // tray -> our WndProc
    private const uint MenuQuit = 1;
    private const uint MenuSummon = 2;

    // The hotkey the settings layer will eventually drive. For now this is the default
    // (Alt+Space) parsed into modifiers+vk; later tasks replace the source string. Kept as a
    // seam so the parse point is obvious.
    private const string DefaultHotkey = "Alt+Space";

    private Win32.WndProc? _wndProcDelegate; // keep alive against GC
    private IntPtr _hwnd;
    private object? _dispatcherController;

    private Compositor? _compositor;
    private DesktopWindowTarget? _target;
    private GlassRenderer? _glassRenderer;

    private bool _visible;                    // overlay summoned (shown) vs hidden
    private bool _hotkeyRegistered;           // Alt+Space toggle registered OK?
    private Win32.NOTIFYICONDATA _trayData;   // kept alive for the lifetime of the tray icon
    private bool _trayAdded;

    // Editable text buffer — owns the query text + caret state while the overlay is shown.
    private readonly TextInputField _inputField = new();

    // Ask-AI orchestration: routes Enter, streams on a background task, exposes rows+state.
    // All mutation happens on this (message) thread via Submit/Cancel/Drain — see the
    // SpotlightViewModel threading contract.
    private readonly SpotlightViewModel _viewModel;
    // Reused buffer mapping App AnswerRow -> Render RenderRow each frame (no per-frame alloc
    // churn beyond the list itself; rebuilt only when there are rows).
    private readonly List<RenderRow> _renderRows = new();

    // ===================== Task 8: in-app settings panel =====================
    // The settings panel is a parallel mode to Ask-AI: while open, the card morphs into the settings
    // panel and key/char input routes to _settingsPanel instead of _inputField. The view model is
    // Idle throughout (its stream is cancelled on open), so the settings morph is driven independently
    // of _viewModel.State by the _settingsOpen edge detector in UpdateBodyGeometry.
    private readonly SettingsPanel _settingsPanel = new();
    private bool _settingsOpen;
    private bool _lastSettingsOpen; // previous-frame _settingsOpen, to detect open/close edges

    // Background /v1/models fetch -> message-thread hand-off. The fetch task enqueues (token, ids);
    // RenderTick dequeues on the message thread and applies only if the token is still current.
    private readonly ConcurrentQueue<(int token, IReadOnlyList<string> ids)> _settingsFetchQueue = new();
    private int _settingsFetchToken;
    private CancellationTokenSource? _settingsFetchCts;
    // Single shared client for background model fetches (one HttpClient) — reused across opens
    // instead of allocating a new AiClient/HttpClient each time settings is opened.
    private readonly AiClient _settingsAiClient = new();

    private int _dumpIndex;
    private bool _vsyncPaced;   // true when the host loop paces on the frame-latency waitable

    // Pill geometry (physical px) so WM_NCHITTEST can map a press to the visible glass.
    private int _pillWidth;
    private int _pillHeight;
    private int _margin;

    // Ask-AI answer-card geometry (physical px). The card sits BELOW the pill with a small
    // gap and is fused to it by the merged-body shader when an answer is shown (Task 5). The
    // window reserves room for a fully-open card so the card region is never clipped.
    private int _cardGap;
    private int _cardHeight;
    private int _winWidth;
    private int _winHeight;

    // ===================== Scale-up morph animation (spec §13.3/§13.4) =====================
    // The card geometry is driven as a Spring/ease animation over time, replacing the old hard
    // on/off gate. The reference of record is web-demo/spotlight-demo.html: a SCALE-UP morph
    // (the smin neck stays disabled — this is NOT a metaball split).
    //
    // Phases:
    //   None         — fully idle/hidden; only the pill renders, card collapsed (cardOpen 0).
    //   LookEntrance — Idle→Looking: the small "Looking into it…" pill POPS in (scale .55→1,
    //                  Spring) below the search bar. cardOpen ramps in; lookToAnswer stays 0.
    //   Morph        — Looking→Streaming: the small pill MORPHS into the answer panel — widens to
    //                  full card width (Spring), grows downward (top edge anchored = top-center
    //                  origin), corner radius eases (~20px→46px, EaseInOut), and the crossfade
    //                  lookToAnswer advances 0→1 (~.2s). The morph "from" is captured at the
    //                  moment of transition so it springs from wherever the entrance had reached.
    //   Tracking     — Streaming/Answered: the card height eases toward the height needed for the
    //                  current row count as rows arrive (animated, not stepped). Full width, 46px.
    //   Collapse     — dismiss→Idle/hidden: width/height shrink back toward the looking pill, fast
    //                  (~.22s), then the card is gone (→None).
    //
    // All timings are demo-derived STARTING POINTS in seconds; the user tunes the final feel from
    // screenshots (§9, §13.5). Spring == cubic-bezier(.32,1.35,.5,1) (the demo's --spring).
    private enum MorphPhase { None, LookEntrance, Morph, Tracking, Collapse }

    // Animation clock. A single Stopwatch gives monotonic seconds on the render thread; we never
    // read wall-clock time (no DST/leap jitter) and never touch it off-thread.
    private readonly System.Diagnostics.Stopwatch _animClock = System.Diagnostics.Stopwatch.StartNew();
    private MorphPhase _phase = MorphPhase.None;
    private float _phaseStartSec;                       // _animClock seconds when _phase began
    private SpotlightState _lastState = SpotlightState.Idle; // to detect transitions each tick

    // Geometry snapshot captured at the START of a phase so springs interpolate FROM wherever the
    // previous phase had reached (no pops when phases chain mid-flight). All in window-centre-origin
    // px to match the shader basis. *_card* are the card rect; cornerR is its corner radius.
    private float _fromCardCenterY, _fromCardHalfX, _fromCardHalfY, _fromCornerR, _fromCardOpen, _fromLookToAnswer;

    // Current eased values produced each tick (also serve as the "from" snapshot source).
    private float _curCardCenterY, _curCardHalfX, _curCardHalfY, _curCornerR, _curCardOpen, _curLookToAnswer;

    // Tracking-phase per-growth-step spring state: when the content height target changes (a new
    // row), the height spring re-seeds from the current value and restarts at _trackStartSec.
    private float _trackTargetHalfY = -1f; // sentinel so the first Tracking frame always seeds
    private float _trackStartSec;

    // --- Phase durations (seconds) — demo transitions, tunable -------------------------------
    private const float LookEntranceDur = 0.34f; // demo: transform .34s spring (pop-in)
    private const float MorphDur        = 0.36f; // demo: width .36s spring (the slowest morph leg)
    private const float MorphRadiusDur  = 0.32f; // demo: border-radius .32s ease
    private const float MorphCrossfade  = 0.20f; // demo: .answer-inner opacity .2s ease
    private const float TrackHeightDur  = 0.32f; // demo: height .32s spring (per-growth-step)
    private const float CollapseDur     = 0.22f; // demo: collapse width→172 height→0 ~.22s

    // --- "Looking into it…" small-pill geometry (physical px) — demo 172x40, scale .55→1 ------
    // These map the demo's CSS-logical px to native physical px as PROPORTIONS of the search bar;
    // the user tunes exact numbers via screenshots. Width is a fraction of the pill width so the
    // small pill reads as a child of the search bar; height is a fixed compact band.
    private const float LookPillWidthFrac = 0.62f;  // small pill width as a fraction of pill width
    private const float LookPillHeight    = 40f;    // small pill height (px, demo 40)
    private const float LookCornerRadius  = 20f;    // small pill corner radius (px, demo ~22 capsule)
    private const float CardFullCornerR   = 46f;    // answer panel corner radius (px, demo 46)
    private const float PopStartScale     = 0.55f;  // demo: transform scale(.55) entrance start

    // Self-driven drag state. We move the window via SetWindowPos instead of handing off to
    // Windows' modal move loop, so the vsync-paced render loop keeps running and the live
    // refraction tracks the cursor at the full refresh rate while dragging. Anchor = the
    // cursor's offset from the window origin (screen px) captured at button-down.
    private bool _dragging;
    private int _dragAnchorX;
    private int _dragAnchorY;

    public IntPtr Hwnd => _hwnd;

    public CompositorHost()
    {
        // Build the Ask-AI view model. SystemPromptProvider loads the bundled prompt; the
        // SettingsService reads %AppData% / OPENAI_API_KEY and DPAPI-decrypts the stored key.
        string? systemPrompt = SystemPromptProvider.Resolve();
        _viewModel = new SpotlightViewModel(new AiClient(), systemPrompt, SettingsService.Load)
        {
            // Submit() invokes this (on the message thread) when the key is missing/invalid; open
            // the settings panel so the user can fix it without leaving the overlay.
            RequestOpenSettings = OpenSettings,
        };
    }

    public void Run(int pillWidth, int pillHeight, int margin, int cardGap, int cardHeight)
    {
        // The window is padded by `margin` on every side so the pill's outer drop shadow has
        // room to render, AND reserves room below the pill for the fully-open answer card
        // (gap + cardHeight). The pill stays pillWidth x pillHeight and top-centred: it is
        // inset by `margin` from the top and horizontally centred, so it occupies the SAME
        // on-screen position whether or not the card is shown. The window simply extends
        // further DOWN to contain the card region.
        int winW = pillWidth + margin * 2;
        int winH = margin + pillHeight + cardGap + cardHeight + margin;

        _pillWidth = pillWidth;
        _pillHeight = pillHeight;
        _margin = margin;
        _cardGap = cardGap;
        _cardHeight = cardHeight;
        _winWidth = winW;
        _winHeight = winH;

        // First-run: drop a settings.json template (defaults, no key) so the file exists for the
        // user to inspect/edit and for the settings panel to write back to (spec §7).
        SettingsService.EnsureTemplate();

        EnsureDispatcherQueue();
        CreateWindow(winW, winH, margin);

        _compositor = new Compositor();
        Log("Created system Windows.UI.Composition.Compositor OK.");

        CreateTarget();
        BuildVisualTree(winW, winH, margin);

        // No auto-close: the overlay persists indefinitely and exits only via the tray Quit
        // item (PostQuitMessage). Rendering is driven by the vsync-paced loop in PumpMessages
        // (or a fallback render timer started there). A short render timer runs only during a
        // drag (WM_LBUTTONDOWN), see WndProc.

        // Make the overlay invisible to its own monitor capture so the WGC backdrop feed
        // doesn't pick up the glass and form a feedback loop.
        if (!Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_EXCLUDEFROMCAPTURE))
            Log($"SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) failed, GetLastError={Marshal.GetLastWin32Error()} (capture feedback possible).");
        else
            Log("WDA_EXCLUDEFROMCAPTURE set; overlay excluded from its own capture.");

        // Because the overlay is excluded from ALL capture (incl. the OS snipping tools),
        // register a global hotkey to dump a pixel-accurate composite preview to a BMP.
        // KEEP this: it is the screenshot tool used for visual hand-offs.
        if (Win32.RegisterHotKey(_hwnd, HotkeyDump, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, Win32.VK_S))
            Log("Global hotkey Ctrl+Alt+S registered -> dumps a composite preview BMP to the Desktop.");
        else
            Log($"RegisterHotKey(Ctrl+Alt+S) failed, GetLastError={Marshal.GetLastWin32Error()} (use the auto-dump instead).");

        // Summon/hide hotkey (default Alt+Space). On failure (already taken) the tray menu can
        // still summon; we log it and carry on.
        (uint mods, uint vk) = ParseHotkey(DefaultHotkey);
        _hotkeyRegistered = Win32.RegisterHotKey(_hwnd, HotkeyToggle, mods | Win32.MOD_NOREPEAT, vk);
        if (_hotkeyRegistered)
            Log($"Global hotkey {DefaultHotkey} registered -> summon/hide the overlay.");
        else
            Log($"RegisterHotKey({DefaultHotkey}) failed, GetLastError={Marshal.GetLastWin32Error()} " +
                "(hotkey likely already taken; use the tray icon to summon).");

        AddTrayIcon();

        // Start summoned (shown + focused). Esc / focus-loss hides; the hotkey or tray toggles.
        Summon();

        Log("Window shown. Pumping messages (persists until tray Quit)...");
        PumpMessages();
    }

    /// <summary>
    /// Parses a simple "Mod+Mod+Key" hotkey string into RegisterHotKey modifiers + virtual key.
    /// Only the keys the default needs are recognised; this is the seam the settings layer will
    /// extend. Unrecognised input falls back to Alt+Space.
    /// </summary>
    private static (uint mods, uint vk) ParseHotkey(string spec)
    {
        uint mods = 0;
        uint vk = Win32.VK_SPACE;
        foreach (string raw in spec.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (raw.ToLowerInvariant())
            {
                case "alt": mods |= Win32.MOD_ALT; break;
                case "ctrl": case "control": mods |= Win32.MOD_CONTROL; break;
                case "shift": mods |= Win32.MOD_SHIFT; break;
                case "space": vk = Win32.VK_SPACE; break;
                default:
                    // Only the default's keys are recognised yet; surface misconfigurations
                    // instead of silently mapping an unknown token to Space.
                    Log($"ParseHotkey: unrecognised key token '{raw}' in \"{spec}\"; falling back to Space.");
                    break;
            }
        }
        if (mods == 0) mods = Win32.MOD_ALT; // never register a modifier-less global hotkey
        return (mods, vk);
    }

    /// <summary>Shows the overlay, brings it to the foreground, takes keyboard focus, and
    /// resumes live capture. Instant: no animation (card-collapse is a later task).</summary>
    private void Summon()
    {
        if (_visible)
            return;
        // Set _visible BEFORE ShowWindow/SetForegroundWindow/SetFocus: those deliver WM_ACTIVATE
        // synchronously, and a WA_INACTIVE arriving mid-call must be able to flip _visible back to
        // false via Hide(). If we set it afterwards, a transient deactivation would leave the
        // window shown but _visible=false, inverting the toggle forever.
        _visible = true;

        // Fresh state on every summon: clear the query buffer + answer rows + state, and reset the
        // morph machine so the next summon shows an empty, idle pill (not the previous query/answer).
        _inputField.Clear();
        _viewModel.Reset();
        ResetMorphState();

        _glassRenderer?.ResumeCapture();
        // Drop the renderer's cached full-monitor capture: the capture session was disposed while
        // hidden, so the cache holds the desktop from BEFORE dismissal. Without this, the first
        // visible frames refract that stale snapshot until the resumed capture produces a fresh
        // frame. Invalidating forces the static fallback for those 1–2 frames instead.
        _glassRenderer?.InvalidateBackdropCache();
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
        Log("Overlay summoned (shown, foreground, focused; state reset; capture resumed + cache invalidated).");
    }

    /// <summary>
    /// Resets the scale-up morph phase machine to fully idle so a fresh summon renders only the
    /// pill (no leftover open or mid-collapse card from the previous session). The card geometry
    /// is re-derived from <see cref="SpotlightState.Idle"/> on the next render tick.
    /// </summary>
    private void ResetMorphState()
    {
        _phase = MorphPhase.None;
        _lastState = SpotlightState.Idle;
        _phaseStartSec = (float)_animClock.Elapsed.TotalSeconds;
        _curCardHalfX = 0f; _curCardHalfY = 0f;
        _curCornerR = LookCornerRadius; _curCardOpen = 0f; _curLookToAnswer = 0f;
        _curCardCenterY = 0f;
        _trackTargetHalfY = -1f;

        // A fresh summon always starts in search mode: close settings and drop any pending model
        // fetch so a stale result can't reopen/repopulate the panel on the next session.
        _settingsOpen = false;
        _lastSettingsOpen = false;
        CancelSettingsFetch();
    }

    /// <summary>Hides the overlay (SW_HIDE — no close) and pauses live capture to save battery.
    /// Card-collapse animation is a later task; for now this is an instant hide.</summary>
    private void Hide()
    {
        if (!_visible)
            return;
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        _glassRenderer?.PauseCapture();
        // Cancel any in-flight Ask-AI stream (message thread) so a dismissed query stops
        // streaming and its CTS is disposed.
        _viewModel.Cancel();
        _visible = false;
        Log("Overlay hidden (SW_HIDE; capture paused).");
    }

    /// <summary>Hotkey/tray toggle: hide if visible, summon if hidden.</summary>
    private void Toggle()
    {
        if (_visible) Hide();
        else Summon();
    }

    // ===================== Task 8: settings open/close + model fetch =====================

    // Fraction of the reserved card height the settings panel occupies. Enough for 3 fields + a
    // short model list + the save/cancel hint. Tunable — the user calibrates via screenshots.
    private const float SettingsPanelHeightFrac = 0.92f; // tunable

    /// <summary>
    /// Opens the settings panel: cancels any in-flight Ask-AI stream, loads current settings into the
    /// panel, kicks off a background /v1/models fetch, and flips <see cref="_settingsOpen"/> so the
    /// card morphs into the panel (driven by the settings edge detector in UpdateBodyGeometry).
    /// Called on the message thread (from the gear click or the view model's RequestOpenSettings).
    /// </summary>
    private void OpenSettings()
    {
        if (_settingsOpen)
            return;

        // Stop any streaming answer; the panel takes over the card. The view model goes Idle, so the
        // settings morph runs independently of _viewModel.State.
        _viewModel.Cancel();

        SettingsModel current = SettingsService.Load();
        _settingsPanel.LoadFrom(current);
        StartSettingsFetch(current);

        _settingsOpen = true;
        Log("Settings panel opened.");
    }

    /// <summary>
    /// Closes the settings panel. When <paramref name="save"/> is true the panel is validated first:
    /// on success it is persisted via <see cref="SettingsService.Save"/> and the panel closes; on
    /// failure the panel's notice is set (by Validate) and it stays open so the user can fix it.
    /// Esc passes save:false (discard) and never hides the window. Called on the message thread.
    /// </summary>
    private void CloseSettings(bool save)
    {
        if (!_settingsOpen)
            return;

        if (save)
        {
            SettingsModel baseline = SettingsService.Load();
            IReadOnlyList<string> errors = _settingsPanel.Validate(baseline); // sets Notice on error
            if (errors.Count > 0)
            {
                Log($"Settings not saved: {errors[0]}");
                return; // keep the panel open; the notice shows why.
            }

            bool ok = SettingsService.Save(_settingsPanel.ToModel(baseline));
            if (!ok)
            {
                _settingsPanel.SetNotice("Couldn't save settings — check the log.");
                return; // keep open so the user sees the failure.
            }
            Log("Settings saved.");
        }

        CancelSettingsFetch();
        _settingsOpen = false;
    }

    /// <summary>
    /// Bumps the fetch token, captures it, and kicks off a background <c>ListModelsAsync</c> against
    /// the just-loaded settings. The task only ENQUEUES its result — RenderTick applies it on the
    /// message thread (the single mutator of panel state), respecting the threading contract.
    /// </summary>
    private void StartSettingsFetch(SettingsModel settings)
    {
        CancelSettingsFetch();
        int token = ++_settingsFetchToken;
        var cts = new CancellationTokenSource();
        _settingsFetchCts = cts;
        CancellationToken ct = cts.Token;

        var endpoint = new AiEndpoint(settings.BaseUrl, settings.Model, settings.ApiKey ?? string.Empty);

        _ = Task.Run(async () =>
        {
            // ListModelsAsync is no-throw (returns empty on any failure), but guard anyway so a
            // background exception never tears down the process.
            IReadOnlyList<string> ids;
            try
            {
                ids = await _settingsAiClient.ListModelsAsync(endpoint, ct).ConfigureAwait(false);
            }
            catch
            {
                ids = Array.Empty<string>();
            }
            _settingsFetchQueue.Enqueue((token, ids));
        });
    }

    /// <summary>Cancels + disposes any pending model fetch (deferred dispose like the view model).</summary>
    private void CancelSettingsFetch()
    {
        var old = _settingsFetchCts;
        _settingsFetchCts = null;
        if (old is not null)
        {
            old.Cancel();
            _ = Task.Run(() => { try { old.Dispose(); } catch { } });
        }
    }

    /// <summary>
    /// Adds a notification-area (tray) icon whose context menu has Summon + Quit. The tray icon
    /// is the guaranteed way to summon the overlay and the only way to fully exit the app.
    /// </summary>
    private void AddTrayIcon()
    {
        _trayData = new Win32.NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<Win32.NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = TrayIconId,
            uFlags = Win32.NIF_MESSAGE | Win32.NIF_ICON | Win32.NIF_TIP,
            uCallbackMessage = TrayCallbackMessage,
            hIcon = Win32.LoadIcon(IntPtr.Zero, (IntPtr)Win32.IDI_APPLICATION),
            szTip = "Spotlight — Ask AI (Alt+Space)",
        };
        _trayAdded = Win32.Shell_NotifyIcon(Win32.NIM_ADD, ref _trayData);
        if (_trayAdded)
            Log("Tray icon added (right-click: Summon / Quit).");
        else
            Log($"Shell_NotifyIcon(NIM_ADD) failed, GetLastError={Marshal.GetLastWin32Error()} " +
                "(no tray icon; summon via the hotkey).");
    }

    private void RemoveTrayIcon()
    {
        if (!_trayAdded)
            return;
        Win32.Shell_NotifyIcon(Win32.NIM_DELETE, ref _trayData);
        _trayAdded = false;
    }

    /// <summary>Shows the tray context menu at the cursor and acts on the chosen command.</summary>
    private void ShowTrayMenu()
    {
        IntPtr menu = Win32.CreatePopupMenu();
        if (menu == IntPtr.Zero)
            return;
        try
        {
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr)MenuSummon, "Summon");
            Win32.AppendMenu(menu, Win32.MF_STRING, (UIntPtr)MenuQuit, "Quit");

            // TrackPopupMenu requires the owner window to be foreground or the menu won't
            // dismiss correctly on click-away.
            Win32.SetForegroundWindow(_hwnd);
            if (!Win32.GetCursorPos(out var pt))
                return;
            int cmd = Win32.TrackPopupMenu(
                menu, Win32.TPM_RIGHTBUTTON | Win32.TPM_RETURNCMD, pt.X, pt.Y, 0, _hwnd, IntPtr.Zero);
            HandleCommand((uint)cmd);
        }
        finally
        {
            Win32.DestroyMenu(menu);
        }
    }

    /// <summary>Dispatches a menu command (from the tray menu or WM_COMMAND).</summary>
    private void HandleCommand(uint id)
    {
        switch (id)
        {
            case MenuSummon:
                Summon();
                break;
            case MenuQuit:
                Log("Quit chosen; exiting.");
                Win32.PostQuitMessage(0);
                break;
        }
    }

    private void EnsureDispatcherQueue()
    {
        // A Compositor requires a DispatcherQueue on the current thread.
        var options = new Win32.DispatcherQueueOptions
        {
            dwSize = Marshal.SizeOf<Win32.DispatcherQueueOptions>(),
            threadType = Win32.DISPATCHERQUEUE_THREAD_TYPE.DQTYPE_THREAD_CURRENT,
            apartmentType = Win32.DISPATCHERQUEUE_THREAD_APARTMENTTYPE.DQTAT_COM_STA
        };
        int hr = Win32.CreateDispatcherQueueController(options, out _dispatcherController);
        if (hr < 0)
            throw new COMException("CreateDispatcherQueueController failed", hr);
        Log("DispatcherQueueController created OK.");
    }

    private void CreateWindow(int width, int height, int topInset)
    {
        var hInstance = Win32.GetModuleHandle(null);

        _wndProcDelegate = WndProc;
        var wc = new Win32.WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<Win32.WNDCLASSEX>(),
            style = Win32.CS_HREDRAW | Win32.CS_VREDRAW,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInstance,
            // No background brush => no GDI fill => fully transparent where the
            // composition tree doesn't draw (combined with WS_EX_NOREDIRECTIONBITMAP).
            hbrBackground = IntPtr.Zero,
            lpszClassName = Marshal.StringToHGlobalUni(ClassName)
        };
        ushort atom = Win32.RegisterClassEx(ref wc);
        if (atom == 0)
            throw new InvalidOperationException(
                $"RegisterClassEx failed, GetLastError={Marshal.GetLastWin32Error()}");
        Log($"Window class registered, atom={atom}.");

        // Center horizontally on the primary monitor; sit in the upper third like Spotlight.
        // Physical pixels (the process is Per-Monitor-V2 DPI-aware) so this matches the WGC
        // capture coordinate space the refraction crop is computed in.
        int screenW = Win32.GetSystemMetrics(Win32.SM_CXSCREEN);
        int screenH = Win32.GetSystemMetrics(Win32.SM_CYSCREEN);
        int x = (screenW - width) / 2;
        // Shift up by the margin so the PILL (not the padded window) sits in the upper third.
        int y = Math.Max(0, screenH / 5 - topInset);

        int exStyle = Win32.WS_EX_NOREDIRECTIONBITMAP | Win32.WS_EX_TOPMOST | Win32.WS_EX_TOOLWINDOW;
        int style = Win32.WS_POPUP;

        _hwnd = Win32.CreateWindowExAtom(
            exStyle, (IntPtr)atom, "Spotlight Spike", style,
            x, y, width, height, IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException(
                $"CreateWindowEx failed, GetLastError={Marshal.GetLastWin32Error()}");
        Log($"Transparent topmost frameless HWND created: 0x{_hwnd:X}");
    }

    private void CreateTarget()
    {
        // Get ICompositorDesktopInterop off the Compositor and bind it to our HWND.
        var interop = _compositor!.As<ICompositorDesktopInterop>();
        interop.CreateDesktopWindowTarget(_hwnd, true, out IntPtr rawTarget);
        _target = MarshalInspectable<DesktopWindowTarget>.FromAbi(rawTarget);
        Marshal.Release(rawTarget);
        Log("ICompositorDesktopInterop.CreateDesktopWindowTarget(isTopmost:true) OK.");
    }

    private void BuildVisualTree(int width, int height, int margin)
    {
        var root = _compositor!.CreateContainerVisual();
        root.RelativeSizeAdjustment = Vector2.One;
        _target!.Root = root;

        var glass = _compositor.CreateSpriteVisual();
        glass.Size = new Vector2(width, height);

        // Render the glass into a swapchain that covers the WHOLE window (pill + card region)
        // and bridge it into Composition. The WGC backdrop crop now covers the whole window
        // too (offset 0,0), so the card lenses real desktop content rather than black — hence
        // the crop offset is zero (it was `margin` when the window was pill-sized).
        _glassRenderer = new GlassRenderer(width, height, _hwnd, 0, 0);
        _glassRenderer.Initialize(_compositor);
        glass.Brush = _compositor.CreateSurfaceBrush(_glassRenderer.Surface);

        // Center the pill in the window.
        glass.AnchorPoint = new Vector2(0.5f, 0.5f);
        glass.RelativeOffsetAdjustment = new Vector3(0.5f, 0.5f, 0f);

        root.Children.InsertAtTop(glass);
        Log("Visual tree built: glass-pill brush attached to DesktopWindowTarget root.");
    }

    /// <summary>
    /// Drains queued stream events into the view model (message thread) and renders one frame
    /// with the current query text + answer rows. Single render entry point so the drain always
    /// happens immediately before the draw, on this thread.
    /// </summary>
    private void RenderTick()
    {
        _viewModel.Drain();

        // Apply any completed model fetch on the message thread (the single mutator of panel state).
        // Only the latest fetch's result is honoured, and only while settings is still open.
        while (_settingsFetchQueue.TryDequeue(out var fetched))
        {
            if (fetched.token == _settingsFetchToken && _settingsOpen)
            {
                string? notice = fetched.ids.Count == 0
                    ? "Couldn't reach /v1/models — using saved model."
                    : null;
                _settingsPanel.SetModels(fetched.ids, notice);
            }
        }

        IReadOnlyList<AnswerRow> rows = _viewModel.Rows;
        _renderRows.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            AnswerRow r = rows[i];
            _renderRows.Add(new RenderRow(r.Text, r.IsError, r.IsCitation));
        }

        // Advance the scale-up morph phase machine and feed the eased card geometry to the
        // shader. Coordinates are render-target pixels with the ORIGIN AT THE WINDOW CENTRE (the
        // basis the shader uses: p = uv*size - size/2). The pill stays top-centred and unmoved;
        // the card below it animates (Looking pop-in → morph → height-tracking → collapse). See
        // UpdateBodyGeometry for the phase machine.
        UpdateBodyGeometry();

        // Hand the settings draw state to the renderer (built fresh each frame from the panel, with
        // the API key masked to dots so the renderer never sees the plaintext key).
        if (_glassRenderer is not null)
        {
            _glassRenderer.SettingsMode = _settingsOpen;
            if (_settingsOpen)
                _glassRenderer.SettingsViewState = BuildSettingsView();
        }

        _glassRenderer?.RenderFrame(_inputField.Text, _inputField.CaretIndex, _renderRows);
    }

    /// <summary>
    /// Builds a Render-side <see cref="ForegroundOverlay.SettingsView"/> snapshot from the App-layer
    /// <see cref="_settingsPanel"/>. The API key is masked to dots HERE so the renderer/overlay never
    /// receive the plaintext key (keeps the App→Render decoupling + the key off the render path).
    /// </summary>
    private ForegroundOverlay.SettingsView BuildSettingsView()
    {
        string apiKeyMasked = new string('•', _settingsPanel.ApiKeyField.Text.Length);
        return new ForegroundOverlay.SettingsView(
            _settingsPanel.BaseUrlField.Text,
            _settingsPanel.BaseUrlField.CaretIndex,
            _settingsPanel.Focused == SettingsPanel.Field.BaseUrl,
            apiKeyMasked,
            _settingsPanel.ApiKeyField.CaretIndex,
            _settingsPanel.Focused == SettingsPanel.Field.ApiKey,
            _settingsPanel.Models,
            _settingsPanel.SelectedModel,
            _settingsPanel.Focused == SettingsPanel.Field.Model,
            _settingsPanel.Notice);
    }

    /// <summary>
    /// Advances the scale-up morph phase machine and feeds the eased card geometry to the shader.
    /// Runs once per render tick on the message/render thread (no new threads; the SpringEvaluator
    /// calls are static + allocation-free, so the hot path stays clean).
    ///
    /// <para>Coordinates are render-target pixels with the ORIGIN AT THE WINDOW CENTRE — the basis
    /// the shader uses (p = uv*size - size/2; y grows DOWNWARD). The pill stays top-centred and
    /// unmoved; only the card animates below it. Top-center growth is preserved by deriving the
    /// card centre from a fixed TOP edge plus the (animated) half-height.</para>
    /// </summary>
    private void UpdateBodyGeometry()
    {
        if (_glassRenderer is null)
            return;

        float halfW = _winWidth * 0.5f;
        float halfH = _winHeight * 0.5f;

        // ---- Pill: top-centred, inset by `margin`; never animated. -------------------------
        var pillCenter = new Vector2(0f, (_margin + _pillHeight * 0.5f) - halfH);
        var pillHalf   = new Vector2(_pillWidth * 0.5f, _pillHeight * 0.5f);

        // ---- Static layout reference values (window-centre-origin px). ---------------------
        // The card's TOP edge is fixed at pill-bottom + gap; the card grows DOWNWARD from there,
        // so the top edge is the morph's transform-origin (top center). Both the small looking
        // pill and the full answer card share this same top edge.
        float cardTopY  = (_margin + _pillHeight + _cardGap) - halfH;   // fixed top edge
        float fullHalfX = _pillWidth * 0.5f;                            // answer card = pill width

        // Height the answer card needs for the CURRENT row count (animated toward in Tracking).
        // Falls back to the reserved _cardHeight when there are no rows yet (e.g. just-streaming).
        float contentHalfY = ComputeContentHalfHeight();

        // Small "Looking into it…" pill geometry (the morph's start shape).
        float lookHalfX = (_pillWidth * LookPillWidthFrac) * 0.5f;
        float lookHalfY = LookPillHeight * 0.5f;

        // ---- Detect view-model state transitions and (re)start phases. ---------------------
        SpotlightState state = _viewModel.State;
        float now = (float)_animClock.Elapsed.TotalSeconds;

        // Settings open/close drives the SAME scale-up morph, but independently of _viewModel.State
        // (which is Idle while settings is open). On an OPEN edge we snapshot + start Morph (it hands
        // off to Tracking, which holds the fixed settings half-height); on a CLOSE edge we Collapse.
        // The settings edge takes priority over view-model transitions while open.
        if (_settingsOpen != _lastSettingsOpen)
        {
            SnapshotFrom();
            _phaseStartSec = now;
            _phase = _settingsOpen ? MorphPhase.Morph : MorphPhase.Collapse;
            _trackTargetHalfY = -1f; // force the first Tracking frame to seed its height spring
            _lastSettingsOpen = _settingsOpen;
            // Keep _lastState in sync so a stale view-model edge doesn't fire on the next frame.
            _lastState = state;
        }
        else if (!_settingsOpen && state != _lastState)
        {
            HandleStateTransition(_lastState, state, now);
            _lastState = state;
        }

        // ---- Evaluate the active phase into _cur* (eased, window-centre-origin px). ---------
        float elapsed = now - _phaseStartSec;
        EvaluatePhase(state, elapsed, cardTopY, fullHalfX, contentHalfY, lookHalfX, lookHalfY);

        // ---- Hand the eased geometry to the renderer. --------------------------------------
        // Derive the card centre from the FIXED top edge + the eased half-height so the top stays
        // anchored (transform-origin: top center) as the card grows/shrinks. _curCardCenterY is
        // recomputed here rather than eased directly so anchoring is exact every frame.
        float cardCenterY = cardTopY + _curCardHalfY;
        var cardCenter = new Vector2(0f, cardCenterY);
        var cardHalf   = new Vector2(_curCardHalfX, _curCardHalfY);

        bool inLooking = _phase == MorphPhase.LookEntrance
                         || (_phase == MorphPhase.Morph && _curLookToAnswer < 1f);

        _glassRenderer.SetBodyGeometry(
            pillCenter, pillHalf,
            cardCenter, cardHalf,
            _curCornerR, _curCardOpen, _curLookToAnswer, inLooking);
    }

    /// <summary>
    /// Reacts to a view-model state change by starting the appropriate morph phase and snapshotting
    /// the current eased geometry as the spring's "from" so chained phases never pop. Called once
    /// per state change (the caller guards on state != _lastState).
    /// </summary>
    private void HandleStateTransition(SpotlightState from, SpotlightState to, float now)
    {
        // Snapshot wherever the animation currently is, so the new phase springs FROM here.
        SnapshotFrom();
        _phaseStartSec = now;

        switch (to)
        {
            case SpotlightState.Looking:
                // Idle→Looking: the small pill pops in (scale .55→1).
                _phase = MorphPhase.LookEntrance;
                break;

            case SpotlightState.Streaming:
                // Looking→Streaming (first token): morph the small pill into the answer panel.
                _phase = MorphPhase.Morph;
                break;

            case SpotlightState.Answered:
            case SpotlightState.Error:
                // Stream finished / errored. If we never went through Morph (e.g. an error fired
                // straight from Looking), start the morph so the panel still opens; otherwise keep
                // tracking the final content height.
                _phase = (from == SpotlightState.Looking) ? MorphPhase.Morph : MorphPhase.Tracking;
                break;

            case SpotlightState.Idle:
            default:
                // Dismiss/collapse — shrink the card back toward the pill, fast.
                _phase = (from == SpotlightState.Idle) ? MorphPhase.None : MorphPhase.Collapse;
                break;
        }

        // Reset the Tracking re-seed sentinel for every phase EXCEPT Tracking itself, so the first
        // Tracking frame (whether entered directly here or via the Morph handoff) always seeds its
        // height spring from the current value rather than a stale target from a previous query.
        if (_phase != MorphPhase.Tracking)
            _trackTargetHalfY = -1f;
    }

    /// <summary>Captures the current eased geometry as the next phase's spring origin.</summary>
    private void SnapshotFrom()
    {
        _fromCardHalfX     = _curCardHalfX;
        _fromCardHalfY     = _curCardHalfY;
        _fromCornerR       = _curCornerR;
        _fromCardOpen      = _curCardOpen;
        _fromLookToAnswer  = _curLookToAnswer;
        _fromCardCenterY   = _curCardCenterY;
    }

    /// <summary>
    /// Produces the eased card half-extents / corner radius / cardOpen / lookToAnswer for the
    /// current phase + elapsed time into the _cur* fields. Pure interpolation — no clock reads.
    /// </summary>
    private void EvaluatePhase(SpotlightState state, float elapsed,
                               float cardTopY, float fullHalfX, float contentHalfY,
                               float lookHalfX, float lookHalfY)
    {
        switch (_phase)
        {
            case MorphPhase.None:
                // Fully idle/hidden: card absent. Only the pill renders.
                _curCardHalfX = 0f; _curCardHalfY = 0f;
                _curCornerR = LookCornerRadius; _curCardOpen = 0f; _curLookToAnswer = 0f;
                break;

            case MorphPhase.LookEntrance:
            {
                // Small pill pops in: scale .55→1 (Spring) on a fixed lookHalfX×lookHalfY box,
                // opacity (cardOpen) eases in faster (~opacity .18s). lookToAnswer stays 0.
                float scale = SpringEvaluator.Value(PopStartScale, 1f, elapsed, LookEntranceDur, Curve.Spring);
                _curCardHalfX = lookHalfX * scale;
                _curCardHalfY = lookHalfY * scale;
                _curCornerR   = LookCornerRadius;
                _curCardOpen  = SpringEvaluator.Value(_fromCardOpen, 1f, elapsed, 0.18f, Curve.EaseOut);
                _curLookToAnswer = 0f;
                break;
            }

            case MorphPhase.Morph:
            {
                // Small pill → answer panel: width springs to full, height springs to content
                // (top-anchored), corner radius eases to 46, crossfade lookToAnswer advances 0→1.
                _curCardHalfX = SpringEvaluator.Value(_fromCardHalfX, fullHalfX, elapsed, MorphDur, Curve.Spring);
                _curCardHalfY = SpringEvaluator.Value(_fromCardHalfY, MathF.Max(contentHalfY, lookHalfY), elapsed, MorphDur, Curve.Spring);
                _curCornerR   = SpringEvaluator.Value(_fromCornerR, CardFullCornerR, elapsed, MorphRadiusDur, Curve.EaseInOut);
                _curCardOpen  = 1f;
                _curLookToAnswer = SpringEvaluator.Value(_fromLookToAnswer, 1f, elapsed, MorphCrossfade, Curve.EaseInOut);

                // When the morph completes, hand off to Tracking so later rows keep growing it.
                if (elapsed >= MorphDur)
                {
                    SnapshotFrom();
                    _phase = MorphPhase.Tracking;
                    _phaseStartSec += MorphDur; // keep the clock continuous (no extra elapsed jump)
                    _trackTargetHalfY = -1f;    // force the first Tracking frame to seed its spring
                }
                break;
            }

            case MorphPhase.Tracking:
            {
                // Full-width answer panel; height eases toward the current content height as rows
                // arrive (animated, not stepped). Width/corner are already settled. If the target
                // height changed since the phase began (a new row), re-seed the spring from current.
                float targetHalfY = MathF.Max(contentHalfY, lookHalfY);
                if (MathF.Abs(targetHalfY - _trackTargetHalfY) > 0.5f)
                {
                    // New growth step: re-anchor the spring from where we are now.
                    _fromCardHalfY = _curCardHalfY;
                    _trackTargetHalfY = targetHalfY;
                    _trackStartSec = (float)_animClock.Elapsed.TotalSeconds;
                }
                float te = (float)_animClock.Elapsed.TotalSeconds - _trackStartSec;
                _curCardHalfX = fullHalfX;
                _curCardHalfY = SpringEvaluator.Value(_fromCardHalfY, _trackTargetHalfY, te, TrackHeightDur, Curve.Spring);
                _curCornerR   = CardFullCornerR;
                _curCardOpen  = 1f;
                _curLookToAnswer = 1f;
                break;
            }

            case MorphPhase.Collapse:
            {
                // Reverse: shrink width/height back toward the small looking pill, then gone.
                _curCardHalfX = SpringEvaluator.Value(_fromCardHalfX, 0f, elapsed, CollapseDur, Curve.EaseInOut);
                _curCardHalfY = SpringEvaluator.Value(_fromCardHalfY, 0f, elapsed, CollapseDur, Curve.EaseInOut);
                _curCornerR   = SpringEvaluator.Value(_fromCornerR, LookCornerRadius, elapsed, CollapseDur, Curve.EaseInOut);
                _curCardOpen  = SpringEvaluator.Value(_fromCardOpen, 0f, elapsed, CollapseDur, Curve.EaseInOut);
                _curLookToAnswer = SpringEvaluator.Value(_fromLookToAnswer, 0f, elapsed, MorphCrossfade, Curve.EaseInOut);
                if (elapsed >= CollapseDur)
                {
                    _phase = MorphPhase.None;
                    _curCardHalfX = 0f; _curCardHalfY = 0f; _curCardOpen = 0f; _curLookToAnswer = 0f;
                }
                break;
            }
        }

        // Record the anchored card-centre Y for the next SnapshotFrom (top-center growth).
        _curCardCenterY = cardTopY + _curCardHalfY;
    }

    /// <summary>
    /// The card half-height (px) needed to hold the current answer rows, in window-centre-origin
    /// units. Uses the reserved <see cref="_cardHeight"/> as the full target; until per-row metrics
    /// exist (Task 6 owns row layout), it scales the reserved height by how many rows are present
    /// vs. a nominal capacity, so the panel visibly grows as rows stream in without overshooting
    /// the reserved (and window-clipped) card region. Never returns more than the reserved height.
    /// </summary>
    private float ComputeContentHalfHeight()
    {
        float fullHalfY = _cardHeight * 0.5f;

        // Settings panel: a fixed half-height (3 fields + a short model list + the hint), regardless
        // of the answer-row count. Capped at the reserved card region so it is never window-clipped.
        if (_settingsOpen)
            return MathF.Min(fullHalfY, fullHalfY * SettingsPanelHeightFrac);

        int rows = _renderRows.Count;
        if (rows <= 0)
            return fullHalfY * 0.35f; // a compact panel the instant streaming starts (pre-rows)

        // Nominal rows that fill the reserved card. Tunable; the user calibrates via screenshots.
        const int NominalRowCapacity = 8;
        float frac = MathF.Min(1f, rows / (float)NominalRowCapacity);
        // Floor so even one row shows a readable panel; ceil at the reserved height (window clip).
        float halfY = fullHalfY * MathF.Max(0.35f, frac);
        return MathF.Min(fullHalfY, halfY);
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_NCHITTEST:
                // Click-anywhere drag: a press on the visible pill is reported as HTCLIENT so we
                // receive WM_LBUTTONDOWN/MOUSEMOVE/UP and move the window OURSELVES. We must NOT
                // return HTCAPTION — that hands off to Windows' built-in modal move loop, which
                // pumps its own messages and suspends our vsync-paced render loop, making the live
                // refraction judder while dragging. Presses on the invisible shadow margin fall
                // through (HTTRANSPARENT) to whatever is behind the overlay.
                return (IntPtr)HitTest(lParam);
            case Win32.WM_LBUTTONDOWN:
            {
                // lParam packs the cursor position in CLIENT px (signed low/high words) — directly
                // comparable to the target px the gear/card rects are expressed in.
                long lpd = lParam.ToInt64();
                int cx = (short)(lpd & 0xFFFF);
                int cy = (short)((lpd >> 16) & 0xFFFF);

                // Gear click → toggle settings (open if closed, close-without-saving if open). Never
                // starts a drag.
                if (_glassRenderer is not null && PointInRect(cx, cy, _glassRenderer.GearRectPx))
                {
                    if (_settingsOpen) CloseSettings(save: false);
                    else               OpenSettings();
                    return IntPtr.Zero;
                }

                // While settings is open, a click inside the panel focuses the field/model under the
                // cursor (no drag). Clicks outside the panel fall through to the drag below.
                if (_settingsOpen && _glassRenderer is not null
                    && HandleSettingsClick(cx, cy))
                {
                    return IntPtr.Zero;
                }

                // Begin a self-driven drag. Anchor = cursor offset within the window (screen px).
                // Capturing the mouse keeps move/up events flowing even if the cursor briefly
                // outruns the window during a fast drag.
                if (Win32.GetCursorPos(out var down) && Win32.GetWindowRect(_hwnd, out var startRect))
                {
                    _dragging = true;
                    _dragAnchorX = down.X - startRect.Left;
                    _dragAnchorY = down.Y - startRect.Top;
                    Win32.SetCapture(_hwnd);
                }
                return IntPtr.Zero;
            }
            case Win32.WM_MOUSEMOVE:
                // Reposition with SetWindowPos (no modal loop). The vsync-paced loop in
                // PumpMessages keeps running, so the glass tracks the cursor and refracts live
                // desktop content at the full refresh rate throughout the drag. The pill is kept
                // fully on its monitor so the pill-sized crop never detaches from live content.
                if (_dragging && Win32.GetCursorPos(out var move))
                {
                    ClampPillOrigin(move.X - _dragAnchorX, move.Y - _dragAnchorY,
                        out int newLeft, out int newTop);
                    Win32.SetWindowPos(_hwnd, IntPtr.Zero, newLeft, newTop, 0, 0,
                        Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                }
                return IntPtr.Zero;
            case Win32.WM_LBUTTONUP:
                if (_dragging)
                {
                    _dragging = false;
                    Win32.ReleaseCapture();
                }
                return IntPtr.Zero;
            case Win32.WM_CAPTURECHANGED:
                // Capture was taken from us (another window grabbed it) — stop dragging.
                _dragging = false;
                return IntPtr.Zero;
            case Win32.WM_TIMER:
                int timerId = (int)wParam;
                if (timerId == TimerRender)
                {
                    RenderTick();
                    // Automatic preview dump disabled — press Ctrl+Alt+S to dump on demand.
                    return IntPtr.Zero;
                }
                return IntPtr.Zero;
            case Win32.WM_KEYDOWN:
            {
                int vk = (int)wParam;
                bool ctrl = (Win32.GetKeyState(Win32.VK_CONTROL) & 0x8000) != 0;

                // ---- Settings mode: route input to the panel (NOT the query field). ----------
                if (_settingsOpen)
                {
                    if (vk == Win32.VK_ESCAPE)
                    {
                        CloseSettings(save: false); // discard; do NOT hide the window.
                        return IntPtr.Zero;
                    }
                    if (vk == Win32.VK_RETURN)
                    {
                        CloseSettings(save: true);  // validate + persist (stays open on error).
                        return IntPtr.Zero;
                    }
                    // Tab / Up / Down / Backspace / Delete / arrows / Ctrl+A,C,V → focused field.
                    _settingsPanel.HandleKey(vk, ctrl);
                    return IntPtr.Zero;
                }

                // Esc hides the overlay (does NOT exit; the app exits only via tray Quit).
                if (vk == Win32.VK_ESCAPE)
                {
                    Hide();
                    return IntPtr.Zero;
                }
                if (_visible)
                {
                    if (ctrl)
                    {
                        // Ctrl+A / Ctrl+C / Ctrl+V — only when Ctrl is held.
                        if      (vk == Win32.VK_A) { _inputField.SelectAll();      return IntPtr.Zero; }
                        else if (vk == Win32.VK_C) { _inputField.CopySelection();  return IntPtr.Zero; }
                        else if (vk == Win32.VK_V) { _inputField.Paste();          return IntPtr.Zero; }
                    }
                    else
                    {
                        // Navigation / deletion keys (not Ctrl-modified).
                        if      (vk == Win32.VK_BACK)   { _inputField.Backspace(); return IntPtr.Zero; }
                        else if (vk == Win32.VK_DELETE) { _inputField.Delete();    return IntPtr.Zero; }
                        else if (vk == Win32.VK_LEFT)   { _inputField.MoveLeft();  return IntPtr.Zero; }
                        else if (vk == Win32.VK_RIGHT)  { _inputField.MoveRight(); return IntPtr.Zero; }
                        else if (vk == Win32.VK_HOME)   { _inputField.MoveHome();  return IntPtr.Zero; }
                        else if (vk == Win32.VK_END)    { _inputField.MoveEnd();   return IntPtr.Zero; }
                        else if (vk == Win32.VK_RETURN)
                        {
                            // Submit the query: route + validate + start the background stream.
                            // All view-model mutation stays on this message thread.
                            _viewModel.Submit(_inputField.Text);
                            return IntPtr.Zero;
                        }
                    }
                }
                break;
            }

            case Win32.WM_CHAR:
            {
                // WM_CHAR delivers translated Unicode code units (UTF-16). Filter:
                //   - codepoints < 0x20 are control characters (Backspace=0x08, Enter=0x0D,
                //     Tab=0x09, etc.) — already handled via WM_KEYDOWN or not handled at all.
                //   - Surrogate pairs (0xD800–0xDFFF) — rare; skip for v1 (no IME, no emoji).
                char ch = (char)(uint)wParam;
                if (_visible && ch >= 0x20 && (ch < 0xD800 || ch > 0xDFFF))
                {
                    if (_settingsOpen)
                        _settingsPanel.InsertChar(ch);
                    else
                        _inputField.InsertText(ch.ToString());
                }
                return IntPtr.Zero;
            }
            case Win32.WM_ACTIVATE:
                // Focus-loss hides the overlay. The low word of wParam is the activation state;
                // WA_INACTIVE means another window took focus. Ignore while dragging (we hold
                // capture, not focus changes) — a drag never deactivates us anyway.
                if (((int)wParam & 0xFFFF) == Win32.WA_INACTIVE)
                {
                    Hide();
                    return IntPtr.Zero;
                }
                break;
            case Win32.WM_HOTKEY:
                if ((int)wParam == HotkeyDump)
                    DumpPreview();
                else if ((int)wParam == HotkeyToggle)
                    Toggle();
                return IntPtr.Zero;
            case TrayCallbackMessage:
                // The tray icon's callback packs the originating mouse message in the low word
                // of lParam. Right-click (or left-click) opens the context menu.
                uint ev = (uint)((long)lParam & 0xFFFF);
                if (ev == Win32.WM_RBUTTONUP_TRAY || ev == Win32.WM_LBUTTONUP_TRAY)
                    ShowTrayMenu();
                return IntPtr.Zero;
            case Win32.WM_COMMAND:
                HandleCommand((uint)((long)wParam & 0xFFFF));
                return IntPtr.Zero;
            case Win32.WM_CLOSE:
                // While visible, a close request just hides (real exit is the tray Quit). But an
                // EXTERNAL WM_CLOSE while hidden (logoff/WM_ENDSESSION, polite taskkill) must be
                // allowed to tear the window down, or it never reaches WM_DESTROY/PostQuitMessage
                // and the message loop hangs. Hide() no-ops when hidden, so destroy explicitly.
                if (_visible) Hide();
                else Win32.DestroyWindow(hWnd);
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
                RemoveTrayIcon();
                Win32.UnregisterHotKey(hWnd, HotkeyDump);
                if (_hotkeyRegistered)
                    Win32.UnregisterHotKey(hWnd, HotkeyToggle);
                Win32.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Win32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Maps a WM_NCHITTEST screen point to HTCLIENT when it lands on the visible pill (so we
    /// receive client mouse messages and run our own non-modal drag) or HTTRANSPARENT when it
    /// lands on the invisible shadow margin (so the click passes through).
    /// </summary>
    private int HitTest(IntPtr lParam)
    {
        // lParam packs the cursor position in SCREEN coords as two signed 16-bit words.
        long lp = lParam.ToInt64();
        int x = (short)(lp & 0xFFFF);
        int y = (short)((lp >> 16) & 0xFFFF);

        if (!Win32.GetWindowRect(_hwnd, out var win))
            return Win32.HTCLIENT;

        // The pill is centred in the padded window, inset by `_margin` on every side.
        int left = win.Left + _margin;
        int top = win.Top + _margin;
        int right = left + _pillWidth;
        int bottom = top + _pillHeight;

        bool onPill = x >= left && x < right && y >= top && y < bottom;
        if (onPill)
            return Win32.HTCLIENT;

        // While settings is open, the card region (the panel) must also receive client mouse
        // messages so field/model clicks land. Map the renderer's card rect (target px == client px)
        // into screen px via the window origin.
        if (_settingsOpen && _glassRenderer is not null)
        {
            (float cl, float ct, float cw, float chh) = _glassRenderer.CardRectPx;
            if (cw > 1f && chh > 1f)
            {
                int cardLeft   = win.Left + (int)cl;
                int cardTop    = win.Top + (int)ct;
                int cardRight  = cardLeft + (int)cw;
                int cardBottom = cardTop + (int)chh;
                if (x >= cardLeft && x < cardRight && y >= cardTop && y < cardBottom)
                    return Win32.HTCLIENT;
            }
        }

        return Win32.HTTRANSPARENT;
    }

    /// <summary>True when client-px point (x,y) is inside the target-px rect.</summary>
    private static bool PointInRect(int x, int y, Vortice.RawRectF r)
        => x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;

    /// <summary>
    /// Routes a click inside the open settings panel to the field/model under the cursor. Consumes the
    /// SAME <see cref="ForegroundOverlay.SettingsLayout"/> the overlay draws from (keyed off one
    /// pill-height value) so the hit regions can't drift from what's drawn. Returns true when the click
    /// landed in the panel (so the caller suppresses the drag); false when it landed outside the card rect.
    /// </summary>
    private bool HandleSettingsClick(int x, int y)
    {
        if (_glassRenderer is null)
            return false;

        (float panelLeft, float panelTop, float panelWidth, float panelHeight) = _glassRenderer.CardRectPx;
        if (panelWidth <= 1f || panelHeight <= 1f)
            return false;
        if (x < panelLeft || x >= panelLeft + panelWidth || y < panelTop || y >= panelTop + panelHeight)
            return false; // outside the card — let the drag handler have it.

        // ONE shared layout source with the overlay draw, keyed off the SAME pill-height value the
        // renderer feeds DrawSettingsPanel — so the hit regions can't drift from what's drawn.
        var lay = new ForegroundOverlay.SettingsLayout(
            _glassRenderer.SettingsPillHeightPx, panelLeft, panelTop, panelWidth, panelHeight);

        // Base URL box.
        if (y >= lay.BaseUrlBoxTop && y < lay.BaseUrlBoxTop + lay.BoxH)
        { _settingsPanel.FocusField(SettingsPanel.Field.BaseUrl); return true; }

        // API Key box.
        if (y >= lay.ApiKeyBoxTop && y < lay.ApiKeyBoxTop + lay.BoxH)
        { _settingsPanel.FocusField(SettingsPanel.Field.ApiKey); return true; }

        // Model list. Clamp to the SAME visible region the overlay draws (rows only render while
        // ry + RowH <= ListBottom); a click in the blank area below the visible list must NOT select
        // a hidden model.
        if (y >= lay.ModelListTop && x >= lay.Left && x < lay.Right)
        {
            int idx = (int)((y - lay.ModelListTop) / lay.RowH);
            float rowTop = lay.ModelListTop + idx * lay.RowH;
            if (idx >= 0 && idx < _settingsPanel.Models.Count && rowTop + lay.RowH <= lay.ListBottom)
            {
                _settingsPanel.SelectModelAt(idx);
                return true;
            }
        }

        // Click landed in the panel chrome (label/gap/hint) — focus the model area but consume it so
        // the panel doesn't start dragging out from under the user.
        _settingsPanel.FocusField(SettingsPanel.Field.Model);
        return true;
    }

    /// <summary>
    /// Clamps a proposed window origin (screen px) so the centred PILL stays fully inside the
    /// window's monitor. The window keeps its size; only its origin is constrained. The pill is
    /// inset by <see cref="_margin"/> on every side, so the window itself may extend up to a
    /// margin off the monitor edge. Keeping the pill on-monitor matters because the pill-sized
    /// refraction crop is read from that single monitor's capture.
    /// </summary>
    private void ClampPillOrigin(int proposedLeft, int proposedTop, out int left, out int top)
    {
        left = proposedLeft;
        top = proposedTop;

        IntPtr hmon = Win32.MonitorFromWindow(_hwnd, Win32.MONITOR_DEFAULTTONEAREST);
        var mi = new Win32.MONITORINFO { cbSize = (uint)Marshal.SizeOf<Win32.MONITORINFO>() };
        if (!Win32.GetMonitorInfo(hmon, ref mi))
            return;
        Win32.RECT mon = mi.rcMonitor;

        // Allowed window-left range so [left+margin, left+margin+pillWidth] stays within the
        // monitor. Guard against a pill wider than the monitor (clamp range stays valid).
        int minLeft = mon.Left - _margin;
        int maxLeft = mon.Right - _margin - _pillWidth;
        int minTop = mon.Top - _margin;
        int maxTop = mon.Bottom - _margin - _pillHeight;
        if (maxLeft < minLeft) maxLeft = minLeft;
        if (maxTop < minTop) maxTop = minTop;

        left = Math.Clamp(proposedLeft, minLeft, maxLeft);
        top = Math.Clamp(proposedTop, minTop, maxTop);
    }

    private void DumpPreview()
    {
        try
        {
            string dir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string path = System.IO.Path.Combine(dir, $"liquid-glass-preview-{_dumpIndex}.png");
            string? written = _glassRenderer?.SaveCompositePng(path);
            if (written is not null)
            {
                _dumpIndex++;
                Log($"Preview dumped -> {written}  (Ctrl+Alt+S for another).");
                // Open it in the default image viewer — a normal, capturable window — so the
                // user can actually see/share it (the overlay itself is excluded from capture).
                try
                {
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                    {
                        FileName = written,
                        UseShellExecute = true,
                    });
                }
                catch (Exception ex)
                {
                    Log($"Could not auto-open preview ({ex.Message}); open it manually: {written}");
                }
            }
        }
        catch (Exception ex)
        {
            Log($"DumpPreview failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// Drives rendering. When the swapchain exposes a frame-latency waitable object, the loop
    /// blocks on it via <c>MsgWaitForMultipleObjectsEx</c> and renders exactly once per
    /// compositor frame — so live content through the glass tracks the display refresh rate
    /// (60/120/144 Hz) with low latency, while staying responsive to input. If the waitable is
    /// unavailable, it falls back to the classic <c>GetMessage</c> loop with a steady render timer.
    /// </summary>
    private void PumpMessages()
    {
        IntPtr waitable = _glassRenderer?.FrameLatencyWaitableHandle ?? IntPtr.Zero;
        _vsyncPaced = waitable != IntPtr.Zero;

        if (!_vsyncPaced)
        {
            Log("Frame-latency waitable unavailable; using timer-driven render loop (16ms).");
            Win32.SetTimer(_hwnd, (UIntPtr)TimerRender, 16, IntPtr.Zero);
            while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0))
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessage(ref msg);
            }
            Log("Message loop exited (timer fallback).");
            return;
        }

        Log("Rendering vsync-paced on the swapchain frame-latency waitable object.");
        var handles = new[] { waitable };
        bool running = true;
        while (running)
        {
            // Drain all pending messages without blocking (input, timers, close).
            while (Win32.PeekMessage(out var msg, IntPtr.Zero, 0, 0, Win32.PM_REMOVE))
            {
                if (msg.message == Win32.WM_QUIT) { running = false; break; }
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessage(ref msg);
            }
            if (!running) break;

            // Block until the compositor is ready for the next frame (vsync-aligned) or new
            // input arrives, whichever comes first.
            uint r = Win32.MsgWaitForMultipleObjectsEx(
                1, handles, Win32.INFINITE, Win32.QS_ALLINPUT, Win32.MWMO_INPUTAVAILABLE);
            if (r == Win32.WAIT_OBJECT_0)
                RenderTick();
            // r == WAIT_OBJECT_0 + 1 -> input pending; handled by the drain at loop top.
        }
        Log("Message loop exited cleanly (vsync-paced).");
    }

    private static void Log(string m) => Console.WriteLine($"[CompositorHost] {m}");

    public void Dispose()
    {
        // Cancel any in-flight stream so the CTS is cleaned up even if Hide() was never called.
        _viewModel?.Cancel();
        // Cancel + dispose any pending settings model fetch (e.g. disposed while settings is open).
        CancelSettingsFetch();
        RemoveTrayIcon();
        _glassRenderer?.Dispose();
        _glassRenderer = null;
        if (_hwnd != IntPtr.Zero)
        {
            Win32.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }
}
