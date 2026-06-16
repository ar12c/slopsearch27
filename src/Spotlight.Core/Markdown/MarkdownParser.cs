namespace Spotlight.Core.Markdown;

/// <summary>
/// Block-level kind of a single answer line (one visual paragraph/line of the streamed answer).
/// </summary>
public enum MarkdownBlock
{
    /// <summary>Ordinary paragraph text.</summary>
    Paragraph,
    /// <summary><c># </c> heading (largest).</summary>
    Heading1,
    /// <summary><c>## </c> heading.</summary>
    Heading2,
    /// <summary><c>### </c> (and deeper) heading (smallest).</summary>
    Heading3,
    /// <summary>Unordered list item (<c>- </c>, <c>* </c>, <c>+ </c>).</summary>
    Bullet,
    /// <summary>Ordered list item (<c>1. </c>).</summary>
    Ordered,
    /// <summary>A line inside a fenced <c>```</c> code block — rendered monospace, NO inline parsing.</summary>
    CodeBlock,
    /// <summary>Blockquote line (<c>&gt; </c>).</summary>
    Quote,
}

/// <summary>Inline character-run styles, combinable (e.g. bold+italic).</summary>
[System.Flags]
public enum InlineStyle
{
    None = 0,
    Bold = 1,
    Italic = 2,
    Code = 4,
    Link = 8,
}

/// <summary>
/// A styled run within a display string: the characters in <c>[Start, Start+Length)</c> carry
/// <see cref="Style"/>. The spans returned by <see cref="MarkdownParser.ParseInline"/> tile the
/// whole string contiguously (unstyled gaps are emitted as <see cref="InlineStyle.None"/> spans),
/// so a renderer can iterate them in order with no overlaps. For a <see cref="InlineStyle.Link"/>
/// run, <see cref="Url"/> is the link target.
/// </summary>
public readonly record struct InlineSpan(int Start, int Length, InlineStyle Style, string? Url);

/// <summary>
/// Result of classifying one raw answer line.
/// <list type="bullet">
///   <item><see cref="Block"/> — the line's block kind.</item>
///   <item><see cref="Display"/> — the text to render, with block markers (<c>## </c>, <c>- </c>,
///     <c>&gt; </c>, <c>1. </c>) stripped. For a fence delimiter this is empty.</item>
///   <item><see cref="OrderedNumber"/> — for <see cref="MarkdownBlock.Ordered"/>, the parsed list
///     number (e.g. 1); otherwise 0.</item>
///   <item><see cref="IsFenceDelimiter"/> — true when the raw line is a <c>```</c> fence marker
///     (open or close). Such lines should NOT be rendered; the caller drops them but still gets the
///     updated fence state via the <c>ref</c> parameter on <see cref="MarkdownParser.ClassifyLine"/>.</item>
/// </list>
/// </summary>
public readonly record struct ClassifiedLine(MarkdownBlock Block, string Display, int OrderedNumber, bool IsFenceDelimiter);

