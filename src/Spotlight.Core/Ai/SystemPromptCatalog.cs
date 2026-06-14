using System.Text.Json;

namespace Spotlight.Core.Ai;

/// <summary>
/// Resolves a named system-prompt variant from the bundled <c>system_prompt.json</c>
/// document. Pure and dependency-free so it is unit-testable without the Shell or any
/// filesystem access — the Shell reads the file and hands the raw JSON text here.
/// </summary>
public static class SystemPromptCatalog
{
    /// <summary>
    /// Parses <paramref name="json"/> as a flat JSON object of <c>"key": "string"</c>
    /// entries and returns the value for <paramref name="variantKey"/>, or
    /// <see langword="null"/> when the JSON is invalid, not an object, the key is absent,
    /// or its value is not a JSON string.
    /// </summary>
    public static string? Resolve(string json, string variantKey)
    {
        if (string.IsNullOrWhiteSpace(json) || string.IsNullOrEmpty(variantKey))
            return null;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return null;
            if (!doc.RootElement.TryGetProperty(variantKey, out var value))
                return null;
            return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
