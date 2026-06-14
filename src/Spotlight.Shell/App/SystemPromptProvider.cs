using Spotlight.Core.Ai;

namespace Spotlight.Shell.App;

/// <summary>
/// Loads the bundled <c>system_prompt.json</c> from the app base directory and resolves a
/// named variant via <see cref="SystemPromptCatalog"/>. Missing file or key returns
/// <see langword="null"/> (no crash) and logs a warning — the AI endpoint then runs with no
/// system message, which is acceptable.
/// </summary>
internal static class SystemPromptProvider
{
    private const string FileName = "system_prompt.json";

    /// <summary>The variant the compact display panel uses (direct, concise prose).</summary>
    public const string DisplayDirectKey = "text_display_direct";

    /// <summary>
    /// Reads the bundled prompt file and returns the value for <paramref name="variantKey"/>,
    /// or <see langword="null"/> if the file is missing/unreadable or the key is absent.
    /// </summary>
    public static string? Resolve(string variantKey = DisplayDirectKey)
    {
        string path = System.IO.Path.Combine(AppContext.BaseDirectory, FileName);
        string json;
        try
        {
            json = System.IO.File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            Log($"could not read {FileName} at '{path}' ({ex.GetType().Name}: {ex.Message}); no system prompt.");
            return null;
        }

        string? resolved = SystemPromptCatalog.Resolve(json, variantKey);
        if (string.IsNullOrEmpty(resolved))
            Log($"variant '{variantKey}' missing or empty in {FileName}; no system prompt.");
        return resolved;
    }

    private static void Log(string m) => Console.WriteLine($"[SystemPromptProvider] {m}");
}
