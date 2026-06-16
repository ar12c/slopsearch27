using System.Net;
using System.Text;
using System.Text.Json;
using Spotlight.Core.Ai;
using Spotlight.Core.Models;

namespace Spotlight.Core.Tests;

/// <summary>
/// Unit tests for <see cref="AiAttachment"/> content-part rendering and for the
/// multimodal path of <see cref="AiClient.StreamAsync"/>.
/// </summary>
public class AiAttachmentTests
{
    // -----------------------------------------------------------------------
    // AiAttachment.ToContentPart — image
    // -----------------------------------------------------------------------

    [Fact]
    public void ToContentPart_Image_HasImageUrlType()
    {
        var attachment = AiAttachment.FromImage("photo.png", "image/png", new byte[] { 1, 2, 3 });

        var part = attachment.ToContentPart();
        var json = JsonSerializer.Serialize(part);

        Assert.Contains("\"type\":\"image_url\"", json.Replace(" ", ""));
    }

    [Fact]
    public void ToContentPart_Image_UrlIsBase64DataUri()
    {
        byte[] bytes = { 0xDE, 0xAD, 0xBE, 0xEF };
        var attachment = AiAttachment.FromImage("img.jpg", "image/jpeg", bytes);

        var part = attachment.ToContentPart();

        // Serialize then round-trip through JsonDocument so Unicode escaping
        // (+ for '+', / for '/') does not trip the assertion.
        var json = JsonSerializer.Serialize(part);
        using var doc = JsonDocument.Parse(json);

        var url = doc.RootElement
            .GetProperty("image_url")
            .GetProperty("url")
            .GetString();

        var expectedBase64 = Convert.ToBase64String(bytes);
        Assert.Equal($"data:image/jpeg;base64,{expectedBase64}", url);
    }

    [Fact]
    public void ToContentPart_Image_MimeTypePropagatedIntoUrl()
    {
        var attachment = AiAttachment.FromImage("pic.webp", "image/webp", new byte[] { 9 });

        var part = attachment.ToContentPart();
        var json = JsonSerializer.Serialize(part);

        Assert.Contains("image/webp", json);
    }

    [Fact]
    public void ToContentPart_Image_ContainsImageUrlProperty()
    {
        var attachment = AiAttachment.FromImage("x.png", "image/png", new byte[] { 1 });

        var part = attachment.ToContentPart();
        var json = JsonSerializer.Serialize(part);

        Assert.Contains("image_url", json);
    }

    // -----------------------------------------------------------------------
    // AiAttachment.ToContentPart — text file
    // -----------------------------------------------------------------------

    [Fact]
    public void ToContentPart_TextFile_HasTextType()
    {
        var attachment = AiAttachment.FromTextFile("notes.txt", "text/plain", "hello world");

        var part = attachment.ToContentPart();
        var json = JsonSerializer.Serialize(part);

        Assert.Contains("\"type\":\"text\"", json.Replace(" ", ""));
    }

    [Fact]
    public void ToContentPart_TextFile_IncludesFileNameLabel()
    {
        var attachment = AiAttachment.FromTextFile("report.md", "text/markdown", "# Title");

        var part = attachment.ToContentPart();
        var json = JsonSerializer.Serialize(part);

        Assert.Contains("report.md", json);
    }

    [Fact]
    public void ToContentPart_TextFile_IncludesContent()
    {
        var attachment = AiAttachment.FromTextFile("data.csv", "text/csv", "a,b,c\n1,2,3");

        var part = attachment.ToContentPart();
        var json = JsonSerializer.Serialize(part);

        Assert.Contains("a,b,c", json);
        Assert.Contains("1,2,3", json);
    }

    [Fact]
    public void ToContentPart_TextFile_LabelPrecedesContent()
    {
        // The label "{FileName}:\n" must appear before the file contents so the
        // model can identify what it is reading.
        var attachment = AiAttachment.FromTextFile("file.txt", "text/plain", "CONTENT_SENTINEL");

        var part = attachment.ToContentPart();
        var json = JsonSerializer.Serialize(part);

        var labelIdx   = json.IndexOf("file.txt", StringComparison.Ordinal);
        var contentIdx = json.IndexOf("CONTENT_SENTINEL", StringComparison.Ordinal);
        Assert.True(labelIdx >= 0,   "Label not found in JSON");
        Assert.True(contentIdx >= 0, "Content not found in JSON");
        Assert.True(labelIdx < contentIdx,
            $"Expected label before content, got label at {labelIdx}, content at {contentIdx}");
    }

    // -----------------------------------------------------------------------
    // AiAttachment factory guard clauses
    // -----------------------------------------------------------------------

