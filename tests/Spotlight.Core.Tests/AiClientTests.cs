using System.Net;
using System.Text;
using Spotlight.Core.Ai;
using Spotlight.Core.Models;

namespace Spotlight.Core.Tests;

public class AiClientTests
{
    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public HttpRequestMessage? Request { get; private set; }
        public string? RequestBody { get; private set; }

        public RecordingHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            if (request.Content is not null)
                RequestBody = await request.Content.ReadAsStringAsync(cancellationToken);

            return new HttpResponseMessage(_status)
            {
                Content = new StringContent(_body, Encoding.UTF8, "text/event-stream"),
            };
        }
    }

    private static readonly AiEndpoint Endpoint =
        new("https://api.example.com/v1/", "test-model", "KEY");

    private static string FixtureText(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static async Task<List<AiStreamEvent>> CollectAsync(
        IAsyncEnumerable<AiStreamEvent> stream)
    {
        var list = new List<AiStreamEvent>();
        await foreach (var ev in stream)
            list.Add(ev);
        return list;
    }

    [Fact]
    public async Task HappyPath_TokensThenDone_SetsAuthAndUriAndBody()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, FixtureText("stream_basic.txt"));
        var client = new AiClient(new HttpClient(handler));

        var events = await CollectAsync(client.StreamAsync("hello there", Endpoint));

        var text = string.Concat(events
            .Where(e => e.Kind == AiStreamEventKind.Token)
            .Select(e => e.TextDelta));
        Assert.Equal("Hello, world!", text);
        Assert.Equal(AiStreamEventKind.Done, events[^1].Kind);
        Assert.Single(events, e => e.Kind == AiStreamEventKind.Done);

        Assert.NotNull(handler.Request);
        // Trailing slash on BaseUrl trimmed before appending.
        Assert.Equal("https://api.example.com/v1/chat/completions",
            handler.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal("KEY", handler.Request.Headers.Authorization.Parameter);

        Assert.NotNull(handler.RequestBody);
        Assert.Contains("test-model", handler.RequestBody!);
        Assert.Contains("hello there", handler.RequestBody);
        Assert.Contains("\"stream\":true", handler.RequestBody.Replace(" ", ""));
    }

    [Fact]
    public async Task Request_IncludesUserAgentHeader()
    {
        // Cloudflare-fronted endpoints (e.g. voidai) reject requests with no
        // User-Agent. .NET's HttpClient sends none by default, so AiClient must
        // set one explicitly or every call 403s.
        var handler = new RecordingHandler(HttpStatusCode.OK, FixtureText("stream_basic.txt"));
        var client = new AiClient(new HttpClient(handler));

        await CollectAsync(client.StreamAsync("hi", Endpoint));

        Assert.NotNull(handler.Request);
        Assert.NotEmpty(handler.Request!.Headers.UserAgent);
    }

    [Fact]
    public async Task Http401_YieldsSingleError_NoDone()
    {
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized, "");
        var client = new AiClient(new HttpClient(handler));

        var events = await CollectAsync(client.StreamAsync("q", Endpoint));

        Assert.Single(events);
        Assert.Equal(AiStreamEventKind.Error, events[0].Kind);
        Assert.Contains("401", events[0].Error);
        Assert.DoesNotContain(events, e => e.Kind == AiStreamEventKind.Done);
    }

    [Fact]
    public async Task BodyWithoutDone_SynthesizesTerminalDone()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, FixtureText("stream_no_done.txt"));
        var client = new AiClient(new HttpClient(handler));

        var events = await CollectAsync(client.StreamAsync("q", Endpoint));

        var text = string.Concat(events
            .Where(e => e.Kind == AiStreamEventKind.Token)
            .Select(e => e.TextDelta));
        Assert.Equal("No end", text);
        Assert.Equal(AiStreamEventKind.Done, events[^1].Kind);
        Assert.Single(events, e => e.Kind == AiStreamEventKind.Done);
    }
}
