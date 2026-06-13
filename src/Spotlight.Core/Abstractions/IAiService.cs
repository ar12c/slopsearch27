using Spotlight.Core.Ai;

namespace Spotlight.Core.Abstractions;

/// <summary>
/// Runtime configuration for <c>AiService</c>. The app layer adapts the persisted
/// <c>SettingsModel</c> (with the API key decrypted) onto this interface.
/// </summary>
public interface IAiConfig
{
    /// <summary>OpenAI-compatible base URL, e.g. <c>https://api.openai.com/v1</c> (no trailing slash required).</summary>
    string BaseUrl { get; }

    /// <summary>Chat completions model id.</summary>
    string Model { get; }

    /// <summary>Decrypted bearer key. Empty when not configured.</summary>
    string ApiKey { get; }
}

/// <summary>
/// OpenAI-compatible Chat Completions client that streams a web-search-grounded
/// answer.
/// </summary>
public interface IAiService
{
    /// <summary>
    /// Ask <paramref name="question"/> and stream the answer. Emits
    /// <see cref="AiStreamEvent.TokenDelta"/> as text arrives, a single
    /// <see cref="AiStreamEvent.Citations"/> for sources, then
    /// <see cref="AiStreamEvent.Done"/>. Surfaces failures as
    /// <see cref="AiStreamEvent.Error"/> rather than throwing. Honors
    /// cancellation (a new query cancels the in-flight call).
    /// </summary>
    IAsyncEnumerable<AiStreamEvent> AskAsync(string question, CancellationToken cancellationToken = default);
}
