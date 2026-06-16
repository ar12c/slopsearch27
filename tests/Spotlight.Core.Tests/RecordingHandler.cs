using System.Net;
using System.Text;

namespace Spotlight.Core.Tests;

/// <summary>
/// Test double that captures the outgoing <see cref="HttpRequestMessage"/> and
/// its serialised body, then returns a canned response.
/// </summary>
internal sealed class RecordingHandler : HttpMessageHandler
{
    private readonly HttpStatusCode _status;
    private readonly string _body;

    /// <summary>The last request sent through this handler.</summary>
    public HttpRequestMessage? Request { get; private set; }

    /// <summary>The serialised body of the last request, or <see langword="null"/> if there was none.</summary>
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
