using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Spotlight.App.Abstractions;

namespace Spotlight.App.Services;

/// <summary>
/// Registers a single global hotkey via Win32 <c>RegisterHotKey</c> and receives
/// <c>WM_HOTKEY</c> by subclassing the target window's WndProc. Raising
/// <see cref="HotkeyPressed"/> happens on the UI thread (WndProc runs there).
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class HotkeyService : IHotkeyService
{
    // Win32 modifier flags for RegisterHotKey.
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int WM_HOTKEY = 0x0312;
    private const int GWLP_WNDPROC = -4;

    /// <summary>Stable, app-unique hotkey id passed to RegisterHotKey.</summary>
    private const int HotkeyId = 0xB001;

    public event EventHandler? HotkeyPressed;

    private IntPtr _hwnd = IntPtr.Zero;
    private IntPtr _originalWndProc = IntPtr.Zero;
    private bool _registered;

    // Keep the delegate alive for the lifetime of the subclass so the GC does
    // not collect it while Win32 still holds a function pointer to it.
    private WndProcDelegate? _wndProcDelegate;

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    public bool Register(IntPtr windowHandle, string hotkeyGesture)
    {
        if (windowHandle == IntPtr.Zero)
            return false;

        if (!TryParseGesture(hotkeyGesture, out uint modifiers, out uint vk))
            return false;

        // Tear down any prior registration before installing the new one.
        Unregister();

        _hwnd = windowHandle;

        // Subclass the window so WM_HOTKEY is delivered to our proc first.
        _wndProcDelegate = HookProc;
        IntPtr newProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);
        _originalWndProc = SetWindowLongPtr(_hwnd, GWLP_WNDPROC, newProc);
        if (_originalWndProc == IntPtr.Zero)
        {
            // Subclass failed; abandon.
            _wndProcDelegate = null;
            _hwnd = IntPtr.Zero;
            return false;
        }

        if (!RegisterHotKey(_hwnd, HotkeyId, modifiers | MOD_NOREPEAT, vk))
        {
            // Restore the original proc on failure.
            SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _originalWndProc);
            _originalWndProc = IntPtr.Zero;
            _wndProcDelegate = null;
            _hwnd = IntPtr.Zero;
            return false;
        }

        _registered = true;
        return true;
    }

    public void Unregister()
    {
        if (_hwnd == IntPtr.Zero)
            return;

        if (_registered)
        {
            UnregisterHotKey(_hwnd, HotkeyId);
            _registered = false;
        }

        // Restore the original WndProc to undo the subclass.
        if (_originalWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_hwnd, GWLP_WNDPROC, _originalWndProc);
            _originalWndProc = IntPtr.Zero;
        }

        _wndProcDelegate = null;
        _hwnd = IntPtr.Zero;
    }

    public void Dispose() => Unregister();

    private IntPtr HookProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_HOTKEY && wParam.ToInt32() == HotkeyId)
        {
            // WndProc runs on the UI thread; raise directly.
            HotkeyPressed?.Invoke(this, EventArgs.Empty);
        }

        // Chain to the original proc for all messages (including WM_HOTKEY).
        return CallWindowProc(_originalWndProc, hWnd, msg, wParam, lParam);
    }

    /// <summary>
    /// Parse a gesture like "Alt+Space", "Ctrl+Alt+K" into Win32 modifier flags
    /// and a virtual-key code. Returns false on any unrecognized token.
    /// </summary>
    private static bool TryParseGesture(string gesture, out uint modifiers, out uint vk)
    {
        modifiers = 0;
        vk = 0;

        if (string.IsNullOrWhiteSpace(gesture))
            return false;

        string[] parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
            return false;

        bool keySet = false;
        foreach (string raw in parts)
        {
            string token = raw.ToUpperInvariant();
            switch (token)
            {
                case "ALT":
                case "MENU":
                    modifiers |= MOD_ALT;
                    break;
                case "CTRL":
                case "CONTROL":
                    modifiers |= MOD_CONTROL;
                    break;
                case "SHIFT":
                    modifiers |= MOD_SHIFT;
                    break;
                case "WIN":
                case "WINDOWS":
                case "META":
                case "CMD":
                    modifiers |= MOD_WIN;
                    break;
                default:
                    // Only one non-modifier key is allowed.
                    if (keySet || !TryMapKey(token, out vk))
                        return false;
                    keySet = true;
                    break;
            }
        }

        return keySet && vk != 0;
    }

    /// <summary>Map a key name to its Win32 virtual-key code.</summary>
    private static bool TryMapKey(string key, out uint vk)
    {
        // Single letter A-Z: VK equals the ASCII uppercase code.
        if (key.Length == 1)
        {
            char c = key[0];
            if (c is >= 'A' and <= 'Z')
            {
                vk = c;
                return true;
            }
            // Single digit 0-9: VK equals the ASCII code.
            if (c is >= '0' and <= '9')
            {
                vk = c;
                return true;
            }
        }

        // Function keys F1-F12 => VK_F1 (0x70) .. VK_F12 (0x7B).
        if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key.AsSpan(1), out int fn) && fn is >= 1 and <= 12)
        {
            vk = (uint)(0x70 + (fn - 1));
            return true;
        }

        if (NamedKeys.TryGetValue(key, out uint named))
        {
            vk = named;
            return true;
        }

        vk = 0;
        return false;
    }

    /// <summary>Common named virtual keys (uppercase lookup).</summary>
    private static readonly Dictionary<string, uint> NamedKeys = new(StringComparer.Ordinal)
    {
        ["SPACE"] = 0x20,
        ["ENTER"] = 0x0D,
        ["RETURN"] = 0x0D,
        ["TAB"] = 0x09,
        ["ESC"] = 0x1B,
        ["ESCAPE"] = 0x1B,
        ["BACKSPACE"] = 0x08,
        ["BACK"] = 0x08,
        ["DELETE"] = 0x2E,
        ["DEL"] = 0x2E,
        ["INSERT"] = 0x2D,
        ["INS"] = 0x2D,
        ["HOME"] = 0x24,
        ["END"] = 0x23,
        ["PAGEUP"] = 0x21,
        ["PGUP"] = 0x21,
        ["PAGEDOWN"] = 0x22,
        ["PGDN"] = 0x22,
        ["LEFT"] = 0x25,
        ["UP"] = 0x26,
        ["RIGHT"] = 0x27,
        ["DOWN"] = 0x28,
        ["PRINTSCREEN"] = 0x2C,
        ["PRTSC"] = 0x2C,
        ["PAUSE"] = 0x13,
        ["CAPSLOCK"] = 0x14,
        ["NUMLOCK"] = 0x90,
        ["SCROLLLOCK"] = 0x91,
        // OEM punctuation keys (US layout).
        ["PLUS"] = 0xBB,    // VK_OEM_PLUS
        ["MINUS"] = 0xBD,   // VK_OEM_MINUS
        ["COMMA"] = 0xBC,   // VK_OEM_COMMA
        ["PERIOD"] = 0xBE,  // VK_OEM_PERIOD
        ["SEMICOLON"] = 0xBA,
        ["TILDE"] = 0xC0,
        ["GRAVE"] = 0xC0,
        ["SLASH"] = 0xBF,
        ["BACKSLASH"] = 0xDC,
    };

    // ----- P/Invoke (user32.dll) -----

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CallWindowProc(IntPtr lpPrevWndFunc, IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    // SetWindowLongPtrW is the 64-bit-safe entry point; on x64 SetWindowLong
    // is unavailable, so we always target the Ptr variant.
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);
}
