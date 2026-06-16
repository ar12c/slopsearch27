using Spotlight.Shell.Interop;

namespace Spotlight.Shell.Input;

/// <summary>
/// Owns the editable text buffer for the search/ask field.
///
/// The buffer logic is pure — no Win32 calls. Clipboard access is isolated in
/// <see cref="Win32Clipboard"/> so this class stays testable without a window.
///
/// Design seam for Task 8: a future <c>bool Masked</c> property on the overlay (not here)
/// can render dots instead of the real text; this class always stores/returns the real text.
/// </summary>
internal sealed class TextInputField
{
    // The text is stored as a List<char> for O(1) indexed access + cheap splice.
    private readonly List<char> _buf = new();

    // Caret is an insertion-point index: 0 = before first char, Length = after last char.
    // Selection: anchor is fixed end, caret moves; when anchor != caret a selection exists.
    // Invariant: 0 <= _anchor <= _buf.Count, 0 <= _caretIndex <= _buf.Count.
    private int _caretIndex;
    private int _anchor;   // equals _caretIndex when there is no selection

    // Cached string built lazily from _buf; nulled on every _buf mutation.
    private string? _cachedText;

    // ---- Public read surface -----------------------------------------------

    /// <summary>Current text as a string (O(n) first access per edit, O(1) thereafter).</summary>
    public string Text => _cachedText ??= new string(_buf.ToArray());

    /// <summary>Caret insertion-point index (0 … Text.Length inclusive).</summary>
    public int CaretIndex => _caretIndex;

    /// <summary>True when there is a non-empty selection (anchor ≠ caret).</summary>
    public bool HasSelection => _anchor != _caretIndex;

    /// <summary>Start of the selection (inclusive), always ≤ SelectionEnd.</summary>
    public int SelectionStart => Math.Min(_anchor, _caretIndex);

    /// <summary>End of the selection (exclusive), always ≥ SelectionStart.</summary>
    public int SelectionEnd => Math.Max(_anchor, _caretIndex);

    // ---- Editing operations ------------------------------------------------

    /// <summary>
    /// Insert <paramref name="text"/> at the caret (replacing any selection first).
    /// Caller is responsible for filtering control characters before calling this.
    /// </summary>
    public void InsertText(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        DeleteSelection();
        _buf.InsertRange(_caretIndex, text);
        _caretIndex += text.Length;
        _anchor = _caretIndex;
        _cachedText = null;
    }

    /// <summary>Delete selection, or the character to the left of the caret (Backspace).
    /// NOTE: operates on UTF-16 code units; may split a surrogate pair (e.g. an emoji) —
    /// documented v1 limitation, consistent with the no-IME scope.</summary>
    public void Backspace()
    {
        if (HasSelection) { DeleteSelection(); return; }
        if (_caretIndex > 0)
        {
            _buf.RemoveAt(_caretIndex - 1);
            _caretIndex--;
            _anchor = _caretIndex;
            _cachedText = null;
        }
    }

    /// <summary>Delete selection, or the character to the right of the caret (Delete key).
    /// NOTE: operates on UTF-16 code units; may split a surrogate pair (e.g. an emoji) —
    /// documented v1 limitation, consistent with the no-IME scope.</summary>
    public void Delete()
    {
        if (HasSelection) { DeleteSelection(); return; }
        if (_caretIndex < _buf.Count)
        {
            _buf.RemoveAt(_caretIndex);
            // caret stays at same position; anchor follows
            _anchor = _caretIndex;
            _cachedText = null;
        }
    }

    /// <summary>Move caret one character left. With <paramref name="extend"/> the anchor is kept
    /// (Shift+Left grows the selection); without it, an existing selection collapses to its start.</summary>
    public void MoveLeft(bool extend = false)
    {
        if (extend)
        {
            if (_caretIndex > 0) _caretIndex--;
            return; // anchor unchanged → selection extends
        }
        if (HasSelection)
        {
            _caretIndex = SelectionStart;
        }
        else if (_caretIndex > 0)
        {
            _caretIndex--;
        }
        _anchor = _caretIndex;
    }

    /// <summary>Move caret one character right. With <paramref name="extend"/> the anchor is kept
    /// (Shift+Right grows the selection); without it, an existing selection collapses to its end.</summary>
    public void MoveRight(bool extend = false)
    {
        if (extend)
        {
            if (_caretIndex < _buf.Count) _caretIndex++;
            return; // anchor unchanged → selection extends
        }
        if (HasSelection)
        {
            _caretIndex = SelectionEnd;
        }
        else if (_caretIndex < _buf.Count)
        {
            _caretIndex++;
        }
        _anchor = _caretIndex;
    }

    /// <summary>Move caret to the start of the buffer (Home). With <paramref name="extend"/> the
    /// anchor is kept so Shift+Home selects from the caret back to the start.</summary>
    public void MoveHome(bool extend = false)
    {
        _caretIndex = 0;
        if (!extend) _anchor = _caretIndex;
    }

    /// <summary>Move caret to the end of the buffer (End). With <paramref name="extend"/> the
    /// anchor is kept so Shift+End selects from the caret to the end.</summary>
    public void MoveEnd(bool extend = false)
    {
        _caretIndex = _buf.Count;
        if (!extend) _anchor = _caretIndex;
    }

    /// <summary>
    /// Places the caret at <paramref name="index"/> (clamped). With <paramref name="extend"/> the
    /// anchor is kept (mouse drag / Shift+click extends the selection); without it the selection
    /// collapses to the caret (mouse press starts a fresh, empty selection). This is the seam the
    /// host's mouse handlers drive.
    /// </summary>
    public void SetCaret(int index, bool extend = false)
    {
        _caretIndex = Math.Clamp(index, 0, _buf.Count);
        if (!extend) _anchor = _caretIndex;
    }

