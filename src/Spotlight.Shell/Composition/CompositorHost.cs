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
/// "glass" sprite. Also runs the Win2D interop probe.
/// </summary>
internal sealed class CompositorHost : IDisposable
{
    private const string ClassName = "SpotlightSpikeWindow";
    private const int TimerAutoClose = 1;
    private const int TimerRender = 2;

    private Win32.WndProc? _wndProcDelegate; // keep alive against GC
    private IntPtr _hwnd;
    private object? _dispatcherController;

    private Compositor? _compositor;
    private DesktopWindowTarget? _target;
    private GlassRenderer? _glassRenderer;

    public IntPtr Hwnd => _hwnd;

    public void Run(int width, int height, int autoCloseMs)
    {
        EnsureDispatcherQueue();
        CreateWindow(width, height);

        _compositor = new Compositor();
        Log("Created system Windows.UI.Composition.Compositor OK.");

        CreateTarget();
        BuildVisualTree(width, height);

        // Auto-close timer (id 1) so the spike doesn't leave a window on screen.
        Win32.SetTimer(_hwnd, (UIntPtr)TimerAutoClose, (uint)autoCloseMs, IntPtr.Zero);
        // Render timer (id 2) ~60fps drives the live refraction loop.
        Win32.SetTimer(_hwnd, (UIntPtr)TimerRender, 16, IntPtr.Zero);

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);

        // Make the overlay invisible to its own monitor capture (no feedback loop).
        if (!Win32.SetWindowDisplayAffinity(_hwnd, Win32.WDA_EXCLUDEFROMCAPTURE))
            Log($"SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) failed, GetLastError={Marshal.GetLastWin32Error()} (capture feedback possible).");
        else
            Log("WDA_EXCLUDEFROMCAPTURE set; overlay excluded from its own capture.");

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

    private void CreateWindow(int width, int height)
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
        int y = screenH / 5;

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

    private void BuildVisualTree(int width, int height)
    {
        var root = _compositor!.CreateContainerVisual();
        root.RelativeSizeAdjustment = Vector2.One;
        _target!.Root = root;

        // Render the glass pill with Direct2D and bridge its swapchain into Composition.
        _glassRenderer = new GlassRenderer(width, height, _hwnd);
        _glassRenderer.Initialize(_compositor);

        var brush = _compositor.CreateSurfaceBrush(_glassRenderer.Surface);

        var glass = _compositor.CreateSpriteVisual();
        glass.Size = new Vector2(width, height);
        glass.Brush = brush;

        // Center the pill in the window.
        glass.AnchorPoint = new Vector2(0.5f, 0.5f);
        glass.RelativeOffsetAdjustment = new Vector3(0.5f, 0.5f, 0f);

        root.Children.InsertAtTop(glass);
        Log("Visual tree built: D2D glass-pill swapchain surface brush attached to DesktopWindowTarget root.");
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_TIMER:
                int timerId = (int)wParam;
                if (timerId == TimerRender)
                {
                    _glassRenderer?.RenderFrame();
                    return IntPtr.Zero;
                }
                // Auto-close (id 1): stop both timers and tear down.
                Win32.KillTimer(hWnd, (UIntPtr)TimerRender);
                Win32.KillTimer(hWnd, (UIntPtr)TimerAutoClose);
                Log("Auto-close timer fired; posting WM_CLOSE.");
                Win32.PostMessage(hWnd, Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
                return IntPtr.Zero;
            case Win32.WM_CLOSE:
                Win32.DestroyWindow(hWnd);
                return IntPtr.Zero;
            case Win32.WM_DESTROY:
                Win32.PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return Win32.DefWindowProc(hWnd, msg, wParam, lParam);
    }

    private void PumpMessages()
    {
        while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0))
        {
            Win32.TranslateMessage(ref msg);
            Win32.DispatchMessage(ref msg);
        }
        Log("Message loop exited cleanly.");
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