/// <summary>
/// A tiny, dependency-free Markdown reader for the streamed answer. Two pure entry points:
/// <see cref="ClassifyLine"/> (block kind of one line, with fenced-code state carried across lines)
/// and <see cref="ParseInline"/> (inline <c>**bold**</c> / <c>*italic*</c> / <c>`code`</c> /
/// <c>[text](url)</c> runs). Both are pure and allocation-light so they can run during streaming and
/// be unit-tested without any rendering. NOTE: the bodies here are placeholder stubs that return
/// "no formatting"; the real implementation + tests are filled in separately (see plan).
/// </summary>
public static class MarkdownParser
{
    /// <summary>
    /// Classifies one raw line. <paramref name="insideFence"/> carries the <c>```</c> state across
    /// lines (streaming): while inside a fence every line is <see cref="MarkdownBlock.CodeBlock"/>,
    /// and a fence delimiter line flips the state and is reported via
    /// <see cref="ClassifiedLine.IsFenceDelimiter"/>. Outside a fence, leading markers select the
    /// block kind and are stripped from <see cref="ClassifiedLine.Display"/>.
    /// </summary>
    public static ClassifiedLine ClassifyLine(string rawLine, ref bool insideFence)
    {
        rawLine ??= string.Empty;

        // A fence delimiter is a line whose trimmed text starts with ```. It toggles the fence
        // state and is reported as a delimiter regardless of whether we are opening or closing.
        if (rawLine.TrimStart().StartsWith("```", System.StringComparison.Ordinal))
        {
            insideFence = !insideFence;
            return new ClassifiedLine(MarkdownBlock.CodeBlock, string.Empty, 0, true);
        }

        // While inside a fence, every (non-delimiter) line is verbatim code.
        if (insideFence)
            return new ClassifiedLine(MarkdownBlock.CodeBlock, rawLine, 0, false);

        // Outside a fence: allow up to 3 leading spaces before the block marker.
        int indent = 0;
        while (indent < rawLine.Length && indent < 3 && rawLine[indent] == ' ')
            indent++;
        string body = rawLine[indent..];

        // Headings: count leading '#', require a trailing space after the run.
        if (body.Length > 0 && body[0] == '#')
        {
            int hashes = 0;
            while (hashes < body.Length && body[hashes] == '#')
                hashes++;
            if (hashes < body.Length && body[hashes] == ' ')
            {
                string display = body[(hashes + 1)..];
                MarkdownBlock heading = hashes switch
                {
                    1 => MarkdownBlock.Heading1,
                    2 => MarkdownBlock.Heading2,
                    _ => MarkdownBlock.Heading3,
                };
                return new ClassifiedLine(heading, display, 0, false);
            }
        }

        // Unordered bullets: "- ", "* ", "+ ".
        if (body.Length >= 2 && (body[0] == '-' || body[0] == '*' || body[0] == '+') && body[1] == ' ')
            return new ClassifiedLine(MarkdownBlock.Bullet, body[2..], 0, false);

        // Ordered list: "<digits>. ".
        if (body.Length > 0 && char.IsDigit(body[0]))
        {
            int d = 0;
            while (d < body.Length && char.IsDigit(body[d]))
                d++;
            if (d + 1 < body.Length && body[d] == '.' && body[d + 1] == ' '
                && int.TryParse(body[..d], out int number))
            {
                return new ClassifiedLine(MarkdownBlock.Ordered, body[(d + 2)..], number, false);
            }
        }

        // Blockquote: "> ".
        if (body.Length >= 2 && body[0] == '>' && body[1] == ' ')
            return new ClassifiedLine(MarkdownBlock.Quote, body[2..], 0, false);

        // Default: a plain paragraph rendered verbatim (markers, if any, were not recognised).
        return new ClassifiedLine(MarkdownBlock.Paragraph, rawLine, 0, false);
    }

    /// <summary>
    /// Parses inline Markdown in <paramref name="text"/> into contiguous spans covering
    /// <c>[0, text.Length)</c>. Streaming-safe: an unclosed delimiter is rendered literally (a
    /// <see cref="InlineStyle.None"/> span) until its closer arrives. Never returns overlapping spans.
    /// </summary>
    public static IReadOnlyList<InlineSpan> ParseInline(string text)
    {
        if (string.IsNullOrEmpty(text)) return System.Array.Empty<InlineSpan>();
        Scan(text, out _, out var spans);
        return spans;
    }

    /// <summary>
    /// Returns the DISPLAY form of <paramref name="text"/> with inline markers removed
    /// (<c>**</c>, <c>*</c>, <c>`</c>, and the <c>[text](url)</c> link syntax reduced to its text).
    /// Unclosed/unmatched delimiters are kept literally. The spans returned by
    /// <see cref="ParseInline"/> index into the string returned here.
    /// </summary>
    public static string StripInline(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        Scan(text, out string display, out _);
        return display;
    }

    /// <summary>
    /// Single-pass inline scanner shared by <see cref="ParseInline"/> and <see cref="StripInline"/>.
    /// Produces the display string (markers removed) and contiguous, gap-free spans indexing into it.
    /// </summary>
    private static void Scan(string text, out string display, out IReadOnlyList<InlineSpan> spans)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var result = new System.Collections.Generic.List<InlineSpan>();