    /// <summary>
    /// Selects the whitespace-delimited "word" containing <paramref name="index"/> (double-click).
    /// A run of non-whitespace characters is a word; if the index sits on whitespace, the run of
    /// whitespace is selected instead. The caret lands at the end of the selected run.
    /// </summary>
    public void SelectWordAt(int index)
    {
        int n = _buf.Count;
        if (n == 0) { _anchor = _caretIndex = 0; return; }

        int i = Math.Clamp(index, 0, n - 1);
        // If the click was at the very end (index == n), bias to the last character.
        bool whitespaceRun = char.IsWhiteSpace(_buf[i]);
        int start = i;
        while (start > 0 && char.IsWhiteSpace(_buf[start - 1]) == whitespaceRun) start--;
        int end = i;
        while (end < n && char.IsWhiteSpace(_buf[end]) == whitespaceRun) end++;

        _anchor = start;
        _caretIndex = end;
    }

    /// <summary>Select all text (Ctrl+A). Anchor at 0, caret at end.</summary>
    public void SelectAll()
    {
        _anchor = 0;
        _caretIndex = _buf.Count;
    }

    /// <summary>Copy the current selection to the Win32 clipboard (Ctrl+C). No-op if empty.</summary>
    public void CopySelection()
    {
        if (!HasSelection) return;
        string selected = new string(_buf.ToArray(), SelectionStart, SelectionEnd - SelectionStart);
        Win32Clipboard.SetText(selected);
    }

    /// <summary>Paste text from the Win32 clipboard at the caret (Ctrl+V).</summary>
    public void Paste()
    {
        string? text = Win32Clipboard.GetText();
        if (text is not null)
            InsertText(text);
    }

    /// <summary>Clear the entire buffer and reset caret/selection.</summary>
    public void Clear()
    {
        _buf.Clear();
        _caretIndex = 0;
        _anchor = 0;
        _cachedText = null;
    }

    // ---- Internal helpers --------------------------------------------------

    private void DeleteSelection()
    {
        if (!HasSelection) return;
        int start = SelectionStart;
        int count = SelectionEnd - start;
        _buf.RemoveRange(start, count);
        _caretIndex = start;
        _anchor = start;
        _cachedText = null;
    }
}

/// <summary>
/// Thin Win32 clipboard wrapper (Unicode text only).
/// Isolated here so <see cref="TextInputField"/> stays free of P/Invoke.
/// </summary>
internal static class Win32Clipboard
{
    /// <summary>
    /// Write <paramref name="text"/> to the clipboard as CF_UNICODETEXT.
    /// Silently swallows failures (clipboard locked by another app, etc.).
    /// </summary>
    public static void SetText(string text)
    {
        if (!Win32.OpenClipboard(IntPtr.Zero)) return;

        // Hoisted so the catch block can free hMem if an exception fires before the OS
        // takes ownership via SetClipboardData.
        IntPtr hMem = IntPtr.Zero;
        bool transferred = false;

        try
        {
            Win32.EmptyClipboard();

            // Allocate moveable global memory: (length+1) * 2 bytes (UTF-16 + NUL terminator).
            int bytes = (text.Length + 1) * 2;
            hMem = Win32.GlobalAlloc(Win32.GMEM_MOVEABLE, (UIntPtr)bytes);
            if (hMem == IntPtr.Zero) return;

            IntPtr ptr = Win32.GlobalLock(hMem);
            if (ptr == IntPtr.Zero)
            {
                // Lock failed before any transfer; free the block and bail.
                Win32.GlobalFree(hMem);
                hMem = IntPtr.Zero;   // mark freed so the catch does not double-free
                return;
            }
            try
            {
                // Marshal UTF-16 string (includes NUL terminator via UnicodeToBSTR approach).
                unsafe
                {
                    fixed (char* src = text)
                    {
                        System.Buffer.MemoryCopy(src, (void*)ptr, bytes, text.Length * 2);
                        // Write NUL terminator at the end.
                        ((char*)ptr)[text.Length] = '\0';
                    }
                }
            }
            finally
            {
                Win32.GlobalUnlock(hMem);
            }

            Win32.SetClipboardData(Win32.CF_UNICODETEXT, hMem);
            // After SetClipboardData succeeds the OS owns hMem — do NOT GlobalFree.
            transferred = true;
        }
        catch
        {
            // Best-effort; clipboard errors must never crash the overlay.
            // Leak guard: free hMem if an exception fired after GlobalAlloc but before
            // SetClipboardData transferred ownership to the OS.
            if (!transferred && hMem != IntPtr.Zero)
                Win32.GlobalFree(hMem);
        }
        finally
        {
            Win32.CloseClipboard();
        }
    }

    /// <summary>
    /// Read CF_UNICODETEXT from the clipboard. Returns <c>null</c> if unavailable or empty.
    /// </summary>
    public static string? GetText()
    {
        if (!Win32.IsClipboardFormatAvailable(Win32.CF_UNICODETEXT)) return null;
        if (!Win32.OpenClipboard(IntPtr.Zero)) return null;
        try
        {
            IntPtr hMem = Win32.GetClipboardData(Win32.CF_UNICODETEXT);
            if (hMem == IntPtr.Zero) return null;

            IntPtr ptr = Win32.GlobalLock(hMem);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                // GlobalSize gives us the block size; marshal as a null-terminated Unicode string.
                return System.Runtime.InteropServices.Marshal.PtrToStringUni(ptr);
            }
            finally
            {
                Win32.GlobalUnlock(hMem);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            Win32.CloseClipboard();
        }
    }
}
