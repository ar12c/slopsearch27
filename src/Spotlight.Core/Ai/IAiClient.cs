using Spotlight.Core.Models;

namespace Spotlight.Core.Ai;

/// <summary>
/// Streams an Ask-AI answer from an OpenAI-compatible Chat Completions endpoint.
/// </summary>
public interface IAiClient
{
    /// <summary>
    /// Streams an answer for <paramref name="query"/>. Yields zero or more
    /// <see cref="AiStreamEventKind.Token"/> and <see cref="AiStreamEventKind.Citation"/>
    /// events, terminated by exactly one <see cref="AiStreamEventKind.Done"/> on success
    /// or one <see cref="AiStreamEventKind.Error"/> on failure. Must not throw for
    /// network/HTTP/parse failures — surface them as an Error event instead.
    /// </summary>
    /// <param name="query">The user's text query.</param>
    /// <param name="endpoint">Connection details and optional system prompt.</param>
    /// <param name="attachments">
    /// Optional file attachments. When non-empty the user message <c>content</c> field
    /// becomes a multimodal parts array (OpenAI vision shape). When <see langword="null"/>
    /// or empty the body is byte-identical to a text-only request.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    IAsyncEnumerable<AiStreamEvent> StreamAsync(
        string query,
        AiEndpoint endpoint,
        IReadOnlyList<AiAttachment>? attachments = null,
        CancellationToken ct = default);

    /// <summary>
    /// Fetches the list of available model ids from <c>GET {endpoint.BaseUrl}/models</c>.
    /// Consistent with the no-throw contract: returns an <b>empty list</b> on any failure
    /// (non-success HTTP, network exception, or malformed/missing JSON). Never throws.
    /// </summary>
    Task<IReadOnlyList<string>> ListModelsAsync(AiEndpoint endpoint, CancellationToken ct = default);
}
