namespace Spotlight.Core.Models;

/// <summary>The kind of event emitted while streaming an AI answer.</summary>
public enum AiStreamEventKind
{
    /// <summary>An incremental chunk of answer text.</summary>
    Token,

    /// <summary>A web-search citation discovered in the response.</summary>
    Citation,

    /// <summary>The stream completed successfully.</summary>
    Done,

    /// <summary>The stream ended with an error (see <see cref="AiStreamEvent.Error"/>).</summary>
    Error,
}

/// <summary>
/// A single event in an Ask-AI stream. Exactly one of <see cref="TextDelta"/>,
/// <see cref="Citation"/>, or <see cref="Error"/> is populated, per <see cref="Kind"/>.
/// </summary>
public sealed record AiStreamEvent(
    AiStreamEventKind Kind,
    string? TextDelta = null,
    Citation? Citation = null,
    string? Error = null)
{
    public static AiStreamEvent Token(string delta) => new(AiStreamEventKind.Token, TextDelta: delta);
    public static AiStreamEvent ForCitation(Citation citation) => new(AiStreamEventKind.Citation, Citation: citation);
    public static AiStreamEvent Done() => new(AiStreamEventKind.Done);
    public static AiStreamEvent ForError(string message) => new(AiStreamEventKind.Error, Error: message);
}
