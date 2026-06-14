using System.Net;
using System.Text;
using System.Text.Json;
using Spotlight.Core.Ai;

namespace Spotlight.Core.Tests;

/// <summary>
/// Tests for AiEndpoint.SystemPrompt (messages ordering) and AiClient.ListModelsAsync.
/// Uses the same RecordingHandler/RoutingHandler pattern as AiClientTests.
/// </summary>
public class AiClientExtensionsTests
{
    // -----------------------------------------------------------------------
    // Shared infra
    // -----------------------------------------------------------------------

    /// <summary>Captures the outgoing request and returns a fixed response.</summary>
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
                Content = new StringContent(_body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private static readonly AiEndpoint BaseEndpoint =
        new("https://api.example.com/v1/", "test-model", "KEY");

    // -----------------------------------------------------------------------
    // SystemPrompt: system message included in order when set
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StreamAsync_WithSystemPrompt_IncludesSystemMessageBeforeUser()
    {
        // The body must contain: messages=[{role:"system",...},{role:"user",...}]
        // with system FIRST (lower index in the JSON array).
        var handler = new RecordingHandler(HttpStatusCode.OK,
            "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        var endpoint = BaseEndpoint with { SystemPrompt = "You are a helpful assistant." };

        await foreach (var _ in client.StreamAsync("hello", endpoint)) { }

        Assert.NotNull(handler.RequestBody);
        var body = handler.RequestBody!;

        // Both roles must be present.
        Assert.Contains("\"system\"", body);
        Assert.Contains("\"user\"", body);

        // System must appear before user in the serialized JSON.
        var systemIdx = body.IndexOf("\"system\"", StringComparison.Ordinal);
        var userIdx   = body.IndexOf("\"user\"",   StringComparison.Ordinal);
        Assert.True(systemIdx < userIdx,
            $"Expected system message before user in body, but got system at {systemIdx} and user at {userIdx}.\nBody: {body}");

        // System content must be the SystemPrompt value.
        Assert.Contains("You are a helpful assistant.", body);
        // User content must be the query.
        Assert.Contains("hello", body);
    }

    // -----------------------------------------------------------------------
    // SystemPrompt: no system message when null (existing behavior preserved)
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StreamAsync_WithoutSystemPrompt_OmitsSystemMessage()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK,
            "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        // BaseEndpoint has SystemPrompt = null (default).

        await foreach (var _ in client.StreamAsync("hello", BaseEndpoint)) { }

        Assert.NotNull(handler.RequestBody);
        var body = handler.RequestBody!;

        Assert.DoesNotContain("\"system\"", body);
        Assert.Contains("\"user\"", body);
    }

    // -----------------------------------------------------------------------
    // ListModelsAsync: parses /models JSON into id list
    // -----------------------------------------------------------------------

    [Fact]
    public async Task ListModelsAsync_ValidResponse_ReturnsIds()
    {
        const string modelsJson = """
            {
              "object": "list",
              "data": [
                { "id": "gpt-4o",      "object": "model" },
                { "id": "gpt-4o-mini", "object": "model" },
                { "id": "gpt-3.5-turbo", "object": "model" }
              ]
            }
            """;

        var handler = new RecordingHandler(HttpStatusCode.OK, modelsJson);
        var client  = new AiClient(new HttpClient(handler));

        var ids = await client.ListModelsAsync(BaseEndpoint, CancellationToken.None);

        Assert.Equal(3, ids.Count);
        Assert.Contains("gpt-4o",        ids);
        Assert.Contains("gpt-4o-mini",   ids);
        Assert.Contains("gpt-3.5-turbo", ids);

        // Verify the request hit the right URL (trailing slash trimmed).
        Assert.NotNull(handler.Request);
        Assert.Equal("https://api.example.com/v1/models",
            handler.Request!.RequestUri!.ToString());
        Assert.Equal("Bearer", handler.Request.Headers.Authorization!.Scheme);
        Assert.Equal("KEY",    handler.Request.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task ListModelsAsync_HttpError_ReturnsEmptyList()
    {
        var handler = new RecordingHandler(HttpStatusCode.InternalServerError, "error");
        var client  = new AiClient(new HttpClient(handler));

        var ids = await client.ListModelsAsync(BaseEndpoint, CancellationToken.None);

        Assert.Empty(ids);
    }

    [Fact]
    public async Task ListModelsAsync_Http401_ReturnsEmptyList()
    {
        var handler = new RecordingHandler(HttpStatusCode.Unauthorized, "");
        var client  = new AiClient(new HttpClient(handler));

        var ids = await client.ListModelsAsync(BaseEndpoint, CancellationToken.None);

        Assert.Empty(ids);
    }

    [Fact]
    public async Task ListModelsAsync_MalformedJson_ReturnsEmptyList()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "{ not valid json {{");
        var client  = new AiClient(new HttpClient(handler));

        var ids = await client.ListModelsAsync(BaseEndpoint, CancellationToken.None);

        Assert.Empty(ids);
    }

    [Fact]
    public async Task ListModelsAsync_CancelledToken_Throws()
    {
        // Handler that observes cancellation to ensure the token is actually honoured.
        var handler = new ThrowingHandler();
        var client  = new AiClient(new HttpClient(handler));

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // pre-cancelled

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => client.ListModelsAsync(BaseEndpoint, cts.Token));
    }
}

// ---------------------------------------------------------------------------
// Handler that throws OperationCanceledException when the token is cancelled.
// ---------------------------------------------------------------------------
file sealed class ThrowingHandler : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json"),
        });
    }
}
