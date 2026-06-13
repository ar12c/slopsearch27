using System.Runtime.InteropServices;
using WinRT;

namespace Spotlight.Shell.Interop;

/// <summary>
/// Minimal P/Invoke + COM interop required for the compositor-hosting viability spike.
/// Only the surface needed to (a) create a transparent frameless topmost Win32 window and
/// (b) attach a system <c>Windows.UI.Composition.Compositor</c> to it via
/// <c>ICompositorDesktopInterop.CreateDesktopWindowTarget</c>.
/// </summary>
internal static class Win32
{
    // ---- Window class / message loop ----------------------------------

    public const uint CS_HREDRAW = 0x0002;
    public const uint CS_VREDRAW = 0x0001;

    // Extended styles
    public const int WS_EX_NOREDIRECTIONBITMAP = 0x00200000; // per-pixel transparency w/ Composition
    public const int WS_EX_TOPMOST = 0x00000008;
    public const int WS_EX_TOOLWINDOW = 0x00000080;          // keep off the taskbar
    public const int WS_EX_LAYERED = 0x00080000;

    // Styles
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int WS_VISIBLE = 0x10000000;

    public const uint SW_SHOW = 5;
    public const uint SW_HIDE = 0;

    public const uint WM_DESTROY = 0x0002;
    public const uint WM_CLOSE = 0x0010;
    public const uint WM_TIMER = 0x0113;

    public const int GWLP_USERDATA = -21;

    [StructLayout(LayoutKind.Sequential)]
    public struct WNDCLASSEX
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public IntPtr lpszMenuName;
        public IntPtr lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    public delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowEx(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    // Atom overload: lpClassName is the ushort atom returned by RegisterClassEx, packed
    // into the low word of an IntPtr. This avoids any class-name string lookup ambiguity.
    [DllImport("user32.dll", SetLastError = true, EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    public static extern IntPtr CreateWindowExAtom(
        int dwExStyle, IntPtr lpClassName, string? lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    public static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, uint nCmdShow);

    [DllImport("user32.dll")]
    public static extern IntPtr DefWindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool GetMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    public static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern IntPtr DispatchMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern void PostQuitMessage(int nExitCode);

    [DllImport("user32.dll")]
    public static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern UIntPtr SetTimer(IntPtr hWnd, UIntPtr nIDEvent, uint uElapse, IntPtr lpTimerFunc);

    [DllImport("user32.dll")]
    public static extern bool KillTimer(IntPtr hWnd, UIntPtr uIDEvent);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    // ---- Dispatcher queue (required before creating a Compositor on a thread) ----

    public enum DISPATCHERQUEUE_THREAD_APARTMENTTYPE
    {
        DQTAT_COM_NONE = 0,
        DQTAT_COM_ASTA = 1,
        DQTAT_COM_STA = 2
    }

    public enum DISPATCHERQUEUE_THREAD_TYPE
    {
        DQTYPE_THREAD_DEDICATED = 1,
        DQTYPE_THREAD_CURRENT = 2
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DispatcherQueueOptions
    {
        public int dwSize;
        public DISPATCHERQUEUE_THREAD_TYPE threadType;
        public DISPATCHERQUEUE_THREAD_APARTMENTTYPE apartmentType;
    }

    [DllImport("CoreMessaging.dll")]
    public static extern int CreateDispatcherQueueController(
        DispatcherQueueOptions options,
        [MarshalAs(UnmanagedType.IUnknown)] out object dispatcherQueueController);
}

/// <summary>
/// COM interop for <c>ICompositorDesktopInterop</c> — the bridge that lets a
/// system <c>Windows.UI.Composition.Compositor</c> render into a raw HWND.
/// IID: 29E691FA-4567-4DCA-B319-D0F207EB6807.
/// </summary>
[ComImport]
[Guid("29E691FA-4567-4DCA-B319-D0F207EB6807")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICompositorDesktopInterop
{
    void CreateDesktopWindowTarget(
        IntPtr hwndTarget,
        [MarshalAs(UnmanagedType.Bool)] bool isTopmost,
        out IntPtr result);

    void EnsureOnThread(int threadId);
}

/// <summary>
/// COM interop for <c>ICompositorInterop</c> — bridges native DXGI/D3D resources into the
/// system <c>Windows.UI.Composition.Compositor</c>. Used here to wrap a Direct2D-rendered
/// composition swapchain as an <c>ICompositionSurface</c>.
/// IID: 25297D5C-3AD4-4C9C-B5CF-E36A38512330.
/// Vtable order must match the native interface exactly.
/// </summary>
[ComImport]
[Guid("25297D5C-3AD4-4C9C-B5CF-E36A38512330")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface ICompositorInterop
{
    void CreateCompositionSurfaceForHandle(IntPtr swapChain, out IntPtr result);

    void CreateCompositionSurfaceForSwapChain(IntPtr swapChain, out IntPtr result);

    void CreateGraphicsDevice(IntPtr renderingDevice, out IntPtr result);
}