    [Fact]
    public void FromImage_NullBytes_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            AiAttachment.FromImage("f.png", "image/png", null!));
    }

    [Fact]
    public void FromTextFile_NullContent_Throws()
    {
        Assert.Throws<ArgumentNullException>(() =>
            AiAttachment.FromTextFile("f.txt", "text/plain", null!));
    }

    // -----------------------------------------------------------------------
    // Shared handler for the StreamAsync multimodal tests below
    // -----------------------------------------------------------------------

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly HttpStatusCode _status;
        private readonly string _body;
        public string? RequestBody { get; private set; }

        public RecordingHandler(HttpStatusCode status, string body)
        {
            _status = status;
            _body = body;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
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

    private static async Task DrainAsync(IAsyncEnumerable<AiStreamEvent> stream)
    {
        await foreach (var _ in stream) { }
    }

    // -----------------------------------------------------------------------
    // StreamAsync — no attachments: body must be byte-identical to text-only
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StreamAsync_NullAttachments_ContentIsPlainString()
    {
        // When attachments is null the user message content must be a JSON string,
        // not an array, so the body is byte-identical to the pre-multimodal path.
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));

        await DrainAsync(client.StreamAsync("myquery", Endpoint, attachments: null));

        Assert.NotNull(handler.RequestBody);
        var body = handler.RequestBody!.Replace(" ", "");

        // "content":"myquery" — content is a plain string value, not an array.
        Assert.Contains("\"content\":\"myquery\"", body);
    }

    [Fact]
    public async Task StreamAsync_EmptyAttachments_ContentIsPlainString()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));

        await DrainAsync(client.StreamAsync("myquery", Endpoint,
            attachments: Array.Empty<AiAttachment>()));

        Assert.NotNull(handler.RequestBody);
        var body = handler.RequestBody!.Replace(" ", "");
        Assert.Contains("\"content\":\"myquery\"", body);
    }

    // -----------------------------------------------------------------------
    // StreamAsync — with image attachment
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StreamAsync_WithImageAttachment_ContentIsArray()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        var attachments = new[]
        {
            AiAttachment.FromImage("screen.png", "image/png", new byte[] { 1, 2, 3 }),
        };

        await DrainAsync(client.StreamAsync("describe this", Endpoint, attachments));

        Assert.NotNull(handler.RequestBody);
        var body = handler.RequestBody!;

        // content must be a JSON array, not a plain string.
        Assert.DoesNotContain("\"content\":\"describe this\"", body.Replace(" ", ""));
        Assert.Contains("image_url", body);
    }

    [Fact]
    public async Task StreamAsync_WithImageAttachment_ContainsBase64DataUrl()
    {
        var bytes = new byte[] { 0xCA, 0xFE };
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        var attachments = new[]
        {
            AiAttachment.FromImage("img.png", "image/png", bytes),
        };

        await DrainAsync(client.StreamAsync("q", Endpoint, attachments));

        // Parse the body as JSON so that Unicode escaping (+ for +, /
        // for /) is resolved before comparing against the expected data URI.
        using var doc = JsonDocument.Parse(handler.RequestBody!);
        var userMsg = doc.RootElement
            .GetProperty("messages")
            .EnumerateArray()
            .First(m => m.GetProperty("role").GetString() == "user");

        var imageUrlPart = userMsg
            .GetProperty("content")
            .EnumerateArray()
            .First(p => p.GetProperty("type").GetString() == "image_url");

        var url = imageUrlPart.GetProperty("image_url").GetProperty("url").GetString();
        var expectedBase64 = Convert.ToBase64String(bytes);
        Assert.Equal($"data:image/png;base64,{expectedBase64}", url);
    }

    [Fact]
    public async Task StreamAsync_WithImageAttachment_QueryTextPartFirstThenImage()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        var attachments = new[]
        {
            AiAttachment.FromImage("img.png", "image/png", new byte[] { 7 }),
        };

        await DrainAsync(client.StreamAsync("user question", Endpoint, attachments));

        var body = handler.RequestBody!;

        // The text part containing the query must appear before the image_url part.
        var textIdx  = body.IndexOf("user question", StringComparison.Ordinal);
        var imageIdx = body.IndexOf("image_url",     StringComparison.Ordinal);
        Assert.True(textIdx >= 0,  "Query text not found in body");
        Assert.True(imageIdx >= 0, "image_url not found in body");
        Assert.True(textIdx < imageIdx,
            $"Expected query text before image_url, got text at {textIdx}, image at {imageIdx}");
    }

    // -----------------------------------------------------------------------
    // StreamAsync — with text-file attachment
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StreamAsync_WithTextFileAttachment_ContainsInlineText()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        var attachments = new[]
        {
            AiAttachment.FromTextFile("readme.txt", "text/plain", "INLINE_FILE_CONTENT"),
        };

        await DrainAsync(client.StreamAsync("summarise", Endpoint, attachments));

        Assert.Contains("INLINE_FILE_CONTENT", handler.RequestBody!);
    }

    [Fact]
    public async Task StreamAsync_WithTextFileAttachment_ContainsFileName()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        var attachments = new[]
        {
            AiAttachment.FromTextFile("spec.md", "text/markdown", "body text"),
        };

        await DrainAsync(client.StreamAsync("q", Endpoint, attachments));

        Assert.Contains("spec.md", handler.RequestBody!);
    }

    // -----------------------------------------------------------------------
    // StreamAsync — message ordering: system before user, query text before attachments
    // -----------------------------------------------------------------------

    [Fact]
    public async Task StreamAsync_WithSystemPromptAndAttachment_SystemBeforeUser()
    {
        var handler = new RecordingHandler(HttpStatusCode.OK, "data: [DONE]\n\n");
        var client = new AiClient(new HttpClient(handler));
        var endpoint = Endpoint with { SystemPrompt = "You are helpful." };
        var attachments = new[]
        {
            AiAttachment.FromImage("x.png", "image/png", new byte[] { 1 }),
        };

        await DrainAsync(client.StreamAsync("hi", endpoint, attachments));

        var body = handler.RequestBody!;

        var systemIdx = body.IndexOf("\"system\"", StringComparison.Ordinal);
        var userIdx   = body.IndexOf("\"user\"",   StringComparison.Ordinal);
        Assert.True(systemIdx >= 0, "system role not found");
        Assert.True(userIdx   >= 0, "user role not found");
        Assert.True(systemIdx < userIdx,
            $"Expected system before user, got system at {systemIdx}, user at {userIdx}");
    }
}
