using System.Numerics;
using System.Runtime.InteropServices;
using Windows.UI;
using Windows.UI.Composition;
using Windows.UI.Composition.Desktop;
using WinRT;
using Spotlight.Shell.Interop;

namespace Spotlight.Shell.Composition;

/// <summary>
/// Hosts a SYSTEM <see cref="Windows.UI.Composition.Compositor"/> inside a transparent,
/// frameless, always-on-top, taskbar-less Win32 window and draws a single rounded
/// "glass" sprite. Also runs the Win2D interop probe.
/// </summary>
internal sealed class CompositorHost : IDisposable
{
    private const string ClassName = "SpotlightSpikeWindow";

    private Win32.WndProc? _wndProcDelegate; // keep alive against GC
    private IntPtr _hwnd;
    private object? _dispatcherController;

    private Compositor? _compositor;
    private DesktopWindowTarget? _target;

    public IntPtr Hwnd => _hwnd;

    public void Run(int width, int height, int autoCloseMs)
    {
        EnsureDispatcherQueue();
        CreateWindow(width, height);

        _compositor = new Compositor();
        Log("Created system Windows.UI.Composition.Compositor OK.");

        CreateTarget();
        BuildVisualTree(width, height);

        // ---- Win2D interop probe (Question 2) ----
        Win2DProbe.Run(_compositor);

        // Auto-close timer so the spike doesn't leave a window on screen.
        Win32.SetTimer(_hwnd, (UIntPtr)1, (uint)autoCloseMs, IntPtr.Zero);

        Win32.ShowWindow(_hwnd, Win32.SW_SHOW);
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

        // Center on a notional 1920x1080; exact placement is irrelevant for the spike.
        int x = (1920 - width) / 2;
        int y = 200;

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

        // The "glass" pill: rounded rect, semi-transparent dark fill.
        var glass = _compositor.CreateSpriteVisual();
        glass.Size = new Vector2(width, height);

        // Semi-transparent dark brush (premultiplied alpha handled by Composition).
        var brush = _compositor.CreateColorBrush(Color.FromArgb(180, 18, 18, 22));
        glass.Brush = brush;

        // Round the corners via a clip with a rounded-rect geometry surrogate:
        // RoundedRectangleClip is not on Windows.UI.Composition pre-Win11 in all SDKs,
        // so we approximate using a rectangle clip; corner rounding for the real app
        // will use a Win2D/D2D mask or CompositionRoundedRectangleGeometry where present.
        try
        {
            var geo = _compositor.CreateRoundedRectangleGeometry();
            geo.Size = new Vector2(width, height);
            geo.CornerRadius = new Vector2(24, 24);
            var clip = _compositor.CreateGeometricClip(geo);
            glass.Clip = clip;
            Log("Applied CompositionRoundedRectangleGeometry corner radius 24.");
        }
        catch (Exception ex)
        {
            Log($"Rounded-rect geometry clip unavailable ({ex.GetType().Name}: {ex.Message}); proceeding with square sprite.");
        }

        root.Children.InsertAtTop(glass);
        Log("Visual tree built: rounded glass SpriteVisual attached to DesktopWindowTarget root.");
    }

    private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case Win32.WM_TIMER:
                Win32.KillTimer(hWnd, (UIntPtr)1);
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
        if (_hwnd != IntPtr.Zero)
        {
            Win32.DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }
}
