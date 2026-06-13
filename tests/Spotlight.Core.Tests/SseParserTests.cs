using Spotlight.Core.Ai;
using Spotlight.Core.Models;

namespace Spotlight.Core.Tests;

public class SseParserTests
{
    private static string FixturePath(string name) =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", name);

    private static List<AiStreamEvent> ParseFixture(string name) =>
        SseParser.ParseLines(File.ReadLines(FixturePath(name))).ToList();

    [Fact]
    public void Basic_ConcatenatesTokens_AndEndsWithDone()
    {
        var events = ParseFixture("stream_basic.txt");

        var text = string.Concat(events
            .Where(e => e.Kind == AiStreamEventKind.Token)
            .Select(e => e.TextDelta));

        Assert.Equal("Hello, world!", text);
        Assert.Equal(AiStreamEventKind.Done, events[^1].Kind);
        Assert.Single(events, e => e.Kind == AiStreamEventKind.Done);
    }

    [Fact]
    public void Citations_ExtractedInOrder_OneBased_DuplicateUrlNotReEmitted()
    {
        var events = ParseFixture("stream_with_citations.txt");

        var citations = events
            .Where(e => e.Kind == AiStreamEventKind.Citation)
            .Select(e => e.Citation!)
            .ToList();

        Assert.Equal(2, citations.Count);

        Assert.Equal(1, citations[0].Index);
        Assert.Equal("https://example.com", citations[0].Url);
        Assert.Equal("Example", citations[0].Title);

        Assert.Equal(2, citations[1].Index);
        Assert.Equal("https://second.org", citations[1].Url);
        Assert.Equal("Second", citations[1].Title);

        // The duplicate https://example.com must not produce a third citation.
        Assert.DoesNotContain(citations, c => c.Index == 3);
    }

    [Fact]
    public void MalformedLine_SkippedGracefully_GoodTokensPresent_DoneEmitted()
    {
        var events = ParseFixture("stream_malformed_then_done.txt");

        var tokens = events
            .Where(e => e.Kind == AiStreamEventKind.Token)
            .Select(e => e.TextDelta)
            .ToList();

        Assert.Equal(new[] { "Good", "Bye" }, tokens);
        Assert.DoesNotContain(events, e => e.Kind == AiStreamEventKind.Error);
        Assert.Contains(events, e => e.Kind == AiStreamEventKind.Done);
    }

    [Fact]
    public void NoDone_TokensPresent_ButNoDoneEvent()
    {
        var events = ParseFixture("stream_no_done.txt");

        var text = string.Concat(events
            .Where(e => e.Kind == AiStreamEventKind.Token)
            .Select(e => e.TextDelta));

        Assert.Equal("No end", text);
        Assert.DoesNotContain(events, e => e.Kind == AiStreamEventKind.Done);
    }
}
