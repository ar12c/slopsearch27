using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
using Spotlight.Core.Ai;
using Spotlight.Shell.App;
using Spotlight.Shell.Input;
using Spotlight.Shell.Interop;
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
        // SettingsSource reads %AppData% / OPENAI_API_KEY (Task 8 replaces it with DPAPI).
        string? systemPrompt = SystemPromptProvider.Resolve();
        _viewModel = new SpotlightViewModel(new AiClient(), systemPrompt, SettingsSource.Load)
        {
            // Task 8 wires this to open the real settings panel; for now log the intent.
            RequestOpenSettings = () => Log("RequestOpenSettings: would open settings panel (Task 8)."),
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
        _glassRenderer?.ResumeCapture();
        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
        Win32.SetForegroundWindow(_hwnd);
        Win32.SetFocus(_hwnd);
        Log("Overlay summoned (shown, foreground, focused; capture resumed).");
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

        IReadOnlyList<AnswerRow> rows = _viewModel.Rows;
        _renderRows.Clear();
        for (int i = 0; i < rows.Count; i++)
        {
            AnswerRow r = rows[i];
            _renderRows.Add(new RenderRow(r.Text, r.IsError, r.IsCitation));
        }

        // Feed the merged-body geometry to the shader. Coordinates are render-target pixels
        // with the ORIGIN AT THE WINDOW CENTRE (the basis the shader uses: p = uv*size - size/2).
        // The pill stays top-centred and unmoved; the card sits below it with a gap. The card is
        // shown (fused to the pill) only when there is answer content — Streaming/Answered/Error
        // or any rows — otherwise it is collapsed offscreen so ONLY the pill renders (Task 5 is a
        // hard on/off gate; Task 6 animates the split).
        UpdateBodyGeometry();

        _glassRenderer?.RenderFrame(_inputField.Text, _inputField.CaretIndex, _renderRows);
    }

    /// <summary>
    /// Computes the pill + card centres/half-extents (window-centre-origin px) and the show/hide
    /// gate from the view-model state, then hands them to the renderer's merged-body shader.
    /// </summary>
    private void UpdateBodyGeometry()
    {
        if (_glassRenderer is null)
            return;

        float halfW = _winWidth * 0.5f;
        float halfH = _winHeight * 0.5f;

        // Pill: top-centred, inset by `margin` from the window top. Centre in top-left px is
        // (winW/2, margin + pillHeight/2); shift to window-centre origin by subtracting (halfW,halfH).
        var pillCenter = new Vector2(0f, (_margin + _pillHeight * 0.5f) - halfH);
        var pillHalf   = new Vector2(_pillWidth * 0.5f, _pillHeight * 0.5f);

        // Card: directly below the pill with `_cardGap` of clear space, same width as the pill.
        float cardTopY = _margin + _pillHeight + _cardGap;             // top-left px
        var cardCenter = new Vector2(0f, (cardTopY + _cardHeight * 0.5f) - halfH);
        var cardHalf   = new Vector2(_pillWidth * 0.5f, _cardHeight * 0.5f);

        SpotlightState state = _viewModel.State;
        bool cardShown = _renderRows.Count > 0
                         || state == SpotlightState.Looking
                         || state == SpotlightState.Streaming
                         || state == SpotlightState.Answered
                         || state == SpotlightState.Error;

        _glassRenderer.SetBodyGeometry(pillCenter, pillHalf, cardCenter, cardHalf, cardShown);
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
                // Esc hides the overlay (does NOT exit; the app exits only via tray Quit).
                if ((int)wParam == Win32.VK_ESCAPE)
                {
                    Hide();
                    return IntPtr.Zero;
                }
                if (_visible)
                {
                    bool ctrl = (Win32.GetKeyState(Win32.VK_CONTROL) & 0x8000) != 0;
                    int vk = (int)wParam;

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

            case Win32.WM_CHAR:
            {
                // WM_CHAR delivers translated Unicode code units (UTF-16). Filter:
                //   - codepoints < 0x20 are control characters (Backspace=0x08, Enter=0x0D,
                //     Tab=0x09, etc.) — already handled via WM_KEYDOWN or not handled at all.
                //   - Surrogate pairs (0xD800–0xDFFF) — rare; skip for v1 (no IME, no emoji).
                char ch = (char)(uint)wParam;
                if (_visible && ch >= 0x20 && (ch < 0xD800 || ch > 0xDFFF))
                {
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
        return onPill ? Win32.HTCLIENT : Win32.HTTRANSPARENT;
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
