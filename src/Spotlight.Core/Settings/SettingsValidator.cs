namespace Spotlight.Core.Settings;

/// <summary>
/// Pure validation for <see cref="SettingsModel"/>. Collects every failing rule
/// into one result; performs no I/O and never throws.
/// </summary>
public static class SettingsValidator
{
    /// <summary>Recognised hotkey modifier tokens (case-insensitive).</summary>
    private static readonly HashSet<string> Modifiers = new(StringComparer.OrdinalIgnoreCase)
    {
        "Alt", "Ctrl", "Control", "Shift", "Win",
    };

    /// <summary>
    /// Validate <paramref name="model"/>. Returns <see cref="SettingsValidationResult.Ok"/>
    /// when all rules pass, otherwise a failing result listing every problem.
    /// </summary>
    public static SettingsValidationResult Validate(SettingsModel model)
    {
        var errors = new List<string>();

        // BaseUrl: required and a valid absolute http/https URI.
        if (string.IsNullOrWhiteSpace(model.BaseUrl)
            || !Uri.TryCreate(model.BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add("Base URL must be a valid http(s) URL.");
        }

        // Model: required.
        if (string.IsNullOrWhiteSpace(model.Model))
        {
            errors.Add("Model is required.");
        }

        // Hotkey: required, and must include at least one modifier plus a final key.
        if (!IsValidHotkey(model.Hotkey))
        {
            errors.Add("Hotkey must include a modifier (e.g. Alt+Space).");
        }

        // ApiKey is intentionally NOT validated: the launcher can run without AI.

        return errors.Count == 0 ? SettingsValidationResult.Ok : SettingsValidationResult.Fail(errors);
    }

    /// <summary>
    /// Lenient, case-insensitive parse of a "[modifiers+]Key" gesture: split on
    /// '+', require at least one modifier token and a final non-modifier key token.
    /// </summary>
    private static bool IsValidHotkey(string? hotkey)
    {
        if (string.IsNullOrWhiteSpace(hotkey))
        {
            return false;
        }

        // Trim each token and drop empties (tolerates stray/leading/trailing '+').
        var tokens = hotkey
            .Split('+')
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .ToList();

        // Need at least one modifier and one trailing key.
        if (tokens.Count < 2)
        {
            return false;
        }

        var hasModifier = tokens.Any(Modifiers.Contains);

        // The final token must be the key itself, not a modifier.
        var lastIsKey = !Modifiers.Contains(tokens[^1]);

        return hasModifier && lastIsKey;
    }
}
