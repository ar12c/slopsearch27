using System.IO;
using Spotlight.Core.Ai;

namespace Spotlight.Shell.App;

/// <summary>
/// Loads a file from disk into an <see cref="AiAttachment"/> (image bytes or decoded text),
/// classifying it by extension and enforcing a per-file size cap. Pure + stateless, so it is
/// safe to call from any thread; in this app it runs on the file-picker's background continuation
/// (it does disk I/O) and the resulting attachment is then marshaled to the message thread.
///
/// <para>NEVER throws: any I/O / access failure (or an unsupported / oversize file) is logged and
/// surfaces as <c>null</c>, which the caller skips.</para>
/// </summary>
internal static class AttachmentLoader
{
    /// <summary>Largest file accepted (bytes). Anything bigger is skipped (returns null) so a huge
    /// drop never bloats the request or stalls the encode. 20 MiB is generous for images/text.</summary>
    private const long MaxFileBytes = 20 * 1024 * 1024;

    /// <summary>
    /// Loads <paramref name="path"/> into an <see cref="AiAttachment"/>, or returns null when the
    /// extension is unsupported, the file is larger than <see cref="MaxFileBytes"/>, or any I/O
    /// error occurs. Never throws. The file name carried into the attachment is
    /// <see cref="Path.GetFileName(string)"/> of the path.
    /// </summary>
    public static AiAttachment? Load(string path)
    {
        try
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            string fileName = Path.GetFileName(path);

            // Enforce the size cap before reading the payload so an oversize file is never loaded.
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                Log($"file not found: {path}");
                return null;
            }
            if (info.Length > MaxFileBytes)
            {
                Log($"skipping oversize file ({info.Length} bytes > {MaxFileBytes}): {fileName}");
                return null;
            }

            string? imageMime = ext switch
            {
                ".png"  => "image/png",
                ".jpg"  => "image/jpeg",
                ".jpeg" => "image/jpeg",
                ".gif"  => "image/gif",
                ".webp" => "image/webp",
                ".bmp"  => "image/bmp",
                _ => null,
            };
            if (imageMime is not null)
            {
                byte[] bytes = File.ReadAllBytes(path);
                return AiAttachment.FromImage(fileName, imageMime, bytes);
            }

            bool isText = ext switch
            {
                ".txt" or ".md" or ".markdown" or ".csv" or ".json"
                    or ".log" or ".xml" or ".yaml" or ".yml" => true,
                _ => false,
            };
            if (isText)
            {
                // Decodes as UTF-8 (the .NET default for File.ReadAllText, with BOM detection); any
                // I/O failure is caught below and the file is dropped (null) as unsupported.
                string text = File.ReadAllText(path);
                return AiAttachment.FromTextFile(fileName, "text/plain", text);
            }

            Log($"unsupported extension '{ext}': {fileName}");
            return null;
        }
        catch (IOException ex)
        {
            Log($"IO error reading '{path}': {ex.Message}");
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log($"access denied reading '{path}': {ex.Message}");
            return null;
        }
    }

    private static void Log(string m) => Console.WriteLine($"[AttachmentLoader] {m}");
}
