using Spotlight.Core.Markdown;

namespace Spotlight.Core.Tests;

public class MarkdownParserTests
{
    // ---- helpers -----------------------------------------------------------

    /// <summary>
    /// Asserts that the spans tile [0, display.Length) contiguously: in order, no gaps, no overlaps,
    /// and that the concatenation of covered substrings equals the display string.
    /// </summary>
    private static void AssertTiles(string source)
    {
        var display = MarkdownParser.StripInline(source);
        var spans = MarkdownParser.ParseInline(source);

        int cursor = 0;
        foreach (var s in spans)
        {
            Assert.Equal(cursor, s.Start);          // no gaps, in order
            Assert.True(s.Length >= 0);
            cursor += s.Length;
        }
        Assert.Equal(display.Length, cursor);       // sum of lengths == display length

        // Reconstruct display from covered substrings.
        var sb = new System.Text.StringBuilder();
        foreach (var s in spans)
            sb.Append(display.Substring(s.Start, s.Length));
        Assert.Equal(display, sb.ToString());
    }

    private static ClassifiedLine Classify(string line, bool insideFence = false)
    {
        bool f = insideFence;
        return MarkdownParser.ClassifyLine(line, ref f);
    }

    // ---- ParseInline: basic styles ----------------------------------------

    [Fact]
    public void Inline_PlainText_SingleNoneSpan()
    {
        var spans = MarkdownParser.ParseInline("hello world");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.None, spans[0].Style);
        Assert.Equal("hello world", MarkdownParser.StripInline("hello world"));
        AssertTiles("hello world");
    }

    [Fact]
    public void Inline_Empty_ReturnsEmpty()
    {
        Assert.Empty(MarkdownParser.ParseInline(""));
        Assert.Empty(MarkdownParser.ParseInline(null!));
        Assert.Equal("", MarkdownParser.StripInline(""));
        Assert.Equal("", MarkdownParser.StripInline(null!));
    }

    [Fact]
    public void Inline_Bold_Asterisks()
    {
        Assert.Equal("bold", MarkdownParser.StripInline("**bold**"));
        var spans = MarkdownParser.ParseInline("**bold**");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Bold, spans[0].Style);
        Assert.Equal(0, spans[0].Start);
        Assert.Equal(4, spans[0].Length);
        AssertTiles("**bold**");
    }

    [Fact]
    public void Inline_Bold_Underscores()
    {
        Assert.Equal("bold", MarkdownParser.StripInline("__bold__"));
        var spans = MarkdownParser.ParseInline("__bold__");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Bold, spans[0].Style);
        AssertTiles("__bold__");
    }

    [Fact]
    public void Inline_Italic_Asterisk()
    {
        Assert.Equal("it", MarkdownParser.StripInline("*it*"));
        var spans = MarkdownParser.ParseInline("*it*");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Italic, spans[0].Style);
        AssertTiles("*it*");
    }

    [Fact]
    public void Inline_Italic_Underscore()
    {
        var spans = MarkdownParser.ParseInline("_it_");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Italic, spans[0].Style);
        Assert.Equal("it", MarkdownParser.StripInline("_it_"));
        AssertTiles("_it_");
    }

    [Fact]
    public void Inline_BoldItalic_TripleAsterisk()
    {
        Assert.Equal("wow", MarkdownParser.StripInline("***wow***"));
        var spans = MarkdownParser.ParseInline("***wow***");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Bold | InlineStyle.Italic, spans[0].Style);
        AssertTiles("***wow***");
    }

    [Fact]
    public void Inline_Code_Backticks()
    {
        Assert.Equal("x = 1", MarkdownParser.StripInline("`x = 1`"));
        var spans = MarkdownParser.ParseInline("`x = 1`");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Code, spans[0].Style);
        AssertTiles("`x = 1`");
    }

    [Fact]
    public void Inline_Link_TextAndUrl()
    {
        Assert.Equal("Anthropic", MarkdownParser.StripInline("[Anthropic](https://anthropic.com)"));
        var spans = MarkdownParser.ParseInline("[Anthropic](https://anthropic.com)");
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Link, spans[0].Style);
        Assert.Equal("https://anthropic.com", spans[0].Url);
        Assert.Equal("Anthropic", MarkdownParser.StripInline("[Anthropic](https://anthropic.com)")
            .Substring(spans[0].Start, spans[0].Length));
        AssertTiles("[Anthropic](https://anthropic.com)");
    }

    // ---- ParseInline: mixed / positional ----------------------------------

    [Fact]
    public void Inline_Mixed_TilesContiguously()
    {
        const string src = "a **b** c *d* e `f` g";
        AssertTiles(src);
        Assert.Equal("a b c d e f g", MarkdownParser.StripInline(src));
        var spans = MarkdownParser.ParseInline(src);
        Assert.Contains(spans, s => s.Style == InlineStyle.Bold);
        Assert.Contains(spans, s => s.Style == InlineStyle.Italic);
        Assert.Contains(spans, s => s.Style == InlineStyle.Code);
        Assert.Contains(spans, s => s.Style == InlineStyle.None);
    }

    [Fact]
    public void Inline_LeadingAndTrailingNone_Present()
    {
        var spans = MarkdownParser.ParseInline("pre **mid** post");
        Assert.Equal(InlineStyle.None, spans[0].Style);
        Assert.Equal(InlineStyle.Bold, spans[1].Style);
        Assert.Equal(InlineStyle.None, spans[2].Style);
        Assert.Equal("pre mid post", MarkdownParser.StripInline("pre **mid** post"));
        AssertTiles("pre **mid** post");
    }

    [Fact]
    public void Inline_BoldStartAtPosition()
    {
        // "pre " is 4 chars, so bold "mid" starts at index 4.
        var spans = MarkdownParser.ParseInline("pre **mid** post");
        var bold = spans.First(s => s.Style == InlineStyle.Bold);
        Assert.Equal(4, bold.Start);
        Assert.Equal(3, bold.Length);
    }

    [Fact]
    public void Inline_LinkInsideText()
    {
        const string src = "see [docs](http://d) now";
        AssertTiles(src);
        Assert.Equal("see docs now", MarkdownParser.StripInline(src));
        var link = MarkdownParser.ParseInline(src).First(s => s.Style == InlineStyle.Link);
        Assert.Equal("http://d", link.Url);
    }

    // ---- ParseInline: code suppresses inner markdown ----------------------

    [Fact]
    public void Inline_Code_SuppressesInnerMarkdown()
    {
        const string src = "`**not bold**`";
        Assert.Equal("**not bold**", MarkdownParser.StripInline(src));
        var spans = MarkdownParser.ParseInline(src);
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Code, spans[0].Style);
        AssertTiles(src);
    }

    [Fact]
    public void Inline_Code_SuppressesLink()
    {
        const string src = "`[a](b)`";
        Assert.Equal("[a](b)", MarkdownParser.StripInline(src));
        var spans = MarkdownParser.ParseInline(src);
        Assert.Single(spans);
        Assert.Equal(InlineStyle.Code, spans[0].Style);
    }

    // ---- ParseInline: unclosed / literal ----------------------------------

    [Fact]
    public void Inline_UnclosedBold_Literal()
    {
        const string src = "**oops";
        Assert.Equal("**oops", MarkdownParser.StripInline(src));
        var spans = MarkdownParser.ParseInline(src);
        Assert.All(spans, s => Assert.Equal(InlineStyle.None, s.Style));
        AssertTiles(src);
    }

    [Fact]
    public void Inline_UnclosedItalic_Literal()
    {
        const string src = "a *b";
        Assert.Equal("a *b", MarkdownParser.StripInline(src));
        Assert.All(MarkdownParser.ParseInline(src), s => Assert.Equal(InlineStyle.None, s.Style));
        AssertTiles(src);
    }

    [Fact]
    public void Inline_UnclosedCode_Literal()
    {
        const string src = "a `b c";
        Assert.Equal("a `b c", MarkdownParser.StripInline(src));
        Assert.All(MarkdownParser.ParseInline(src), s => Assert.Equal(InlineStyle.None, s.Style));
        AssertTiles(src);
    }

    [Fact]
    public void Inline_UnclosedLink_NoParen_Literal()
    {
        const string src = "[text](no-close";
        Assert.Equal("[text](no-close", MarkdownParser.StripInline(src));
        Assert.All(MarkdownParser.ParseInline(src), s => Assert.Equal(InlineStyle.None, s.Style));
        AssertTiles(src);
    }

    [Fact]
    public void Inline_BracketWithoutParen_Literal()
    {
        const string src = "[just brackets]";
        Assert.Equal("[just brackets]", MarkdownParser.StripInline(src));
        Assert.All(MarkdownParser.ParseInline(src), s => Assert.Equal(InlineStyle.None, s.Style));
        AssertTiles(src);
    }

    [Fact]
    public void Inline_EmptyEmphasis_Literal()
    {
        // "**" with nothing between has no valid inner content -> literal.
        const string src = "****";
        Assert.Equal("****", MarkdownParser.StripInline(src));
        AssertTiles(src);
    }

    // ---- ClassifyLine: headings -------------------------------------------

    [Fact]
    public void Classify_Heading1()
    {
        var c = Classify("# Title");
        Assert.Equal(MarkdownBlock.Heading1, c.Block);
        Assert.Equal("Title", c.Display);
        Assert.False(c.IsFenceDelimiter);
    }

    [Fact]
    public void Classify_Heading2()
    {
        var c = Classify("## Sub");
        Assert.Equal(MarkdownBlock.Heading2, c.Block);
        Assert.Equal("Sub", c.Display);
    }

    [Fact]
    public void Classify_Heading3()
    {
        var c = Classify("### Deep");
        Assert.Equal(MarkdownBlock.Heading3, c.Block);
        Assert.Equal("Deep", c.Display);
    }

    [Fact]
    public void Classify_HeadingDeeperThan3_IsHeading3()
    {
        var c = Classify("##### Very deep");
        Assert.Equal(MarkdownBlock.Heading3, c.Block);
        Assert.Equal("Very deep", c.Display);
    }

    [Fact]
    public void Classify_HashWithoutSpace_IsParagraph()
    {
        var c = Classify("#NoSpace");
        Assert.Equal(MarkdownBlock.Paragraph, c.Block);
        Assert.Equal("#NoSpace", c.Display);
    }

    // ---- ClassifyLine: bullets / ordered / quote --------------------------

    [Theory]
    [InlineData("- item", "item")]
    [InlineData("* item", "item")]
    [InlineData("+ item", "item")]
    public void Classify_Bullets(string raw, string display)
    {
        var c = Classify(raw);
        Assert.Equal(MarkdownBlock.Bullet, c.Block);
        Assert.Equal(display, c.Display);
    }

    [Fact]
    public void Classify_Ordered_ParsesNumber()
    {
        var c = Classify("3. third");
        Assert.Equal(MarkdownBlock.Ordered, c.Block);
        Assert.Equal(3, c.OrderedNumber);
        Assert.Equal("third", c.Display);
    }

    [Fact]
    public void Classify_Ordered_MultiDigit()
    {
        var c = Classify("42. answer");
        Assert.Equal(MarkdownBlock.Ordered, c.Block);
        Assert.Equal(42, c.OrderedNumber);
        Assert.Equal("answer", c.Display);
    }

    [Fact]
    public void Classify_OrderedWithoutSpace_IsParagraph()
    {
        var c = Classify("1.no space");
        Assert.Equal(MarkdownBlock.Paragraph, c.Block);
    }

    [Fact]
    public void Classify_Quote()
    {
        var c = Classify("> quoted");
        Assert.Equal(MarkdownBlock.Quote, c.Block);
        Assert.Equal("quoted", c.Display);
    }

    [Fact]
    public void Classify_Paragraph_Default()
    {
        var c = Classify("just text");
        Assert.Equal(MarkdownBlock.Paragraph, c.Block);
        Assert.Equal("just text", c.Display);
        Assert.Equal(0, c.OrderedNumber);
    }

    // ---- ClassifyLine: leading spaces -------------------------------------

    [Fact]
    public void Classify_LeadingSpaces_UpTo3_Recognised()
    {
        var c = Classify("   - spaced");
        Assert.Equal(MarkdownBlock.Bullet, c.Block);
        Assert.Equal("spaced", c.Display);
    }

    [Fact]
    public void Classify_LeadingSpaces_Heading()
    {
        var c = Classify("  ## indented heading");
        Assert.Equal(MarkdownBlock.Heading2, c.Block);
        Assert.Equal("indented heading", c.Display);
    }

    [Fact]
    public void Classify_FourLeadingSpaces_NotRecognised()
    {
        // Only up to 3 leading spaces are allowed; 4 falls through to paragraph.
        var c = Classify("    - too indented");
        Assert.Equal(MarkdownBlock.Paragraph, c.Block);
        Assert.Equal("    - too indented", c.Display);
    }

    // ---- ClassifyLine: null / empty ---------------------------------------

    [Fact]
    public void Classify_Null_IsParagraphEmpty()
    {
        var c = Classify(null!);
        Assert.Equal(MarkdownBlock.Paragraph, c.Block);
        Assert.Equal("", c.Display);
    }

    [Fact]
    public void Classify_Empty_IsParagraph()
    {
        var c = Classify("");
        Assert.Equal(MarkdownBlock.Paragraph, c.Block);
        Assert.Equal("", c.Display);
    }

    // ---- ClassifyLine: fenced code ----------------------------------------

    [Fact]
    public void Classify_Fence_Open_IsDelimiter_TogglesState()
    {
        bool fence = false;
        var c = MarkdownParser.ClassifyLine("```", ref fence);
        Assert.True(c.IsFenceDelimiter);
        Assert.Equal(MarkdownBlock.CodeBlock, c.Block);
        Assert.Equal("", c.Display);
        Assert.True(fence);
    }

    [Fact]
    public void Classify_Fence_WithLanguage_IsDelimiter()
    {
        bool fence = false;
        var c = MarkdownParser.ClassifyLine("```csharp", ref fence);
        Assert.True(c.IsFenceDelimiter);
        Assert.Equal("", c.Display);
        Assert.True(fence);
    }

    [Fact]
    public void Classify_Fence_OpenThenCloseToggles()
    {
        bool fence = false;
        MarkdownParser.ClassifyLine("```", ref fence);
        Assert.True(fence);
        var close = MarkdownParser.ClassifyLine("```", ref fence);
        Assert.True(close.IsFenceDelimiter);
        Assert.False(fence);
    }

    [Fact]
    public void Classify_InsideFence_LineIsVerbatimCode()
    {
        bool fence = true;
        var c = MarkdownParser.ClassifyLine("  # not a heading **not bold**", ref fence);
        Assert.Equal(MarkdownBlock.CodeBlock, c.Block);
        Assert.False(c.IsFenceDelimiter);
        Assert.Equal("  # not a heading **not bold**", c.Display); // verbatim, nothing stripped
        Assert.True(fence); // still inside
    }

    [Fact]
    public void Classify_FullFenceSequence_AcrossCalls()
    {
        bool fence = false;
        var open = MarkdownParser.ClassifyLine("```python", ref fence);
        var body = MarkdownParser.ClassifyLine("print('# hi')", ref fence);
        var close = MarkdownParser.ClassifyLine("```", ref fence);
        var after = MarkdownParser.ClassifyLine("# real heading", ref fence);

        Assert.True(open.IsFenceDelimiter);
        Assert.Equal(MarkdownBlock.CodeBlock, body.Block);
        Assert.Equal("print('# hi')", body.Display);
        Assert.False(body.IsFenceDelimiter);
        Assert.True(close.IsFenceDelimiter);
        Assert.Equal(MarkdownBlock.Heading1, after.Block);
        Assert.Equal("real heading", after.Display);
    }

    [Fact]
    public void Classify_IndentedFence_IsDelimiter()
    {
        bool fence = false;
        var c = MarkdownParser.ClassifyLine("  ```", ref fence);
        Assert.True(c.IsFenceDelimiter);
        Assert.True(fence);
    }
}
