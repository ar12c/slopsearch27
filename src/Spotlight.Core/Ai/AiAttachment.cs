namespace Spotlight.Core.Ai;

/// <summary>
/// Discriminates the two supported attachment kinds that map to distinct
/// OpenAI multimodal content-part types.
/// </summary>
public enum AiAttachmentKind
{
    /// <summary>A raster or vector image rendered as a base-64 data URL.</summary>
    Image,

    /// <summary>A plain-text file inlined as a labelled text part.</summary>
    TextFile,
}

/// <summary>
/// A file attachment that can be sent alongside a chat query as an OpenAI
/// multimodal content part.  This is a pure data model — it holds no I/O
/// handles and performs no network or disk access.
/// </summary>
/// <remarks>
/// Use the factory methods <see cref="FromImage"/> and <see cref="FromTextFile"/>
/// to construct instances; they enforce that the correct payload field is
/// populated for the given <see cref="Kind"/>.
/// </remarks>
public sealed class AiAttachment
{
    /// <summary>Identifies whether this attachment is an image or a plain-text file.</summary>
    public AiAttachmentKind Kind { get; }

    /// <summary>
    /// The original file name (e.g. <c>screenshot.png</c>).  Included in the
    /// text-file part label so the model understands what the content represents.
    /// </summary>
    public string FileName { get; }

    /// <summary>
    /// MIME type used when encoding the content part
    /// (e.g. <c>image/png</c>, <c>text/plain</c>).
    /// </summary>
    public string MimeType { get; }

    /// <summary>
    /// Raw image bytes.  Non-null only when <see cref="Kind"/> is
    /// <see cref="AiAttachmentKind.Image"/>.
    /// </summary>
    public byte[]? ImageBytes { get; }

    /// <summary>
    /// Decoded text content.  Non-null only when <see cref="Kind"/> is
    /// <see cref="AiAttachmentKind.TextFile"/>.
    /// </summary>
    public string? TextContent { get; }

    // Lazy base-64 encoding of ImageBytes. ImageBytes is immutable so the encoding is a pure
    // function of a fixed input; cache it so repeated calls to ToContentPart() (e.g. on retries)
    // don't re-encode the same bytes.
    private string? _base64Cache;

    private AiAttachment(
        AiAttachmentKind kind,
        string fileName,
        string mimeType,
        byte[]? imageBytes,
        string? textContent)
    {
        Kind = kind;
        FileName = fileName;
        MimeType = mimeType;
        ImageBytes = imageBytes;
        TextContent = textContent;
    }

    // -----------------------------------------------------------------------
    // Factory methods
    // -----------------------------------------------------------------------

    /// <summary>
    /// Creates an <see cref="AiAttachmentKind.Image"/> attachment from raw bytes.
    /// </summary>
    /// <param name="fileName">Original file name, e.g. <c>photo.jpg</c>.</param>
    /// <param name="mimeType">MIME type, e.g. <c>image/jpeg</c>.</param>
    /// <param name="imageBytes">Raw binary content of the image.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="imageBytes"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="fileName"/> or <paramref name="mimeType"/> is null or empty.
    /// </exception>
    public static AiAttachment FromImage(string fileName, string mimeType, byte[] imageBytes)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentException.ThrowIfNullOrEmpty(mimeType);
        ArgumentNullException.ThrowIfNull(imageBytes);
        return new AiAttachment(AiAttachmentKind.Image, fileName, mimeType, imageBytes, null);
    }

    /// <summary>
    /// Creates an <see cref="AiAttachmentKind.TextFile"/> attachment from decoded text.
    /// </summary>
    /// <param name="fileName">Original file name, e.g. <c>notes.txt</c>.</param>
    /// <param name="mimeType">MIME type, e.g. <c>text/plain</c>.</param>
    /// <param name="textContent">Decoded text content of the file.</param>
    /// <exception cref="ArgumentNullException">
    /// Thrown when <paramref name="textContent"/> is null.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Thrown when <paramref name="fileName"/> or <paramref name="mimeType"/> is null or empty.
    /// </exception>
    public static AiAttachment FromTextFile(string fileName, string mimeType, string textContent)
    {
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        ArgumentException.ThrowIfNullOrEmpty(mimeType);
        ArgumentNullException.ThrowIfNull(textContent);
        return new AiAttachment(AiAttachmentKind.TextFile, fileName, mimeType, null, textContent);
    }

    // -----------------------------------------------------------------------
    // Content-part rendering
    // -----------------------------------------------------------------------

    /// <summary>
    /// Renders this attachment into the anonymous object that System.Text.Json
    /// should serialize as an OpenAI multimodal content part.
    /// </summary>
    /// <returns>
    /// <para>For <see cref="AiAttachmentKind.Image"/>:</para>
    /// <code>{ type = "image_url", image_url = { url = "data:{MimeType};base64,{bytes}" } }</code>
    /// <para>For <see cref="AiAttachmentKind.TextFile"/>:</para>
    /// <code>{ type = "text", text = "{FileName}:\n{TextContent}" }</code>
    /// </returns>
    /// <remarks>
    /// The return type is <see langword="object"/> so the result can be stored
    /// alongside text parts in a <c>List&lt;object&gt;</c> and serialized
    /// uniformly by <see cref="System.Text.Json.JsonSerializer"/>.
    /// </remarks>
    public object ToContentPart()
    {
        return Kind switch
        {
            AiAttachmentKind.Image => new
            {
                type = "image_url",
                image_url = new
                {
                    url = $"data:{MimeType};base64,{_base64Cache ??= Convert.ToBase64String(ImageBytes!)}",
                },
            },
            AiAttachmentKind.TextFile => new
            {
                type = "text",
                text = $"{FileName}:\n{TextContent}",
            },
            _ => throw new InvalidOperationException($"Unknown AiAttachmentKind: {Kind}"),
        };
    }
}