        // Pending run of unstyled (None) display text, tracked by its start in the display string.
        int noneStart = 0;
        void FlushNone()
        {
            if (sb.Length > noneStart)
                result.Add(new InlineSpan(noneStart, sb.Length - noneStart, InlineStyle.None, null));
        }
        void AddStyled(string inner, InlineStyle style, string? url)
        {
            FlushNone();
            int start = sb.Length;
            sb.Append(inner);
            if (sb.Length > start)
                result.Add(new InlineSpan(start, sb.Length - start, style, url));
            else if (style == InlineStyle.Link)
                // A link with empty text still carries a (zero-length) span so the url is reachable.
                result.Add(new InlineSpan(start, 0, style, url));
            noneStart = sb.Length;
        }

        int i = 0;
        int n = text.Length;
        while (i < n)
        {
            char c = text[i];

            // Inline code: `...` — no markdown parsed inside; literal if unclosed.
            if (c == '`')
            {
                int close = text.IndexOf('`', i + 1);
                if (close > i)
                {
                    AddStyled(text.Substring(i + 1, close - i - 1), InlineStyle.Code, null);
                    i = close + 1;
                    continue;
                }
                sb.Append(c);
                i++;
                continue;
            }

            // Link: [text](url) — render only text. Literal if the shape is incomplete.
            if (c == '[')
            {
                int closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i && closeBracket + 1 < n && text[closeBracket + 1] == '(')
                {
                    int closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket)
                    {
                        string linkText = text.Substring(i + 1, closeBracket - i - 1);
                        string url = text.Substring(closeBracket + 2, closeParen - closeBracket - 2);
                        AddStyled(linkText, InlineStyle.Link, url);
                        i = closeParen + 1;
                        continue;
                    }
                }
                sb.Append(c);
                i++;
                continue;
            }

            // Emphasis: ***x*** / **x** / __x__ / *x* / _x_.
            if (c == '*' || c == '_')
            {
                // Determine the run length of identical delimiter chars (up to 3 meaningful).
                int run = 1;
                while (i + run < n && text[i + run] == c) run++;

                if (c == '*' && run >= 3 && TryEmphasis(text, i, "***", out int innerStart3, out int innerLen3, out int after3))
                {
                    AddStyled(text.Substring(innerStart3, innerLen3), InlineStyle.Bold | InlineStyle.Italic, null);
                    i = after3;
                    continue;
                }
                string two = new string(c, 2);
                if (run >= 2 && TryEmphasis(text, i, two, out int innerStart2, out int innerLen2, out int after2))
                {
                    AddStyled(text.Substring(innerStart2, innerLen2), InlineStyle.Bold, null);
                    i = after2;
                    continue;
                }
                string one = c.ToString();
                if (TryEmphasis(text, i, one, out int innerStart1, out int innerLen1, out int after1))
                {
                    AddStyled(text.Substring(innerStart1, innerLen1), InlineStyle.Italic, null);
                    i = after1;
                    continue;
                }

                // No valid closer — render the delimiter char literally and advance one.
                sb.Append(c);
                i++;
                continue;
            }

            // Ordinary character.
            sb.Append(c);
            i++;
        }

        FlushNone();
        display = sb.ToString();
        spans = result;
    }

    /// <summary>
    /// Attempts to match an emphasis run delimited by <paramref name="marker"/> starting at
    /// <paramref name="open"/>. On success reports the inner text range in the source and the index
    /// just past the closing marker. The inner text must be non-empty and must not begin/end with
    /// the marker char (so <c>***</c> is handled by the caller before <c>**</c>).
    /// </summary>
    private static bool TryEmphasis(string text, int open, string marker, out int innerStart, out int innerLen, out int afterClose)
    {
        innerStart = open + marker.Length;
        innerLen = 0;
        afterClose = open;
        int search = innerStart;
        while (true)
        {
            int close = text.IndexOf(marker, search, System.StringComparison.Ordinal);
            if (close < 0) return false;
            int len = close - innerStart;
            if (len <= 0)
            {
                // Empty content; not a valid emphasis run.
                return false;
            }
            innerLen = len;
            afterClose = close + marker.Length;
            return true;
        }
    }
}
