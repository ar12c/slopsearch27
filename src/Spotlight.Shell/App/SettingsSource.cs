using System.Text.Json;
using Spotlight.Core.Settings;

namespace Spotlight.Shell.App;

/// <summary>
/// Minimal, read-only configuration source for the Ask-AI engine. This is a SEAM:
/// Task 8 replaces it with the encrypted DPAPI-backed <c>SettingsService</c> (which also
/// owns the settings panel and live model list). For now it only READS config so the user
/// can test streaming immediately.
///
/// Resolution order:
///   1. <c>%AppData%\LiquidSpotlight\settings.json</c> — plain JSON mirroring
///      <see cref="SettingsModel"/> (BaseUrl, Model, ApiKey, Hotkey, Models). NO DPAPI yet.
///   2. <c>OPENAI_API_KEY</c> environment variable as the ApiKey fallback when the file is
///      absent or omits the key — lets the user run with just an env var set.
///   3. Built-in defaults (api.openai.com, gpt-4o-mini).
/// </summary>
internal static class SettingsSource
{
    private const string DefaultBaseUrl = "https://api.openai.com/v1";
    private const string DefaultModel = "gpt-4o-mini";

    /// <summary>
    /// Loads current settings. Never throws: a missing/malformed file falls back to defaults
    /// plus the OPENAI_API_KEY environment variable. ApiKey may still be null/empty (the
    /// ViewModel validates and prompts the user to add a key in that case).
    /// </summary>
    public static SettingsModel Load()
    {
        var model = new SettingsModel
        {
            BaseUrl = DefaultBaseUrl,
            Model = DefaultModel,
        };

        TryMergeFromFile(model);

        // Env-var fallback so a freshly cloned checkout can stream with only OPENAI_API_KEY set.
        if (string.IsNullOrWhiteSpace(model.ApiKey))
        {
            string? envKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
            if (!string.IsNullOrWhiteSpace(envKey))
            {
                model.ApiKey = envKey;
                Log("ApiKey sourced from OPENAI_API_KEY environment variable.");
            }
        }

        return model;
    }

    /// <summary>Full path to the plain-JSON settings file (may not exist).</summary>
    public static string SettingsFilePath =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LiquidSpotlight",
            "settings.json");

    private static void TryMergeFromFile(SettingsModel model)
    {
        string path = SettingsFilePath;
        if (!System.IO.File.Exists(path))
        {
            Log($"no settings file at '{path}'; using defaults + OPENAI_API_KEY fallback.");
            return;
        }

        try
        {
            string json = System.IO.File.ReadAllText(path);
            var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var fromFile = JsonSerializer.Deserialize<SettingsModel>(json, opts);
            if (fromFile is null)
                return;

            if (!string.IsNullOrWhiteSpace(fromFile.BaseUrl)) model.BaseUrl = fromFile.BaseUrl;
            if (!string.IsNullOrWhiteSpace(fromFile.Model)) model.Model = fromFile.Model;
            if (!string.IsNullOrWhiteSpace(fromFile.ApiKey)) model.ApiKey = fromFile.ApiKey;
            if (!string.IsNullOrWhiteSpace(fromFile.Hotkey)) model.Hotkey = fromFile.Hotkey;
            if (fromFile.Models is { Length: > 0 }) model.Models = fromFile.Models;

            Log($"settings loaded from '{path}' (ApiKey {(string.IsNullOrWhiteSpace(model.ApiKey) ? "absent" : "present")}).");
        }
        catch (Exception ex)
        {
            Log($"failed to parse '{path}' ({ex.GetType().Name}: {ex.Message}); using defaults.");
        }
    }

    private static void Log(string m) => Console.WriteLine($"[SettingsSource] {m}");
}
