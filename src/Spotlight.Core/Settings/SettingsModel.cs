namespace Spotlight.Core.Settings;

/// <summary>
/// User-configurable settings. <see cref="ApiKey"/> is held in plaintext in memory only;
/// the Shell encrypts it at rest via Windows DPAPI and never logs it.
/// </summary>
public sealed class SettingsModel
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string Model { get; set; } = "gpt-4o-mini-search-preview";
    public string? ApiKey { get; set; }
    public string Hotkey { get; set; } = "Alt+Space";
    /// <summary>Cached list of model ids fetched from the endpoint. Shell populates this via ListModelsAsync.</summary>
    public string[] Models { get; set; } = Array.Empty<string>();
}
