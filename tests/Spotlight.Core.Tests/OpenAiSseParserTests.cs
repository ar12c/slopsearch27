using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Spotlight.Core.Ai;
using Xunit;

namespace Spotlight.Core.Tests;

public sealed class OpenAiSseParserTests
{
    private static IEnumerable<string> ReadFixtureLines(string name)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name);
        // Split on any line ending; drop the trailing empty entry from a final newline.
        return File.ReadAllLines(path);
    }

    private static async IAsyncEnumerable<string> ToAsync(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            await Task.Yield();
            yield return line;
        }
    }

    private static async Task<List<AiStreamEvent>> CollectAsync(string fixture)
    {
        var events = new List<AiStreamEvent>();
        var lines = ToAsync(ReadFixtureLines(fixture));
        await foreach (var ev in OpenAiSseParser.ParseAsync(lines, CancellationToken.None))
        {
            events.Add(ev);
        }
        return events;
    }

    private static string ConcatText(IEnumerable<AiStreamEvent> events)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var ev in events)
        {
            if (ev is AiStreamEvent.TokenDelta td)
                sb.Append(td.Text);
        }
        return sb.ToString();
    }

    [Fact]
    public async Task Basic_Deltas_Concatenate_AndCitationsDedupedBeforeDone()
    {
        var events = await CollectAsync("stream_basic.txt");

        Assert.Equal("The capital of France is Paris.", ConcatText(events));

        // Last event is always Done.
        Assert.IsType<AiStreamEvent.Done>(events[^1]);

        // Exactly one Citations event, positioned immediately before Done.
        var citationEvents = events.OfType<AiStreamEvent.Citations>().ToList();
        var single = Assert.Single(citationEvents);
        Assert.IsType<AiStreamEvent.Citations>(events[^2]);

        // Two annotations share a URL -> deduped to a single citation.
        var citation = Assert.Single(single.Sources);
        Assert.Equal("Paris", citation.Title);
        Assert.Equal("https://example.com/paris", citation.Url);
        Assert.Equal(0, citation.StartIndex);
        Assert.Equal(5, citation.EndIndex);
    }

    [Fact]
    public async Task InlinedCitation_FieldsOnAnnotationObject_AreParsed()
    {
        var events = await CollectAsync("stream_inlined_citation.txt");

        Assert.IsType<AiStreamEvent.Done>(events[^1]);

        var citations = Assert.Single(events.OfType<AiStreamEvent.Citations>().ToList());
        var citation = Assert.Single(citations.Sources);
        Assert.Equal("Inlined Source", citation.Title);
        Assert.Equal("https://example.com/inline", citation.Url);
        Assert.Equal(0, citation.StartIndex);
        Assert.Equal(4, citation.EndIndex);
    }

    [Fact]
    public async Task MalformedJsonLine_IsSkipped_StreamCompletes()
    {
        var events = await CollectAsync("stream_malformed_then_done.txt");

        // The malformed middle line is skipped; both valid deltas survive.
        Assert.Equal("Hello world", ConcatText(events));
        Assert.IsType<AiStreamEvent.Done>(events[^1]);
    }

    [Fact]
    public async Task NoDoneSentinel_StillYieldsCitationsThenDone()
    {
        var events = await CollectAsync("stream_no_done.txt");

        Assert.Equal("Streaming without done", ConcatText(events));

        // Even without [DONE], citations are flushed, then a synthetic Done ends it.
        Assert.IsType<AiStreamEvent.Done>(events[^1]);
        Assert.IsType<AiStreamEvent.Citations>(events[^2]);

        var citations = events.OfType<AiStreamEvent.Citations>().Single();
        var citation = Assert.Single(citations.Sources);
        Assert.Equal("https://example.com/nodone", citation.Url);
    }

    [Fact]
    public async Task EveryStream_EndsWithExactlyOneDone()
    {
        foreach (var fixture in new[]
        {
            "stream_basic.txt",
            "stream_inlined_citation.txt",
            "stream_malformed_then_done.txt",
            "stream_no_done.txt",
        })
        {
            var events = await CollectAsync(fixture);
            Assert.IsType<AiStreamEvent.Done>(events[^1]);
            Assert.Single(events.OfType<AiStreamEvent.Done>().ToList());
        }
    }
}
