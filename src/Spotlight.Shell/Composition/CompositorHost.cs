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
using Spotlight.Core.Animation;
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
    private SpriteVisual? _glassVisual;   // the single composited glass surface; open/dismiss animate its Scale/Opacity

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

    // Reused buffer mapping the view model's pending attachments -> (name, isImage) for the renderer
    // chip row. Rebuilt only when the attachment set changes (attachments change rarely), so the
    // per-frame path just reuses the same list — allocation-light per the task's plumbing guidance.
    private readonly List<(string name, bool isImage)> _attachChips = new();
    private int _lastAttachSig = -1;

    // ===================== Task 8: in-app settings panel =====================
    // The settings panel is a parallel mode to Ask-AI: while open, the card morphs into the settings
    // panel and key/char input routes to _settingsPanel instead of _inputField. The view model is
    // Idle throughout (its stream is cancelled on open), so the settings morph is driven independently
    // of _viewModel.State by the _settingsOpen edge detector in UpdateBodyGeometry.
    private readonly SettingsPanel _settingsPanel = new();
    private bool _settingsOpen;
    private bool _lastSettingsOpen; // previous-frame _settingsOpen, to detect open/close edges
    private float _modelScrollPx;   // vertical scroll offset (px) of the settings model list
    private int _lastSelectedModel = -1; // tracks selection changes to auto-scroll the selected row into view

    // Background /v1/models fetch -> message-thread hand-off. The fetch task enqueues (token, ids);
    // RenderTick dequeues on the message thread and applies only if the token is still current.
    private readonly ConcurrentQueue<(int token, IReadOnlyList<string> ids)> _settingsFetchQueue = new();
    private int _settingsFetchToken;
    private CancellationTokenSource? _settingsFetchCts;
    // Single shared client for background model fetches (one HttpClient) — reused across opens
    // instead of allocating a new AiClient/HttpClient each time settings is opened.
    private readonly AiClient _settingsAiClient = new();

    // ===================== Task 5: attach-files picker → message-thread hand-off =====================
    // The paperclip opens the native file dialog on its own STA thread (FilePicker). Its continuation
    // runs AttachmentLoader.Load on each picked path IN the background, then ENQUEUES the resulting
    // non-null AiAttachment objects here. RenderTick (message thread) drains the queue and calls
    // _viewModel.AddAttachment for each — so the VM is only ever mutated on the message thread.
    private readonly ConcurrentQueue<AiAttachment> _attachmentQueue = new();
    // True while the file dialog is open. While set, the focus-loss auto-hide is suppressed (the modal
    // dialog steals focus and must NOT dismiss the overlay). Reset when the picker task completes and
    // defensively on summon/reset.
    // volatile: written in the picker continuation (background thread, in its finally) and read on the
    // message thread (the WM_ACTIVATE focus-loss guard), so the cross-thread access must be ordered.
    private volatile bool _pickerOpen;

    private int _dumpIndex;
    private bool _vsyncPaced;   // true when the host loop paces on the frame-latency waitable

    // Pill geometry (physical px) so WM_NCHITTEST can map a press to the visible glass.
    private int _pillWidth;
    private int _pillHeight;        // BASE single-line pill height (constant; sizing reference)
    private int _margin;

    // Query-driven pill growth: the pill grows DOWNWARD (top edge pinned at _margin) to fit a
    // wrapped multi-line query. _curPillHeight is smoothed toward the measured target each frame.
    private float _curPillHeight;       // animated grown height (px); starts at _pillHeight
    private float _lastGeomSec = -1f;   // _animClock seconds at the previous UpdateBodyGeometry (dt source)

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

    // _animClock seconds when we last entered the Looking (loading) phase — drives the
    // "Looking into it" → "Working" label switch via LookingLabel.ForElapsed.
    private float _lookingStartSec;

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

    // ===================== Open / dismiss animation (spec 2026-06-15) =====================
    // Open: the whole overlay scales 1.2 -> 1 (Spring overshoot) and fades opacity 0 -> 1.
    // Dismiss: it gaussian-blurs (σ 0 -> max) and fades opacity 1 -> 0; scale stays 1.
    private const float OpenScaleFrom    = 1.2f;   // entrance scale (settles to 1.0)
    private const float OpenScaleDur     = 0.34f;  // scale spring duration (s)
    private const float OpenOpacityDur   = 0.12f;  // opacity fade-in duration (s)
    private const float DismissDur       = 0.24f;  // opacity fade-out + blur ramp duration (s)
    private const float DismissBlurSigma = 12f;    // peak gaussian σ at end of dismiss (px)

    private bool _dismissing;        // true while the dismiss blur+fade is running (window still shown)
    private float _dismissStartSec;  // _animClock seconds when the dismiss began
    private bool _opening;           // true while the open geometry-scale pop is running
    private float _openStartSec;     // _animClock seconds when the open began

    // --- "Looking into it…" small-pill geometry (physical px) — demo 172x40, scale .55→1 ------
    // These map the demo's CSS-logical px to native physical px as PROPORTIONS of the search bar;
    // the user tunes exact numbers via screenshots. Width is a fraction of the pill width so the
    // small pill reads as a child of the search bar; height is a fixed compact band.
    private const float LookPillWidthFrac = 0.32f;  // small pill width as a fraction of pill width
    private const float LookPillHeight    = 64f;    // small pill height (px)
    private const float LookCornerRadius  = 32f;    // small pill corner radius (px = height/2, capsule)
    private const float CardFullCornerR   = 46f;    // answer panel corner radius (px, demo 46)
    private const float PopStartScale     = 0.55f;  // demo: transform scale(.55) entrance start

    // Self-driven drag state. We move the window via SetWindowPos instead of handing off to
    // Windows' modal move loop, so the vsync-paced render loop keeps running and the live
    // refraction tracks the cursor at the full refresh rate while dragging. Anchor = the
    // cursor's offset from the window origin (screen px) captured at button-down.
    //
    // A left-press now also starts a TEXT SELECTION when it lands on the query text, an answer
    // row, or a settings field box; only a press on the chrome (or empty card) moves the window.
    // _mouseMode tracks which gesture the current press drives.
    private enum MouseMode { None, MoveWindow, SelectQuery, SelectSettings, SelectAnswer }
    private MouseMode _mouseMode = MouseMode.None;
    private int _dragAnchorX;
    private int _dragAnchorY;

    // Selection drag anchors. Query/settings carry their anchor inside the TextInputField (SetCaret);
    // for settings we remember which field the drag started in so a drag can't jump fields. Answer
    // selection has no field buffer, so the host holds the (row,char) anchor + the live selection.
    private SettingsPanel.Field _selectAnchorField;
    private int _answerAnchorRow;
    private int _answerAnchorChar;
    private AnswerSelection? _answerSel;            // current answer-row selection (null = none)
    private int _lastRowCount = -1;                 // row-set change detection (clears stale _answerSel)
    private int _lastRowSig;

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
        _curPillHeight = pillHeight;   // starts un-grown (single line)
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
        // Allow a re-summon to interrupt an in-flight dismiss (cancel the fade, animate back in).
        if (_visible && !_dismissing)
            return;
        bool wasHidden = !_visible;
        // Set _visible BEFORE ShowWindow/SetForegroundWindow/SetFocus: those deliver WM_ACTIVATE
        // synchronously. A WA_INACTIVE arriving mid-call routes to BeginDismiss(), which needs
        // _visible already true to start (it no-ops when _visible is false). _visible stays true
        // through the dismiss fade and is cleared only by FinalizeHide when the animation completes.
        _visible = true;

        // Fresh state on every summon: clear the query buffer + answer rows + state, and reset the
        // morph machine so the next summon shows an empty, idle pill (not the previous query/answer).
        _inputField.Clear();
        _viewModel.Reset();
        ResetMorphState();

        _glassRenderer?.ResumeCapture();
        _dismissing = false;
        if (_glassRenderer is not null) _glassRenderer.DismissBlurSigma = 0f;
        // Drop the renderer's cached full-monitor capture: the capture session was disposed while
        // hidden, so the cache holds the desktop from BEFORE dismissal. Without this, the first
        // visible frames refract that stale snapshot until the resumed capture produces a fresh
        // frame. Invalidating forces the static fallback for those 1–2 frames instead.
        _glassRenderer?.InvalidateBackdropCache();
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
        Log("Overlay summoned (shown, foreground, focused; state reset; capture resumed + cache invalidated).");
        StartOpenAnimation(wasHidden);
    }

    /// <summary>
    /// Starts the open animation on the glass visual: scale <see cref="OpenScaleFrom"/> → 1 with
    /// the Spring overshoot curve, and opacity 0 → 1 (ease-out). On a fresh summon the start values
    /// are seeded explicitly; on a re-summon mid-dismiss they animate from wherever the fade reached.
    /// </summary>
    private void StartOpenAnimation(bool fromHidden)
    {
        // Scale is driven as a GEOMETRY scale in the render pipeline (OpenScale → the shader renders
        // true liquid glass at every size), NOT a Composition transform — a Composition Scale just
        // magnifies the already-rendered glass bitmap (refraction/blur/corner radius all scaled up),
        // which looks inconsistent with the settled glass and the dismiss. See UpdateOpen().
        _opening = true;
        _openStartSec = (float)_animClock.Elapsed.TotalSeconds;
        if (_glassRenderer is not null) _glassRenderer.OpenScale = OpenScaleFrom;

        // Opacity fade-in stays on the compositor: a uniform alpha doesn't distort the glass.
        if (_compositor is null || _glassVisual is null)
            return;
        if (fromHidden)
            _glassVisual.Opacity = 0f;
        var easeOut = _compositor.CreateCubicBezierEasingFunction(new Vector2(0f, 0f), new Vector2(0.58f, 1.0f));
        var opacityAnim = _compositor.CreateScalarKeyFrameAnimation();
        opacityAnim.InsertKeyFrame(1f, 1f, easeOut);
        opacityAnim.Duration = TimeSpan.FromSeconds(OpenOpacityDur);
        _glassVisual.StartAnimation("Opacity", opacityAnim);
    }

    /// <summary>
    /// Ramps the open GEOMETRY scale (<see cref="OpenScaleFrom"/> → 1, Spring overshoot) on the
    /// renderer each tick while opening. The renderer scales the pill SDF + corner radius and the
    /// overlay about the pill centre, so the glass is rendered for real at each size (no bitmap
    /// magnification). Runs once per render tick (before RenderFrame), mirroring UpdateDismiss.
    /// </summary>
    private void UpdateOpen()
    {
        if (!_opening || _glassRenderer is null)
            return;

        float elapsed = (float)_animClock.Elapsed.TotalSeconds - _openStartSec;
        _glassRenderer.OpenScale = SpringEvaluator.Value(OpenScaleFrom, 1f, elapsed, OpenScaleDur, Curve.Spring);

        if (elapsed >= OpenScaleDur)
        {
            _glassRenderer.OpenScale = 1f;
            _opening = false;
        }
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

        // No leftover text selection or in-progress mouse gesture on a fresh summon.
        _answerSel = null;
        _mouseMode = MouseMode.None;

        // Defensive: a fresh summon clears the picker-open flag so a stale flag (e.g. a dialog that
        // was dismissed without our continuation seen) can't suppress the next focus-loss auto-hide.
        _pickerOpen = false;
        // ...and drain any picker results still queued from a previous session so files picked in a
        // stale dialog can't bleed into the fresh overlay (RenderTick would otherwise add them).
        while (_attachmentQueue.TryDequeue(out _)) { }
    }

    /// <summary>
    /// Begins the dismiss animation: starts the opacity fade-out (Composition) and the gaussian
    /// blur ramp (render pipeline, ramped from RenderTick), while keeping the window SHOWN and
    /// capture running. <see cref="FinalizeHide"/> performs the actual SW_HIDE when the clock
    /// completes. No-op if not visible or already dismissing.
    /// </summary>
    private void BeginDismiss()
    {
        if (!_visible || _dismissing)
            return;

        _dismissing = true;
        _dismissStartSec = (float)_animClock.Elapsed.TotalSeconds;

        // Cancel a still-running open pop so a dismiss-during-open doesn't blur a half-scaled pill.
        _opening = false;
        if (_glassRenderer is not null) _glassRenderer.OpenScale = 1f;

        // Cancel any in-flight Ask-AI stream now (same as the old Hide()); the card freezes under
        // the whole-overlay blur+fade rather than running its own collapse.
        _viewModel.Cancel();

        // Opacity 1 -> 0 (ease-in-out = cubic-bezier(.42,0,.58,1)). The blur σ ramps in RenderTick.
        if (_compositor is not null && _glassVisual is not null)
        {
            var easeInOut = _compositor.CreateCubicBezierEasingFunction(new Vector2(0.42f, 0f), new Vector2(0.58f, 1.0f));
            var fade = _compositor.CreateScalarKeyFrameAnimation();
            fade.InsertKeyFrame(1f, 0f, easeInOut);
            fade.Duration = TimeSpan.FromSeconds(DismissDur);
            _glassVisual.StartAnimation("Opacity", fade);
        }
        Log("Overlay dismiss started (blur + opacity fade).");
    }

    /// <summary>Completes a dismiss: hides the window (SW_HIDE), pauses capture, clears transient
    /// state, and resets the morph machine so the next summon is fresh. Called when the dismiss
    /// clock completes (from <see cref="UpdateDismiss"/>).</summary>
    private void FinalizeHide()
    {
        // Idempotent: a WM_CLOSE racing the dismiss timer (both fire FinalizeHide in one loop
        // iteration) must not pause capture / cancel twice. Once hidden and not dismissing, no-op.
        if (!_visible && !_dismissing)
            return;
        Win32.ShowWindow(_hwnd, Win32.SW_HIDE);
        _glassRenderer?.PauseCapture();
        if (_glassRenderer is not null) _glassRenderer.DismissBlurSigma = 0f;
        _viewModel.Cancel();
        if (_mouseMode != MouseMode.None) { Win32.ReleaseCapture(); _mouseMode = MouseMode.None; }
        _answerSel = null;
        _dismissing = false;
        _visible = false;
        Log("Overlay hidden (SW_HIDE; capture paused).");
    }

    /// <summary>Hotkey/tray toggle: begin dismiss if shown, or (re)summon when hidden or mid-dismiss.</summary>
    private void Toggle()
    {
        if (_visible && !_dismissing) BeginDismiss();
        else Summon();   // hidden, or mid-dismiss → re-summon cancels the fade and animates back in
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

        // Reset the model-list scroll; -1 forces the first clamp to scroll the selected row into view.
        _modelScrollPx = 0f;
        _lastSelectedModel = -1;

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
        // Abort an in-progress settings text selection (its field is going away).
        if (_mouseMode == MouseMode.SelectSettings) { Win32.ReleaseCapture(); _mouseMode = MouseMode.None; }
    }

    /// <summary>
    /// Toggles the settings panel: opens it if closed, or closes it without saving if open
    /// (close-without-save mirrors the Ask-bar gear's intentional discard behaviour). Shared by
    /// both gear hit-test sites (Ask-bar gear and answer-panel chrome gear).
    /// </summary>
    private void ToggleSettings()
    {
        if (_settingsOpen) CloseSettings(save: false);
        else               OpenSettings();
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
    /// Opens the native multi-select file dialog (paperclip click). Sets <see cref="_pickerOpen"/>
    /// so the focus-loss auto-hide is suppressed while the modal dialog has focus, then awaits
    /// <see cref="FilePicker.PickFilesAsync"/> (which runs on its own STA thread). The continuation
    /// runs on a background thread: it loads each picked path via <see cref="AttachmentLoader.Load"/>
    /// (disk I/O, off the message thread) and ENQUEUES the non-null results onto
    /// <see cref="_attachmentQueue"/>; RenderTick drains that queue on the message thread and calls
    /// <see cref="SpotlightViewModel.AddAttachment"/>. The continuation NEVER touches the view model
    /// directly (threading contract) and clears <see cref="_pickerOpen"/> when the task completes.
    /// </summary>
    private void OpenFilePicker()
    {
        if (_pickerOpen)
            return; // a dialog is already up — don't stack two.
        _pickerOpen = true;

        // PickFilesAsync runs the modal dialog on a dedicated STA thread and never throws; the result
        // arrives on this continuation thread (NOT the message thread).
        _ = FilePicker.PickFilesAsync(_hwnd).ContinueWith(t =>
        {
            try
            {
                IReadOnlyList<string> paths = t.Result; // never faults (FilePicker contract)
                foreach (string path in paths)
                {
                    AiAttachment? att = AttachmentLoader.Load(path); // disk I/O off the message thread
                    if (att is not null)
                        _attachmentQueue.Enqueue(att);               // RenderTick drains → AddAttachment
                }
            }
            finally
            {
                // Clear the suppression flag so focus-loss auto-hide works again. The overlay regains
                // focus when the dialog closes; the next WM_ACTIVATE will see _pickerOpen == false.
                _pickerOpen = false;
            }
        }, TaskScheduler.Default);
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
            // CS_DBLCLKS so the class receives WM_LBUTTONDBLCLK (double-click → word-select).
            style = Win32.CS_HREDRAW | Win32.CS_VREDRAW | Win32.CS_DBLCLKS,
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
        // NB: the open-pop scale is a GEOMETRY scale in the render pipeline (GlassRenderer.OpenScale),
        // not a Composition Visual.Scale — so no CenterPoint pivot is needed here. The compositor only
        // animates Opacity (a uniform alpha that doesn't distort the glass).

        // Render the glass into a swapchain that covers the WHOLE window (pill + card region)
        // and bridge it into Composition. The WGC backdrop crop now covers the whole window
        // too (offset 0,0), so the card lenses real desktop content rather than black — hence
        // the crop offset is zero (it was `margin` when the window was pill-sized).
        _glassRenderer = new GlassRenderer(width, height, _hwnd, 0, 0);
        _glassRenderer.Initialize(_compositor);
        // The overlay sizes against the base single-line height even as the pill grows for a
        // wrapped query, so hand the renderer that constant once.
        _glassRenderer.PillBaseHeightPx = _pillHeight;
        glass.Brush = _compositor.CreateSurfaceBrush(_glassRenderer.Surface);

        // Center the pill in the window.
        glass.AnchorPoint = new Vector2(0.5f, 0.5f);
        glass.RelativeOffsetAdjustment = new Vector3(0.5f, 0.5f, 0f);

        root.Children.InsertAtTop(glass);
        _glassVisual = glass;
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

        // Task 5 — apply any attachments the file-picker continuation loaded (message thread is the
        // single mutator of view-model state). The continuation already ran AttachmentLoader.Load off
        // this thread and enqueued only non-null results, so we just hand each to the view model.
        while (_attachmentQueue.TryDequeue(out AiAttachment? att))
            _viewModel.AddAttachment(att);

        IReadOnlyList<AnswerRow> rows = _viewModel.Rows;
        _renderRows.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            AnswerRow r = rows[i];
            _renderRows.Add(new RenderRow(r.Display, r.IsError, r.IsCitation, r.Block, r.OrderedNumber));
        }

        // Invalidate a stale answer-row selection when the row set changes (a streaming append or a
        // new query): the (row,char) anchors would no longer line up. Selection only persists while
        // the answer text is static. Signature = count + per-row length.
        int rowSig = _renderRows.Count;
        for (int i = 0; i < _renderRows.Count; i++)
            rowSig = rowSig * 31 + (_renderRows[i].Text?.Length ?? 0);
        if (_renderRows.Count != _lastRowCount || rowSig != _lastRowSig)
        {
            _answerSel = null;
            _lastRowCount = _renderRows.Count;
            _lastRowSig = rowSig;
        }

        // Advance the scale-up morph phase machine and feed the eased card geometry to the
        // shader. Coordinates are render-target pixels with the ORIGIN AT THE WINDOW CENTRE (the
        // basis the shader uses: p = uv*size - size/2). The pill stays top-centred and unmoved;
        // the card below it animates (Looking pop-in → morph → height-tracking → collapse). See
        // UpdateBodyGeometry for the phase machine.
        UpdateBodyGeometry();
        UpdateOpen();
        UpdateDismiss();

        // Hand the settings draw state to the renderer (built fresh each frame from the panel, with
        // the API key masked to dots so the renderer never sees the plaintext key).
        if (_glassRenderer is not null)
        {
            _glassRenderer.SettingsMode = _settingsOpen;
            if (_settingsOpen)
                _glassRenderer.SettingsViewState = BuildSettingsView();

            // Task 8 — answered-panel layout: in Answered/Streaming/Error the live field relocates
            // to the bottom "Ask" bar and the submitted query shows as the card title. Idle/Looking
            // keep the top pill (AnswerLayout false). Settings owns the card, so never both at once.
            SpotlightState st = _viewModel.State;
            bool answerLayout = !_settingsOpen
                && (st == SpotlightState.Answered || st == SpotlightState.Streaming || st == SpotlightState.Error);
            _glassRenderer.AnswerLayout = answerLayout;
            _glassRenderer.Title = answerLayout ? _viewModel.Question : string.Empty;

            // Task 5 — feed the pending attachments to the renderer so it can draw the chip row above
            // the Ask bar. Rebuild the (name,isImage) buffer only when the set changes; otherwise the
            // renderer keeps drawing from the same list (chips change rarely).
            UpdateAttachChips();
            _glassRenderer.Attachments = _attachChips;
        }

        _glassRenderer?.RenderFrame(_inputField.Text, _inputField.CaretIndex, _renderRows,
            _inputField.SelectionStart, _inputField.SelectionEnd, _answerSel);

        // Shape the window to the visible bar (+ card) so clicks on the transparent area around it
        // fall through to the apps behind. Done after geometry is finalized for this frame.
        UpdateWindowRegion();
    }

    /// <summary>
    /// Rebuilds <see cref="_attachChips"/> from the view model's pending attachments only when the set
    /// changes (count + filenames + kinds hashed into a cheap signature). Keeps the per-frame path
    /// allocation-free in the common case where attachments are unchanged. Message thread only.
    /// </summary>
    private void UpdateAttachChips()
    {
        IReadOnlyList<AiAttachment> atts = _viewModel.Attachments;
        int sig = atts.Count;
        for (int i = 0; i < atts.Count; i++)
            sig = sig * 31 + HashCode.Combine(atts[i].FileName, atts[i].Kind);
        if (sig == _lastAttachSig)
            return;

        _attachChips.Clear();
        for (int i = 0; i < atts.Count; i++)
            _attachChips.Add((atts[i].FileName, atts[i].Kind == AiAttachmentKind.Image));
        _lastAttachSig = sig;
    }

    /// <summary>
    /// Builds a Render-side <see cref="ForegroundOverlay.SettingsView"/> snapshot from the App-layer
    /// <see cref="_settingsPanel"/>. The API key is masked to dots HERE so the renderer/overlay never
    /// receive the plaintext key (keeps the App→Render decoupling + the key off the render path).
    /// </summary>
    private ForegroundOverlay.SettingsView BuildSettingsView()
    {
        ClampModelScroll();
        string apiKeyMasked = MaskedApiKey();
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
            _settingsPanel.Notice,
            _settingsPanel.BaseUrlField.SelectionStart, _settingsPanel.BaseUrlField.SelectionEnd,
            _settingsPanel.ApiKeyField.SelectionStart, _settingsPanel.ApiKeyField.SelectionEnd,
            _modelScrollPx);
    }

    /// <summary>
    /// Returns the settings model-list layout metrics (px) for the current open panel, or null when
    /// the panel/renderer isn't available. Both the scroll clamp and the wheel handler use this so
    /// they agree on the visible band and content height.
    /// </summary>
    private (ForegroundOverlay.SettingsLayout lay, float listH, float contentH, float maxScroll)? ModelListMetrics()
    {
        if (_glassRenderer is null) return null;
        (float pl, float pt, float pw, float ph) = _glassRenderer.CardRectPx;
        if (pw <= 1f || ph <= 1f) return null;
        var lay = new ForegroundOverlay.SettingsLayout(_glassRenderer.SettingsPillHeightPx, pl, pt, pw, ph);
        float listH = MathF.Max(0f, lay.ListBottom - lay.ModelListTop);
        float contentH = _settingsPanel.Models.Count * lay.RowH;
        float maxScroll = MathF.Max(0f, contentH - listH);
        return (lay, listH, contentH, maxScroll);
    }

    /// <summary>
    /// Clamps <see cref="_modelScrollPx"/> to the valid range and, when the selected model changes
    /// (e.g. arrow-key navigation), scrolls it just enough to keep the selected row visible.
    /// </summary>
    private void ClampModelScroll()
    {
        if (ModelListMetrics() is not { } m) { _modelScrollPx = 0f; return; }

        int sel = _settingsPanel.SelectedModel;
        if (sel != _lastSelectedModel)
        {
            _lastSelectedModel = sel;
            if (sel >= 0)
            {
                float selTop = sel * m.lay.RowH;
                float selBot = selTop + m.lay.RowH;
                if (selTop < _modelScrollPx) _modelScrollPx = selTop;
                else if (selBot > _modelScrollPx + m.listH) _modelScrollPx = selBot - m.listH;
            }
        }
        _modelScrollPx = Math.Clamp(_modelScrollPx, 0f, m.maxScroll);
    }

    /// <summary>The API key masked to dots (same length as the real key) — the masked form is the
    /// ONLY representation that reaches the renderer / hit-test, never the plaintext key.</summary>
    private string MaskedApiKey() => new string('•', _settingsPanel.ApiKeyField.Text.Length);

    /// <summary>
    /// Copies the current answer-row selection to the clipboard, joining spanned rows with newlines.
    /// No-op when there is no selection. Invoked from Ctrl+C when the query field has no selection.
    /// </summary>
    private void CopyAnswerSelection()
    {
        if (_answerSel is not { } sel)
            return;
        AnswerSelection n = sel.Normalized();
        if (n.IsEmpty)
            return;

        IReadOnlyList<AnswerRow> rows = _viewModel.Rows;
        var sb = new System.Text.StringBuilder();
        for (int r = n.StartRow; r <= n.EndRow && r < rows.Count; r++)
        {
            string t = rows[r].Text ?? string.Empty;
            int a = (r == n.StartRow) ? n.StartChar : 0;
            int b = (r == n.EndRow)   ? n.EndChar   : t.Length;
            a = Math.Clamp(a, 0, t.Length);
            b = Math.Clamp(b, 0, t.Length);
            if (b > a) sb.Append(t, a, b - a);
            if (r < n.EndRow) sb.Append('\n');
        }
        if (sb.Length > 0)
            Win32Clipboard.SetText(sb.ToString());
    }

    /// <summary>Selects the whitespace-delimited word at (row, index) in the answer rows (double-click).</summary>
    private void SelectAnswerWord(int row, int index)
    {
        IReadOnlyList<AnswerRow> rows = _viewModel.Rows;
        if (row < 0 || row >= rows.Count)
            return;
        string t = rows[row].Text ?? string.Empty;
        if (t.Length == 0) { _answerSel = new AnswerSelection(row, 0, row, 0); return; }
        int i = Math.Clamp(index, 0, t.Length - 1);
        bool ws = char.IsWhiteSpace(t[i]);
        int s = i; while (s > 0 && char.IsWhiteSpace(t[s - 1]) == ws) s--;
        int e = i; while (e < t.Length && char.IsWhiteSpace(t[e]) == ws) e++;
        _answerSel = new AnswerSelection(row, s, row, e);
    }

    /// <summary>
    /// Ramps the dismiss gaussian σ from the dismiss clock and finalizes the hide when the
    /// animation completes. Runs once per render tick (before RenderFrame) while dismissing.
    /// </summary>
    private void UpdateDismiss()
    {
        if (!_dismissing || _glassRenderer is null)
            return;

        float elapsed = (float)_animClock.Elapsed.TotalSeconds - _dismissStartSec;
        // σ 0 -> max, ease-in-out (same curve as the opacity fade).
        _glassRenderer.DismissBlurSigma =
            SpringEvaluator.Value(0f, DismissBlurSigma, elapsed, DismissDur, Curve.EaseInOut);

        if (elapsed >= DismissDur)
            FinalizeHide();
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

        // ---- Pill: top-centred, inset by `margin`. Grows DOWNWARD to fit a wrapped query. ----
        // Smooth _curPillHeight toward the height the current query needs (base when empty), then
        // derive geometry from it. The TOP edge stays pinned at _margin because the centre is
        // margin + H/2 − halfH, so only the bottom extends as H grows.
        UpdatePillHeight();
        var pillCenter = new Vector2(0f, (_margin + _curPillHeight * 0.5f) - halfH);
        var pillHalf   = new Vector2(_pillWidth * 0.5f, _curPillHeight * 0.5f);

        // ---- Static layout reference values (window-centre-origin px). ---------------------
        // The card's TOP edge is fixed at (grown) pill-bottom + gap; the card grows DOWNWARD from
        // there, so the top edge is the morph's transform-origin (top center). Both the small
        // looking pill and the full answer card share this same top edge, which moves down as the
        // pill grows so the card always sits just below the (possibly multi-line) bar.
        float cardTopY  = (_margin + _curPillHeight + _cardGap) - halfH;   // below the grown pill
        float fullHalfX = _pillWidth * 0.5f;                              // answer card = pill width

        // Height the answer card needs for the CURRENT row count (animated toward in Tracking).
        // Falls back to the reserved _cardHeight when there are no rows yet (e.g. just-streaming).
        float contentHalfY = ComputeContentHalfHeight();

        // Small looking-pill geometry (the morph's start shape). Width hugs the orb cluster +
        // label so the pill re-fits when the label changes (Looking into it → Working). Compute the
        // current label FIRST so the measurement and the renderer draw from the same string this tick.
        // `now` and `state` are also needed just below the looking block; declare them here.
        SpotlightState state = _viewModel.State;
        float now = (float)_animClock.Elapsed.TotalSeconds;
        string lookingLabel = LookingLabel.ForElapsed(now - _lookingStartSec);
        float lookPillPadX = LookPillHeight * 0.30f; // symmetric horizontal padding (tunable)
        float measuredLookW = _glassRenderer.MeasureLookingContentWidthPx(
            _pillHeight, lookingLabel, lookPillPadX);
        float lookHalfX = measuredLookW > 1f
            ? measuredLookW * 0.5f
            : (_pillWidth * LookPillWidthFrac) * 0.5f; // fallback before formats exist
        float lookHalfY = LookPillHeight * 0.5f;

        // ---- Detect view-model state transitions and (re)start phases. ---------------------
        // (SpotlightState state and float now declared above for lookingLabel computation.)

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

        // Advance the loading label ("Looking into it" → "Working") based on time since we
        // entered the Looking phase. Harmless when not loading (only drawn during the look phase).
        _glassRenderer.LookingLabelText = lookingLabel; // computed above for lookHalfX measure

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
                _lookingStartSec = now; // start the label clock for Looking→Working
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
    /// <summary>
    /// Smooths <see cref="_curPillHeight"/> toward the height the current query needs at the pill
    /// width — the bar grows DOWNWARD as the query wraps onto new lines and shrinks back as text is
    /// deleted. The target is the base height while settings is open or the field is empty, and is
    /// capped at the window's usable height so the grown pill never spills past the bottom margin.
    /// Uses frame-rate-independent exponential smoothing (snappy, no overshoot).
    /// </summary>
    private void UpdatePillHeight()
    {
        float nowSec = (float)_animClock.Elapsed.TotalSeconds;
        float dt = _lastGeomSec < 0f ? 0f : Math.Clamp(nowSec - _lastGeomSec, 0f, 0.1f);
        _lastGeomSec = nowSec;

        float target = _pillHeight;
        if (!_settingsOpen && _glassRenderer is not null)
        {
            float measured = _glassRenderer.MeasureQueryPillHeightPx(_inputField.Text, _pillWidth, _pillHeight);
            float maxH = MathF.Max(_pillHeight, _winHeight - _margin * 2f); // never past the bottom margin
            target = Math.Clamp(measured, _pillHeight, maxH);
        }

        const float tau = 0.06f; // ~60 ms time constant
        float a = dt <= 0f ? 1f : 1f - MathF.Exp(-dt / tau);
        _curPillHeight += (target - _curPillHeight) * a;
        if (MathF.Abs(target - _curPillHeight) < 0.5f) _curPillHeight = target; // snap to kill drift
    }

    /// <summary>
    /// Moves the query caret one wrapped visual line up/down (Up/Down arrows), holding the X where
    /// possible. The renderer maps (caret index → line move → new index) using the same layout it
    /// drew, so the caret tracks the visible wrapping. <paramref name="extend"/> grows the selection.
    /// </summary>
    private void MoveQueryCaretLine(bool down, bool extend)
    {
        if (_glassRenderer is null) return;
        int idx = _glassRenderer.CaretIndexForQueryLineMove(
            _inputField.Text, _pillWidth, _pillHeight, _inputField.CaretIndex, down);
        _inputField.SetCaret(idx, extend);
    }

    private float ComputeContentHalfHeight()    {
        float fullHalfY = _cardHeight * 0.5f;

        // Settings panel: a fixed half-height (3 fields + a short model list + the hint), regardless
        // of the answer-row count. Capped at the reserved card region so it is never window-clipped.
        if (_settingsOpen)
            return MathF.Min(fullHalfY, fullHalfY * SettingsPanelHeightFrac);

        int rows = _renderRows.Count;
        if (rows <= 0)
            return fullHalfY * 0.35f; // a compact panel the instant streaming starts (pre-rows)

        // Grow the card to fit the ACTUAL wrapped content. The overlay measures the rows at the
        // real pill width (so wrapping is accounted for) and returns total content px. The card top
        // is fixed; rows begin pillHeight*0.18 below it (GlassRenderer._rowsTopPx), so the card
        // height (2*halfY) must cover that top inset + the content + a matching bottom pad.
        float contentPx = _glassRenderer is null ? 0f
            : _glassRenderer.MeasureAnswerContentHeightPx(_renderRows, _pillWidth, _pillHeight);
        if (contentPx <= 0f)
            return fullHalfY * 0.35f; // overlay formats not ready yet (first frame) — stay compact

        float topInset  = _pillHeight * ForegroundOverlay.AnswerPadFrac;  // matches GlassRenderer._rowsTopPx
        float bottomPad = _pillHeight * ForegroundOverlay.AnswerPadFrac;  // symmetric bottom padding

        // Task 8 — answered-panel layout reserves room for the question chat bubble at the top and
        // the "Ask" follow-up bar at the bottom, so the answer rows sit clear of both. The bubble
        // region runs from the card top (QuestionBubbleTopFrac·h, below the chrome) plus the measured
        // wrapped bubble plus a small gap; the Ask bar adds one pill height plus its inset above the
        // card's bottom pad.
        SpotlightState st = _viewModel.State;
        bool answerLayout = st == SpotlightState.Answered || st == SpotlightState.Streaming || st == SpotlightState.Error;
        if (answerLayout && _glassRenderer is not null)
        {
            // Bubble reserved at _pillWidth (base pill width), consistent with the answer-rows
            // reservation above. The card is content-driven (no expand), so this width matches the
            // width DrawQuestionBubble measures at — the reservation neither over- nor under-reserves.
            float bubbleH = _glassRenderer.MeasureQuestionBubbleHeightPx(_viewModel.Question, _pillWidth, _pillHeight);
            if (bubbleH > 0f)
                topInset = _pillHeight * ForegroundOverlay.QuestionBubbleTopFrac + bubbleH + _pillHeight * ForegroundOverlay.QuestionBubbleGapFrac;
            bottomPad += _pillHeight + _pillHeight * ForegroundOverlay.AnswerPadFrac; // Ask bar + its inset

            // Task 5 — when attachments are pending, reserve the chip row above the Ask bar so the
            // answer rows never overlap the chips. Mirrors ForegroundOverlay.DrawAttachmentChips.
            bottomPad += ForegroundOverlay.AttachChipRowReserveHeight(_viewModel.Attachments.Count, _pillHeight);
        }

        float neededHalfY = (topInset + contentPx + bottomPad) * 0.5f;
        // Floor so even one short row shows a readable panel; cap at the reserved region (beyond
        // which a very long answer clips at the bottom — the accepted trade-off for "grow to fit").
        return MathF.Min(fullHalfY, MathF.Max(fullHalfY * 0.35f, neededHalfY));
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_MOUSEWHEEL:
            {
                // Scroll the settings model list (the only scrollable region). wParam high word is
                // the signed wheel delta in multiples of 120; wheel-up (positive) reveals earlier rows.
                if (_settingsOpen && ModelListMetrics() is { } m)
                {
                    int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                    _modelScrollPx -= (delta / 120f) * (m.lay.RowH * 2f);
                    _modelScrollPx = Math.Clamp(_modelScrollPx, 0f, m.maxScroll);
                    return IntPtr.Zero;
                }
                break;
            }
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
                // comparable to the target px the gear/card rects + text hit-tests are expressed in.
                long lpd = lParam.ToInt64();
                int cx = (short)(lpd & 0xFFFF);
                int cy = (short)((lpd >> 16) & 0xFFFF);
                bool shiftDown = (Win32.GetKeyState(Win32.VK_SHIFT) & 0x8000) != 0;

                // Task 5 — paperclip → open the file picker. Only when the Ask bar is actually shown
                // (Answered/Streaming/Error, not settings) — that's the layout that draws the paperclip
                // whose AttachRectPx we hit-test, matching how the other Ask-bar hits are gated.
                SpotlightState pkState = _viewModel.State;
                bool askBarShown = !_settingsOpen
                    && (pkState == SpotlightState.Answered || pkState == SpotlightState.Streaming || pkState == SpotlightState.Error);
                if (askBarShown && _glassRenderer is not null
                    && PointInRect(cx, cy, _glassRenderer.AttachRectPx))
                {
                    OpenFilePicker();
                    return IntPtr.Zero;
                }

                // Task 5 — chip ✕ → remove that attachment. Re-derive the rects each frame, so the
                // index maps to the current attachment list. Done on the message thread.
                if (_glassRenderer is not null)
                {
                    IReadOnlyList<Vortice.RawRectF> chipRects = _glassRenderer.AttachChipRemoveRectsPx;
                    for (int ci = 0; ci < chipRects.Count; ci++)
                    {
                        if (PointInRect(cx, cy, chipRects[ci]))
                        {
                            _viewModel.RemoveAttachment(ci);
                            return IntPtr.Zero;
                        }
                    }
                }
                // Settings is opened ONLY via the answer-panel chrome gear (SettingsRectPx), not the
                // Ask-bar paperclip. The Ask-bar gear → settings path was removed in Task 4.

                // Close (✕) on the answer panel → dismiss the overlay (same as Esc / focus loss).
                if (_glassRenderer is not null && PointInRect(cx, cy, _glassRenderer.CloseRectPx))
                {
                    BeginDismiss();
                    return IntPtr.Zero;
                }
                // Settings (⚙ gear) on the answer panel → toggle settings via the shared ToggleSettings helper.
                if (_glassRenderer is not null && PointInRect(cx, cy, _glassRenderer.SettingsRectPx))
                {
                    ToggleSettings();
                    return IntPtr.Zero;
                }

                if (_settingsOpen && _glassRenderer is not null)
                {
                    // Press on a settings field box → start a text selection in that field.
                    var hit = _glassRenderer.HitTestSettingsText(
                        cx, cy, _settingsPanel.BaseUrlField.Text, MaskedApiKey());
                    if (hit is { } h)
                    {
                        SettingsPanel.Field field = h.field == SettingsField.BaseUrl
                            ? SettingsPanel.Field.BaseUrl : SettingsPanel.Field.ApiKey;
                        _settingsPanel.SetCaret(field, h.index, extend: shiftDown);
                        _selectAnchorField = field;
                        _mouseMode = MouseMode.SelectSettings;
                        Win32.SetCapture(_hwnd);
                        return IntPtr.Zero;
                    }
                    // Otherwise a click inside the panel focuses the field/model under the cursor
                    // (no drag). Clicks outside the panel fall through to the window move below.
                    if (HandleSettingsClick(cx, cy))
                        return IntPtr.Zero;
                }
                else if (_glassRenderer is not null)
                {
                    // Press on the query text → start a query selection.
                    if (_glassRenderer.HitTestQuery(cx, cy) is { } qi)
                    {
                        _inputField.SetCaret(qi, extend: shiftDown);
                        _mouseMode = MouseMode.SelectQuery;
                        Win32.SetCapture(_hwnd);
                        return IntPtr.Zero;
                    }
                    // Press on an answer row → start an answer selection.
                    if (_glassRenderer.HitTestAnswer(cx, cy) is { } a)
                    {
                        _answerAnchorRow = a.row;
                        _answerAnchorChar = a.index;
                        _answerSel = new AnswerSelection(a.row, a.index, a.row, a.index);
                        _mouseMode = MouseMode.SelectAnswer;
                        Win32.SetCapture(_hwnd);
                        return IntPtr.Zero;
                    }
                }

                // Default: begin a self-driven window move. Anchor = cursor offset within the window
                // (screen px). Capturing the mouse keeps move/up events flowing even if the cursor
                // briefly outruns the window during a fast drag.
                if (Win32.GetCursorPos(out var down) && Win32.GetWindowRect(_hwnd, out var startRect))
                {
                    _mouseMode = MouseMode.MoveWindow;
                    _dragAnchorX = down.X - startRect.Left;
                    _dragAnchorY = down.Y - startRect.Top;
                    Win32.SetCapture(_hwnd);
                }
                return IntPtr.Zero;
            }
            case Win32.WM_LBUTTONDBLCLK:
            {
                // Double-click → select the word under the cursor on whichever text surface was hit.
                long lpd = lParam.ToInt64();
                int cx = (short)(lpd & 0xFFFF);
                int cy = (short)((lpd >> 16) & 0xFFFF);
                if (_settingsOpen && _glassRenderer is not null)
                {
                    if (_glassRenderer.HitTestSettingsText(
                            cx, cy, _settingsPanel.BaseUrlField.Text, MaskedApiKey()) is { } h)
                    {
                        SettingsPanel.Field field = h.field == SettingsField.BaseUrl
                            ? SettingsPanel.Field.BaseUrl : SettingsPanel.Field.ApiKey;
                        _settingsPanel.SelectWordAt(field, h.index);
                    }
                }
                else if (_glassRenderer is not null)
                {
                    if (_glassRenderer.HitTestQuery(cx, cy) is { } qi)
                        _inputField.SelectWordAt(qi);
                    else if (_glassRenderer.HitTestAnswer(cx, cy) is { } a)
                        SelectAnswerWord(a.row, a.index);
                }
                return IntPtr.Zero;
            }
            case Win32.WM_MOUSEMOVE:
            {
                if (_mouseMode == MouseMode.None)
                    return IntPtr.Zero;

                // Client px (target px) for the selection hit-tests.
                long lpm = lParam.ToInt64();
                int mx = (short)(lpm & 0xFFFF);
                int my = (short)((lpm >> 16) & 0xFFFF);

                switch (_mouseMode)
                {
                    case MouseMode.MoveWindow:
                        // Reposition with SetWindowPos (no modal loop). The vsync-paced loop keeps
                        // running, so the glass tracks the cursor and refracts live content at the
                        // full refresh rate. The pill is kept fully on its monitor.
                        if (Win32.GetCursorPos(out var move))
                        {
                            ClampPillOrigin(move.X - _dragAnchorX, move.Y - _dragAnchorY,
                                out int newLeft, out int newTop);
                            Win32.SetWindowPos(_hwnd, IntPtr.Zero, newLeft, newTop, 0, 0,
                                Win32.SWP_NOSIZE | Win32.SWP_NOZORDER | Win32.SWP_NOACTIVATE);
                        }
                        break;

                    case MouseMode.SelectQuery:
                        if (_glassRenderer?.HitTestQuery(mx, my) is { } qi)
                            _inputField.SetCaret(qi, extend: true);
                        break;

                    case MouseMode.SelectSettings:
                        if (_glassRenderer is not null
                            && _glassRenderer.HitTestSettingsText(
                                   mx, my, _settingsPanel.BaseUrlField.Text, MaskedApiKey()) is { } sh)
                        {
                            // Only extend within the field the drag started in.
                            SettingsPanel.Field f = sh.field == SettingsField.BaseUrl
                                ? SettingsPanel.Field.BaseUrl : SettingsPanel.Field.ApiKey;
                            if (f == _selectAnchorField)
                                _settingsPanel.SetCaret(_selectAnchorField, sh.index, extend: true);
                        }
                        break;

                    case MouseMode.SelectAnswer:
                        if (_glassRenderer?.HitTestAnswer(mx, my) is { } a)
                            _answerSel = new AnswerSelection(
                                _answerAnchorRow, _answerAnchorChar, a.row, a.index);
                        break;
                }
                return IntPtr.Zero;
            }
            case Win32.WM_LBUTTONUP:
                if (_mouseMode != MouseMode.None)
                {
                    _mouseMode = MouseMode.None;
                    Win32.ReleaseCapture();
                }
                return IntPtr.Zero;
            case Win32.WM_CAPTURECHANGED:
                // Capture was taken from us (another window grabbed it) — stop any drag/selection.
                _mouseMode = MouseMode.None;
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
                bool shift = (Win32.GetKeyState(Win32.VK_SHIFT) & 0x8000) != 0;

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
                    // Tab / Up / Down / Backspace / Delete / arrows (Shift-extends) / Ctrl+A,C,V → field.
                    _settingsPanel.HandleKey(vk, ctrl, shift);
                    return IntPtr.Zero;
                }

                // Esc hides the overlay (does NOT exit; the app exits only via tray Quit).
                if (vk == Win32.VK_ESCAPE)
                {
                    BeginDismiss();
                    return IntPtr.Zero;
                }
                if (_visible)
                {
                    if (ctrl)
                    {
                        // Ctrl+A / Ctrl+C / Ctrl+V — only when Ctrl is held.
                        if      (vk == Win32.VK_A) { _inputField.SelectAll();      return IntPtr.Zero; }
                        else if (vk == Win32.VK_C)
                        {
                            // Copy the query selection if there is one; otherwise copy any answer-row
                            // selection (so Ctrl+C works for the streamed answer text too).
                            if (_inputField.HasSelection) _inputField.CopySelection();
                            else                          CopyAnswerSelection();
                            return IntPtr.Zero;
                        }
                        else if (vk == Win32.VK_V) { _inputField.Paste();          return IntPtr.Zero; }
                    }
                    else
                    {
                        // Navigation / deletion keys (not Ctrl-modified). Shift extends the selection.
                        if      (vk == Win32.VK_BACK)   { _inputField.Backspace();      return IntPtr.Zero; }
                        else if (vk == Win32.VK_DELETE) { _inputField.Delete();         return IntPtr.Zero; }
                        else if (vk == Win32.VK_LEFT)   { _inputField.MoveLeft(shift);  return IntPtr.Zero; }
                        else if (vk == Win32.VK_RIGHT)  { _inputField.MoveRight(shift); return IntPtr.Zero; }
                        else if (vk == Win32.VK_HOME)   { _inputField.MoveHome(shift);  return IntPtr.Zero; }
                        else if (vk == Win32.VK_END)    { _inputField.MoveEnd(shift);   return IntPtr.Zero; }
                        else if (vk == Win32.VK_UP)     { MoveQueryCaretLine(down: false, extend: shift); return IntPtr.Zero; }
                        else if (vk == Win32.VK_DOWN)   { MoveQueryCaretLine(down: true,  extend: shift); return IntPtr.Zero; }
                        else if (vk == Win32.VK_RETURN)
                        {
                            if (shift)
                            {
                                // Shift+Enter inserts a hard line break (the bar grows to fit it);
                                // DirectWrite breaks on '\n', so the layout/measure/caret all follow.
                                // The WM_CHAR for Enter is 0x0D (< 0x20) and is filtered out there,
                                // so this is the only place a newline enters the buffer.
                                _inputField.InsertText("\n");
                            }
                            else
                            {
                                // Submit the query: route + validate + start the background stream.
                                // All view-model mutation stays on this message thread.
                                _viewModel.Submit(_inputField.Text);
                                // macOS layout: the submitted query becomes the card TITLE (held by
                                // the view model) and the live field relocates to an EMPTY "Ask"
                                // follow-up bar at the card bottom. Clear it unless the submit was a
                                // no-op (whitespace), in which case the field already reads as empty.
                                if (!string.IsNullOrWhiteSpace(_inputField.Text))
                                    _inputField.Clear();
                            }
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
                // capture, not focus changes) — a drag never deactivates us anyway. Also ignore
                // while the file picker is open: the modal dialog steals focus and must NOT dismiss
                // the overlay (Task 5). _pickerOpen clears when the picker task completes.
                if (((int)wParam & 0xFFFF) == Win32.WA_INACTIVE)
                {
                    if (_pickerOpen)
                        return IntPtr.Zero;
                    BeginDismiss();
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
                if (_visible) { _dismissing = false; FinalizeHide(); }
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

    // Window-region (click-through) state. The region is re-applied only when the geometry
    // signature changes, so an idle (static) overlay never re-issues SetWindowRgn.
    private int _lastRgnSig;       // hash of the last applied geometry (0 = none applied yet)
    private bool _hasRegion;       // whether a non-null region is currently applied to the window

    /// <summary>
    /// Constrains the window to the visible bar (+ answer/settings card) via <see cref="Win32.SetWindowRgn"/>,
    /// so the transparent area around it is genuinely click-through (a DirectComposition window is not
    /// layered, so HTTRANSPARENT alone does NOT pass clicks to the apps behind — the region does).
    /// Coordinates are window-local px (WS_POPUP, so window origin == client/target origin). Re-applied
    /// only when the geometry changes; dropped entirely during the open-pop so the scaled glass isn't clipped.
    /// </summary>
    private void UpdateWindowRegion()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        // While the open-pop SCALE runs, the glass is drawn LARGER than its settled geometry (scaled
        // about the pill centre in the shader); a tight region would clip it. Drop the region (full
        // window) for that ~0.34s — the user just summoned the overlay and isn't clicking behind it —
        // then restore the tight region the moment the pop settles.
        if (_opening)
        {
            if (_hasRegion)
            {
                Win32.SetWindowRgn(_hwnd, IntPtr.Zero, true);
                _hasRegion = false;
                _lastRgnSig = 0;
            }
            return;
        }

        // A few px of slack so the squircle glass edge (fuller than the region's elliptical corner)
        // is never clipped. The slack is a harmless non-interactive band, not a click blocker.
        const int Inflate = 6;

        int curH = (int)MathF.Round(_curPillHeight);
        int pillLeft   = _margin - Inflate;
        int pillTop    = _margin - Inflate;
        int pillRight  = _margin + _pillWidth + Inflate;   // CreateRoundRectRgn right/bottom are exclusive
        int pillBottom = _margin + curH + Inflate;
        int pillEllipse = Math.Min(_pillWidth + Inflate * 2, curH + Inflate * 2); // capsule ends

        (float cl, float ct, float cw, float chh) = _glassRenderer?.CardRectPx ?? default;
        bool hasCard = _glassRenderer is not null && cw > 1f && chh > 1f;

        // Skip the call when nothing moved (idle is static): pill bottom/right + card rect + corner.
        int sig = HashCode.Combine(pillBottom, pillRight, hasCard,
            (int)cl, (int)ct, (int)cw, (int)(chh + _curCornerR));
        if (_hasRegion && sig == _lastRgnSig)
            return;

        IntPtr rgn = Win32.CreateRoundRectRgn(pillLeft, pillTop, pillRight, pillBottom, pillEllipse, pillEllipse);
        if (hasCard)
        {
            int cardEllipse = (int)MathF.Round(_curCornerR * 2f) + Inflate * 2;
            IntPtr cardRgn = Win32.CreateRoundRectRgn(
                (int)cl - Inflate, (int)ct - Inflate,
                (int)(cl + cw) + Inflate, (int)(ct + chh) + Inflate,
                cardEllipse, cardEllipse);
            IntPtr combined = Win32.CreateRectRgn(0, 0, 0, 0);
            Win32.CombineRgn(combined, rgn, cardRgn, Win32.RGN_OR);
            Win32.DeleteObject(rgn);
            Win32.DeleteObject(cardRgn);
            rgn = combined;
        }

        // SetWindowRgn takes ownership of the region handle on success — do not delete it afterwards.
        Win32.SetWindowRgn(_hwnd, rgn, true);
        _hasRegion = true;
        _lastRgnSig = sig;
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

        // The pill is centred in the padded window, inset by `_margin` on every side, and grows
        // DOWNWARD to _curPillHeight as a wrapped multi-line query expands it. Match the hit region
        // to the VISIBLE bar EXACTLY: the same grown height AND the same rounded-capsule shape
        // (corner radius = base half-height, the radius the shader draws — see GlassRenderer
        // UpdateParamsBuffer). So the hitbox expands with the bar, and the transparent rounded
        // corners fall through (HTTRANSPARENT) instead of dragging the window.
        float pillLeft = win.Left + _margin;
        float pillTop  = win.Top + _margin;
        float pillR    = _pillHeight * 0.5f; // capsule corner radius (base half-height)
        if (PointInRoundedRect(x, y, pillLeft, pillTop, _pillWidth, _curPillHeight, pillR))
            return Win32.HTCLIENT;

        // The card region below the pill must also receive client mouse messages when it holds
        // interactive text: the settings panel (field/model clicks) OR streamed answer rows (text
        // selection). Map the renderer's card rect (target px == client px) to screen px.
        if (_glassRenderer is not null && (_settingsOpen || _viewModel.Rows.Count > 0))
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
    /// True when point (x,y) is inside the rounded rectangle [left,top,width,height] with corner
    /// radius <paramref name="radius"/> — i.e. inside the rect AND, in a corner zone, within the
    /// corner arc. Used so the pill hit region matches the VISIBLE rounded-capsule bar exactly
    /// (the transparent corners outside the arc are not "on the bar"). Radius is clamped to half
    /// the smaller side so it can never exceed the rect.
    /// </summary>
    private static bool PointInRoundedRect(int x, int y, float left, float top, float width, float height, float radius)
    {
        float right = left + width, bottom = top + height;
        if (x < left || x > right || y < top || y > bottom)
            return false;
        float r = MathF.Min(radius, MathF.Min(width, height) * 0.5f);
        // Distance past the inner edge band in each axis (0 along the straight edges / centre).
        float cxL = left + r, cxR = right - r, cyT = top + r, cyB = bottom - r;
        float dx = x < cxL ? cxL - x : (x > cxR ? x - cxR : 0f);
        float dy = y < cyT ? cyT - y : (y > cyB ? y - cyB : 0f);
        // Inside the cross of the rect unless in a corner zone, where both dx,dy > 0 and the
        // point must lie within the corner arc.
        return dx * dx + dy * dy <= r * r;
    }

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

        // Model list. Map the click through the scroll offset; only rows inside the visible band
        // [ModelListTop, ListBottom) are selectable.
        if (y >= lay.ModelListTop && y < lay.ListBottom && x >= lay.Left && x < lay.Right)
        {
            int idx = (int)((y - lay.ModelListTop + _modelScrollPx) / lay.RowH);
            if (idx >= 0 && idx < _settingsPanel.Models.Count)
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
