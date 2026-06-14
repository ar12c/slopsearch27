using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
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
    private const int TimerAutoClose = 1;
    private const int TimerRender = 2;
    private const int HotkeyDump = 1;        // Ctrl+Alt+S -> dump composite preview BMP

    private Win32.WndProc? _wndProcDelegate; // keep alive against GC
    private IntPtr _hwnd;
    private object? _dispatcherController;

    private Compositor? _compositor;
    private DesktopWindowTarget? _target;
    private GlassRenderer? _glassRenderer;

    private int _dumpIndex;
    private bool _vsyncPaced;   // true when the host loop paces on the frame-latency waitable

    // Pill geometry (physical px) so WM_NCHITTEST can map a press to the visible glass.
    private int _pillWidth;
    private int _pillHeight;
    private int _margin;

    // Self-driven drag state. We move the window via SetWindowPos instead of handing off to
    // Windows' modal move loop, so the vsync-paced render loop keeps running and the live
    // refraction tracks the cursor at the full refresh rate while dragging. Anchor = the
    // cursor's offset from the window origin (screen px) captured at button-down.
    private bool _dragging;
    private int _dragAnchorX;
    private int _dragAnchorY;

    public IntPtr Hwnd => _hwnd;

    public void Run(int pillWidth, int pillHeight, int margin, int autoCloseMs)
    {
        // The window is padded by `margin` on every side so the pill's outer drop shadow
        // has room to render (the pill itself stays pillWidth x pillHeight, centred).
        int winW = pillWidth + margin * 2;
        int winH = pillHeight + margin * 2;

        _pillWidth = pillWidth;
        _pillHeight = pillHeight;
        _margin = margin;

        EnsureDispatcherQueue();
        CreateWindow(winW, winH, margin);

        _compositor = new Compositor();
        Log("Created system Windows.UI.Composition.Compositor OK.");

        CreateTarget();
        BuildVisualTree(pillWidth, pillHeight, margin);

        // Auto-close timer (id 1) so the spike doesn't leave a window on screen.
        Win32.SetTimer(_hwnd, (UIntPtr)TimerAutoClose, (uint)autoCloseMs, IntPtr.Zero);
        // Rendering is driven by the vsync-paced loop in PumpMessages (or a fallback render
        // timer started there if the frame-latency waitable object is unavailable). A short
        // render timer is started only during a drag (WM_ENTERSIZEMOVE), see WndProc.

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);

        // Make the overlay invisible to its own monitor capture so the WGC backdrop feed
        // doesn't pick up the glass and form a feedback loop.
        if (!Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_EXCLUDEFROMCAPTURE))
            Log($"SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) failed, GetLastError={Marshal.GetLastWin32Error()} (capture feedback possible).");
        else
            Log("WDA_EXCLUDEFROMCAPTURE set; overlay excluded from its own capture.");

        // Because the overlay is excluded from ALL capture (incl. the OS snipping tools),
        // register a global hotkey to dump a pixel-accurate composite preview to a BMP.
        if (Win32.RegisterHotKey(_hwnd, HotkeyDump, Win32.MOD_CONTROL | Win32.MOD_ALT | Win32.MOD_NOREPEAT, Win32.VK_S))
            Log("Global hotkey Ctrl+Alt+S registered -> dumps a composite preview BMP to the Desktop.");
        else
            Log($"RegisterHotKey(Ctrl+Alt+S) failed, GetLastError={Marshal.GetLastWin32Error()} (use the auto-dump instead).");

        Log("Window shown. Pumping messages until auto-close...");
        PumpMessages();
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

        // Render the glass pill with Direct2D and bridge its swapchain into Composition.
        // The pill is centred in the padded window, so the capture crop is offset by `margin`.
        _glassRenderer = new GlassRenderer(width, height, _hwnd, margin, margin);
        _glassRenderer.Initialize(_compositor);
        glass.Brush = _compositor.CreateSurfaceBrush(_glassRenderer.Surface);

        // Center the pill in the window.
        glass.AnchorPoint = new Vector2(0.5f, 0.5f);
        glass.RelativeOffsetAdjustment = new Vector3(0.5f, 0.5f, 0f);

        root.Children.InsertAtTop(glass);
        Log("Visual tree built: glass-pill brush attached to DesktopWindowTarget root.");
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
                    _glassRenderer?.RenderFrame();
                    // Automatic preview dump disabled — press Ctrl+Alt+S to dump on demand.
                    return IntPtr.Zero;
                }
                // Auto-close (id 1): stop both timers and tear down.
                Win32.KillTimer(hWnd, (UIntPtr)TimerRender);
                Win32.KillTimer(hWnd, (UIntPtr)TimerAutoClose);
                Log("Auto-close timer fired; posting WM_CLOSE.");
                Win32.PostMessage(hWnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;
            case Win32.WM_HOTKEY:
                if ((int)wParam == HotkeyDump)
                    DumpPreview();
                return IntPtr.Zero;
            case Win32.WM_CLOSE:
                Win32.UnregisterHotKey(hWnd, HotkeyDump);
                Win32.DestroyWindow(hWnd);
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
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
                _glassRenderer?.RenderFrame();
            // r == WAIT_OBJECT_0 + 1 -> input pending; handled by the drain at loop top.
        }
        Log("Message loop exited cleanly (vsync-paced).");
    }

    private static void Log(string m) => Console.WriteLine($"[CompositorHost] {m}");

    public void Dispose()
    {
        _glassRenderer?.Dispose();
        _glassRenderer = null;
        if (_hwnd != IntPtr.Zero)
        {
            Win32.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }
}
