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
    public const uint CS_DBLCLKS = 0x0008;   // window class receives WM_*BUTTONDBLCLK (word-select)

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
    public const uint WM_HOTKEY = 0x0312;
    public const uint WM_NCHITTEST = 0x0084;
    public const uint WM_MOVING = 0x0216;
    public const uint WM_QUIT = 0x0012;
    public const uint WM_ENTERSIZEMOVE = 0x0231;
    public const uint WM_EXITSIZEMOVE = 0x0232;

    // Keyboard + activation/focus (Esc-to-hide, focus-loss-to-hide, text input).
    public const uint WM_KEYDOWN = 0x0100;
    public const uint WM_CHAR   = 0x0102;   // translated printable character (via TranslateMessage)
    public const uint WM_ACTIVATE = 0x0006;
    public const uint WM_KILLFOCUS = 0x0008;
    public const uint WM_COMMAND = 0x0111;
    public const int WA_INACTIVE = 0;
    public const int VK_ESCAPE = 0x1B;
    public const uint VK_SPACE = 0x20;

    // Navigation / editing virtual keys used by TextInputField.
    public const int VK_BACK    = 0x08;   // Backspace
    public const int VK_DELETE  = 0x2E;   // Delete
    public const int VK_LEFT    = 0x25;   // Left arrow
    public const int VK_RIGHT   = 0x27;   // Right arrow
    public const int VK_HOME    = 0x24;
    public const int VK_END     = 0x23;
    public const int VK_RETURN  = 0x0D;   // Enter — reserved for Task 4 (not handled yet)
    public const int VK_CONTROL = 0x11;
    public const int VK_SHIFT   = 0x10;   // Shift — extends a text selection on arrow/Home/End
    public const int VK_A       = 0x41;   // Ctrl+A  select-all
    public const int VK_C       = 0x43;   // Ctrl+C  copy
    public const int VK_V       = 0x56;   // Ctrl+V  paste
    public const int VK_TAB     = 0x09;   // Tab — cycles the settings-panel focused field (Task 8)
    public const int VK_UP      = 0x26;   // Up arrow — settings model-list selection (Task 8)
    public const int VK_DOWN    = 0x28;   // Down arrow — settings model-list selection (Task 8)

    /// <summary>
    /// Returns the async key-state of <paramref name="vKey"/>. The high-order bit (0x8000)
    /// is set when the key is physically held down.
    /// </summary>
    [DllImport("user32.dll")]
    public static extern short GetKeyState(int vKey);

    // Base for application-defined window messages. Used for the tray icon callback.
    public const uint WM_APP = 0x8000;

    // Mouse messages for self-driven (non-modal) window dragging.
    public const uint WM_MOUSEMOVE = 0x0200;
    public const uint WM_LBUTTONDOWN = 0x0201;
    public const uint WM_LBUTTONUP = 0x0202;
    public const uint WM_LBUTTONDBLCLK = 0x0203;   // double-click → word-select (needs CS_DBLCLKS)
    public const uint WM_MOUSEWHEEL = 0x020A;       // vertical wheel → scroll the settings model list
    public const uint WM_CAPTURECHANGED = 0x0215;

    // Message-pump / wait constants for the vsync-paced render loop.
    public const uint PM_REMOVE = 0x0001;
    public const uint QS_ALLINPUT = 0x04FF;
    public const uint MWMO_INPUTAVAILABLE = 0x0004;
    public const uint INFINITE = 0xFFFFFFFF;
    public const uint WAIT_OBJECT_0 = 0x00000000;

    // WM_NCHITTEST return codes. Returning HTCAPTION for a press anywhere on the
    // window makes Windows run its built-in move loop (click-anywhere drag).
    // HTTRANSPARENT lets the click fall through to whatever is behind the window.
    public const int HTTRANSPARENT = -1;
    public const int HTCLIENT = 1;
    public const int HTCAPTION = 2;

    // Global hotkey modifiers / virtual keys (RegisterHotKey).
    public const uint MOD_ALT = 0x0001;
    public const uint MOD_CONTROL = 0x0002;
    public const uint MOD_SHIFT = 0x0004;
    public const uint MOD_NOREPEAT = 0x4000;
    public const uint VK_S = 0x53;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool UnregisterHotKey(IntPtr hWnd, int id);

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
    public static extern bool PeekMessage(out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint MsgWaitForMultipleObjectsEx(
        uint nCount, IntPtr[] pHandles, uint dwMilliseconds, uint dwWakeMask, uint dwFlags);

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

    // ---- Foreground / keyboard focus (summon: bring up + take focus so typing works) ----

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    // ---- Tray icon (Shell_NotifyIcon) + context-menu (Quit) ----

    public const uint NIM_ADD = 0x00000000;
    public const uint NIM_DELETE = 0x00000002;
    public const uint NIF_MESSAGE = 0x00000001;
    public const uint NIF_ICON = 0x00000002;
    public const uint NIF_TIP = 0x00000004;

    // Tray callback notifications (sent in lParam of the WM_APP callback message).
    public const uint WM_LBUTTONUP_TRAY = 0x0202;   // WM_LBUTTONUP
    public const uint WM_RBUTTONUP_TRAY = 0x0205;   // WM_RBUTTONUP

    public const uint MF_STRING = 0x00000000;
    public const uint TPM_RIGHTBUTTON = 0x0002;
    public const uint TPM_RETURNCMD = 0x0100;

    public const int IDI_APPLICATION = 32512;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    public static extern IntPtr LoadIcon(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    public static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool AppendMenu(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string lpNewItem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    public static extern int TrackPopupMenu(
        IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    // ---- Mouse capture + window move (custom drag, NO OS modal move loop) -------------
    // Returning HTCAPTION from WM_NCHITTEST would make Windows run its built-in modal move
    // loop, which pumps its OWN messages and suspends our vsync-paced render loop — the live
    // refraction would judder while dragging. Instead we report HTCLIENT, capture the mouse,
    // and reposition with SetWindowPos so the render loop keeps running at the refresh rate.

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ReleaseCapture();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out POINT lpPoint);

    // Move-only, non-activating, z-order-preserving reposition.
    public const uint SWP_NOSIZE = 0x0001;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    // ---- Window region (input + display shaping) ----------------------
    // A DirectComposition window (WS_EX_NOREDIRECTIONBITMAP) is NOT layered, so returning
    // HTTRANSPARENT from WM_NCHITTEST does not pass clicks through to the apps behind it — the
    // whole rectangular window swallows input. Constraining the window to a REGION makes the OS
    // treat everything outside it as "not the window": clicks there fall through, and only the
    // region is drawn. We shape the region to the visible pill (+ answer card) so the empty space
    // around the bar is click-through. SetWindowRgn takes ownership of the HRGN passed to it.
    public const int RGN_OR = 2;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, [MarshalAs(UnmanagedType.Bool)] bool bRedraw);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRoundRectRgn(int x1, int y1, int x2, int y2, int w, int h);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateRectRgn(int x1, int y1, int x2, int y2);

    [DllImport("gdi32.dll")]
    public static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteObject(IntPtr ho);


    [DllImport("kernel32.dll")]
    public static extern IntPtr GetModuleHandle(string? lpModuleName);

    // ---- Monitor / window geometry (for cropping the captured desktop) ----

    public const uint MONITOR_DEFAULTTONEAREST = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;

        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    // ---- Display affinity (exclude the overlay from its own capture) ----

    // WDA_EXCLUDEFROMCAPTURE renders the window normally to the user but makes it
    // invisible to screen-capture APIs (incl. our own WGC monitor capture), which
    // is essential to avoid an infinite refraction feedback loop.
    public const uint WDA_NONE = 0x00000000;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    // ---- DPI awareness ----

    // The overlay refracts a WGC capture, which is always in PHYSICAL pixels. The window
    // geometry (GetWindowRect, CreateWindowEx coords) must therefore also be in physical
    // pixels, or the cropped backdrop region won't line up with what's behind the pill on a
    // scaled display. Declaring Per-Monitor-V2 awareness makes all of this physical-pixel.
    // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 == (HANDLE)-4. Win10 1703+.
    public static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = (IntPtr)(-4);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    // Primary-monitor size in physical pixels (Per-Monitor-V2 aware). SM_CXSCREEN/SM_CYSCREEN.
    public const int SM_CXSCREEN = 0;
    public const int SM_CYSCREEN = 1;

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    // ---- Windows.Graphics.Capture / Direct3D interop free functions ----

    // Wraps a DXGI device as a WinRT IDirect3DDevice (IInspectable). Lives in d3d11.dll.
    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", SetLastError = true)]
    public static extern int CreateDirect3D11DeviceFromDXGIDevice(IntPtr dxgiDevice, out IntPtr graphicsDevice);

    // ---- Clipboard (CF_UNICODETEXT) — used by Win32Clipboard in TextInputField.cs ----

    public const uint CF_UNICODETEXT = 13;
    public const uint GMEM_MOVEABLE  = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseClipboard();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    public static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll")]
    public static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern UIntPtr GlobalSize(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GlobalFree(IntPtr hMem);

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

    // ---- File open dialog (IFileOpenDialog) -----------------------------
    // Common Item Dialog COM API used by FilePicker.cs to show the native file picker
    // (paperclip attach). The dialog is modal and MUST run on an STA thread (see FilePicker).
    //
    // CLSCTX for the in-process dialog server.
    public const uint CLSCTX_INPROC_SERVER = 0x1;

    // CLSID/IIDs for the Common Item Dialog. Passed to CoCreateInstance / QueryInterface.
    public static readonly Guid CLSID_FileOpenDialog = new("DC1C5A9C-E88A-4DDE-A5A1-60F82A20AEF7");
    public static readonly Guid IID_IFileOpenDialog  = new("D57C7288-D4AD-4768-BE02-9D969532D960");
    public static readonly Guid IID_IShellItem       = new("43826D1E-E718-42EE-BC55-A1E261C37BFE");
    public static readonly Guid IID_IShellItemArray  = new("B63EA76D-1F85-456F-A19C-48159EFA858B");

    // FILEOPENDIALOGOPTIONS (FOS_*) flags set via IFileDialog::SetOptions. Only the subset
    // we need is declared here.
    public const uint FOS_FORCEFILESYSTEM  = 0x40;     // only file-system items (real paths)
    public const uint FOS_ALLOWMULTISELECT = 0x200;    // multi-file selection
    public const uint FOS_PATHMUSTEXIST    = 0x800;
    public const uint FOS_FILEMUSTEXIST    = 0x1000;

    // HRESULT returned by IModalWindow::Show when the user cancels the dialog.
    // == HRESULT_FROM_WIN32(ERROR_CANCELLED).
    public const int ERROR_CANCELLED_HRESULT = unchecked((int)0x800704C7);

    // SIGDN: form of the display name requested via IShellItem::GetDisplayName.
    // We only ever ask for the full file-system path.
    public enum SIGDN : uint
    {
        SIGDN_FILESYSPATH = 0x80058000,
    }

    // File-type filter row for IFileDialog::SetFileTypes (one per dropdown entry).
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct COMDLG_FILTERSPEC
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string pszName;   // display label, e.g. "Images"
        [MarshalAs(UnmanagedType.LPWStr)] public string pszSpec;   // ";"-separated pattern, e.g. "*.png;*.jpg"
    }

    // ole32!CoCreateInstance — used to instantiate the FileOpenDialog COM server. The
    // returned IFileOpenDialog is marshaled as the managed interface declared below.
    [DllImport("ole32.dll")]
    public static extern int CoCreateInstance(
        in Guid rclsid,
        IntPtr pUnkOuter,
        uint dwClsContext,
        in Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out object ppv);
}

/// <summary>
/// <c>IFileOpenDialog</c> as a single flattened interface that declares EVERY vtable slot,
/// in order, from <c>IModalWindow</c> → <c>IFileDialog</c> → <c>IFileOpenDialog</c>. COM
/// dispatches purely by vtable index, so the slot order below MUST match the native layout
/// exactly; methods we never call are still declared (as stubs) so the indices line up.
/// IID: D57C7288-D4AD-4768-BE02-9D969532D960.
/// </summary>
/// <remarks>
/// Unused-parameter shapes for the stubbed slots are kept loose (<c>IntPtr</c>) on purpose —
/// we never invoke them, so their exact marshaling is irrelevant; only the slot count matters.
/// </remarks>
[ComImport]
[Guid("D57C7288-D4AD-4768-BE02-9D969532D960")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IFileOpenDialog
{
    // --- IModalWindow (1 method) -------------------------------------------------------
    // Slot 3 (after IUnknown's QueryInterface/AddRef/Release). Returns HRESULT via
    // PreserveSig so we can inspect S_OK vs the cancel HRESULT without an exception.
    [PreserveSig] int Show(IntPtr hwndOwner);                                           // [3]

    // --- IFileDialog (inherits IModalWindow; adds slots [4]..[27]) ----------------------
    void SetFileTypes(uint cFileTypes, [In] Win32.COMDLG_FILTERSPEC[] rgFilterSpec);     // [4]
    void SetFileTypeIndex(uint iFileType);                                               // [5]
    void GetFileTypeIndex(out uint piFileType);                                          // [6]
    void Advise(IntPtr pfde, out uint pdwCookie);                                        // [7]  (unused)
    void Unadvise(uint dwCookie);                                                        // [8]  (unused)
    void SetOptions(uint fos);                                                           // [9]
    void GetOptions(out uint pfos);                                                      // [10]
    void SetDefaultFolder(IntPtr psi);                                                   // [11] (unused)
    void SetFolder(IntPtr psi);                                                          // [12] (unused)
    void GetFolder(out IntPtr ppsi);                                                     // [13] (unused)
    void GetCurrentSelection(out IntPtr ppsi);                                           // [14] (unused)
    void SetFileName([MarshalAs(UnmanagedType.LPWStr)] string pszName);                  // [15] (unused)
    void GetFileName([MarshalAs(UnmanagedType.LPWStr)] out string pszName);              // [16] (unused)
    void SetTitle([MarshalAs(UnmanagedType.LPWStr)] string pszTitle);                    // [17]
    void SetOkButtonLabel([MarshalAs(UnmanagedType.LPWStr)] string pszText);             // [18] (unused)
    void SetFileNameLabel([MarshalAs(UnmanagedType.LPWStr)] string pszLabel);            // [19] (unused)
    void GetResult(out IShellItem ppsi);                                                 // [20] single-result fallback
    void AddPlace(IntPtr psi, int fdap);                                                 // [21] (unused)
    void SetDefaultExtension([MarshalAs(UnmanagedType.LPWStr)] string pszDefaultExt);    // [22] (unused)
    void Close(int hr);                                                                  // [23] (unused)
    void SetClientGuid(in Guid guid);                                                    // [24] (unused)
    void ClearClientData();                                                              // [25] (unused)
    void SetFilter(IntPtr pFilter);                                                      // [26] (unused)

    // --- IFileOpenDialog (inherits IFileDialog; adds slots [27]..[28]) -----------------
    void GetResults(out IShellItemArray ppenum);                                         // [27] multi-select results
    void GetSelectedItems(out IShellItemArray ppsai);                                    // [28] (unused)
}

/// <summary>
/// <c>IShellItem</c> — a single item returned by the dialog. We only call
/// <see cref="GetDisplayName"/> to read the full file-system path.
/// IID: 43826D1E-E718-42EE-BC55-A1E261C37BFE.
/// </summary>
[ComImport]
[Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItem
{
    void BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IntPtr ppv);          // [3] (unused)
    void GetParent(out IShellItem ppsi);                                                 // [4] (unused)
    void GetDisplayName(Win32.SIGDN sigdnName, [MarshalAs(UnmanagedType.LPWStr)] out string ppszName); // [5]
    void GetAttributes(uint sfgaoMask, out uint psfgaoAttribs);                          // [6] (unused)
    void Compare(IShellItem psi, uint hint, out int piOrder);                            // [7] (unused)
}

/// <summary>
/// <c>IShellItemArray</c> — the collection of items from a multi-select dialog. We call
/// <see cref="GetCount"/> and <see cref="GetItemAt"/> to enumerate the chosen files.
/// IID: B63EA76D-1F85-456F-A19C-48159EFA858B.
/// </summary>
[ComImport]
[Guid("B63EA76D-1F85-456F-A19C-48159EFA858B")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IShellItemArray
{
    void BindToHandler(IntPtr pbc, in Guid bhid, in Guid riid, out IntPtr ppvOut);       // [3] (unused)
    void GetPropertyStore(int flags, in Guid riid, out IntPtr ppv);                      // [4] (unused)
    void GetPropertyDescriptionList(IntPtr keyType, in Guid riid, out IntPtr ppv);       // [5] (unused)
    void GetAttributes(int attribFlags, uint sfgaoMask, out uint psfgaoAttribs);         // [6] (unused)
    void GetCount(out uint pdwNumItems);                                                 // [7]
    void GetItemAt(uint dwIndex, out IShellItem ppsi);                                   // [8]
    void EnumItems(out IntPtr ppenumShellItems);                                         // [9] (unused)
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

/// <summary>
/// Activation-factory interop for <c>Windows.Graphics.Capture.GraphicsCaptureItem</c>.
/// Lets us create a capture item for a raw HMONITOR / HWND without a UI picker.
/// IID: 3628E81B-3CAC-4C60-B7F4-23CE0E0C3356.
/// </summary>
[ComImport]
[Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IGraphicsCaptureItemInterop
{
    void CreateForWindow(IntPtr window, in Guid riid, out IntPtr result);

    void CreateForMonitor(IntPtr monitor, in Guid riid, out IntPtr result);
}

/// <summary>
/// Interop that unwraps a WinRT <c>IDirect3DSurface</c> back to a native DXGI/D3D11
/// interface (here: <c>ID3D11Texture2D</c>).
/// IID: A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1.
/// </summary>
[ComImport]
[Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IDirect3DDxgiInterfaceAccess
{
    void GetInterface(in Guid iid, out IntPtr ptr);
}
