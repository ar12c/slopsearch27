namespace Spotlight.Core.Ai;

/// <summary>
/// A single web-search source citation, parsed from a chat completion message's
/// <c>annotations</c> array (entries of type <c>url_citation</c>).
/// </summary>
/// <param name="Title">The page/source title, if provided.</param>
/// <param name="Url">The source URL.</param>
/// <param name="StartIndex">Start offset into the answer text the citation backs (or 0 if unknown).</param>
/// <param name="EndIndex">End offset into the answer text the citation backs (or 0 if unknown).</param>
public sealed record Citation(
    string Title,
    string Url,
    int StartIndex,
    int EndIndex);

/// <summary>
/// One event in the streamed answer produced by <c>AiService</c>. This is a
/// closed hierarchy — pattern-match on the concrete types.
/// </summary>
public abstract record AiStreamEvent
{
    private AiStreamEvent() { }

    /// <summary>An incremental chunk of answer text.</summary>
    public sealed record TokenDelta(string Text) : AiStreamEvent;

    /// <summary>The collected source citations, emitted once near the end of the stream.</summary>
    public sealed record Citations(IReadOnlyList<Citation> Sources) : AiStreamEvent;

    /// <summary>A terminal error (network/HTTP/parse). The stream ends after this.</summary>
    public sealed record Error(string Message) : AiStreamEvent;

    /// <summary>Terminal marker indicating the answer finished normally.</summary>
    public sealed record Done : AiStreamEvent;
}
