namespace Spotlight.Core.Settings;

/// <summary>
/// Validates a <see cref="SettingsModel"/>, accumulating a human-readable error
/// for each invalid field. Pure and network-free.
/// </summary>
public static class SettingsValidator
{
    /// <summary>
    /// Returns one error string per invalid field, or an empty list when the
    /// settings are valid. <see cref="SettingsModel.BaseUrl"/> must be an absolute
    /// http/https URL; Model, ApiKey, and Hotkey must be non-empty/non-whitespace.
    /// </summary>
    public static IReadOnlyList<string> Validate(SettingsModel s)
    {
        ArgumentNullException.ThrowIfNull(s);

        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(s.BaseUrl)
            || !Uri.TryCreate(s.BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add("BaseUrl must be an absolute http or https URL.");
        }

        if (string.IsNullOrWhiteSpace(s.Model))
            errors.Add("Model must not be empty.");

        if (string.IsNullOrWhiteSpace(s.ApiKey))
            errors.Add("ApiKey must not be empty.");

        if (string.IsNullOrWhiteSpace(s.Hotkey))
            errors.Add("Hotkey must not be empty.");

        return errors;
    }

    /// <summary>True when <see cref="Validate"/> reports no errors.</summary>
    public static bool IsValid(SettingsModel s) => Validate(s).Count == 0;
}
