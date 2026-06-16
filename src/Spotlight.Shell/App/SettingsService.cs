using System.Text.Json;
using Spotlight.Core.Settings;
using Spotlight.Shell.Interop;

namespace Spotlight.Shell.App;

/// <summary>
/// DPAPI-backed read/write configuration store for the Ask-AI engine (spec §7). Supersedes the
/// earlier read-only <c>SettingsSource</c>.
///
/// The API key is encrypted at rest with Windows DPAPI (CurrentUser scope, see <see cref="Dpapi"/>)
/// and stored base64 in the JSON; it is held in plaintext only in memory and never logged. The
/// on-disk shape mirrors <see cref="SettingsModel"/> except <see cref="SettingsModel.ApiKey"/>
/// holds the DPAPI ciphertext.
///
/// <para><b>Load</b> resolution order:</para>
/// <list type="number">
///   <item><c>%AppData%\LiquidSpotlight\settings.json</c> — ApiKey DPAPI-decrypted; a decrypt
///     failure (corrupt blob, copied profile, or a legacy plaintext key) leaves the key absent so
///     the user re-enters it (spec §10).</item>
///   <item><c>OPENAI_API_KEY</c> environment variable as the ApiKey fallback.</item>
///   <item>Built-in defaults.</item>
/// </list>
/// Both <see cref="Load"/> and <see cref="Save"/> are no-throw.
/// </summary>
internal static class SettingsService
{
    private const string DefaultBaseUrl = "https://api.openai.com/v1";
    private const string DefaultModel = "gpt-4o-mini";

    /// <summary>Full path to the settings file (may not exist).</summary>
    public static string SettingsFilePath =>
        System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LiquidSpotlight",
            "settings.json");

    /// <summary>
    /// Loads current settings. Never throws: a missing/malformed file falls back to defaults plus
    /// the OPENAI_API_KEY environment variable. ApiKey may still be null/empty (the ViewModel
    /// validates and prompts the user to add a key in that case).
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

    /// <summary>
    /// Persists <paramref name="model"/> to disk, DPAPI-encrypting the ApiKey (base64). The
    /// plaintext key is never written or logged. Returns false (and logs) on IO/crypto failure;
    /// the passed-in model is left unmodified.
    /// </summary>
    public static bool Save(SettingsModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        try
        {
            string path = SettingsFilePath;
            string? dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);

            // Serialize a copy whose ApiKey is the DPAPI ciphertext — never the plaintext key.
            // Strip whitespace/newlines first: a key pasted with a trailing newline would otherwise
            // be stored verbatim and later blow up header construction ("New-line characters are not
            // allowed in header values"), surfacing as a silent "couldn't reach" on every request.
            string? cleanKey = model.ApiKey is null
                ? null
                : model.ApiKey.Replace("\r", "").Replace("\n", "").Trim();
            string? cipher = string.IsNullOrEmpty(cleanKey) ? null : Dpapi.Protect(cleanKey);
            if (!string.IsNullOrEmpty(cleanKey) && cipher is null)
                Log("WARNING: DPAPI Protect failed; writing settings WITHOUT the key (it must be re-entered).");

            var onDisk = new SettingsModel
            {
                BaseUrl = model.BaseUrl,
                Model = model.Model,
                ApiKey = cipher,          // base64 DPAPI blob, or null
                Hotkey = model.Hotkey,
                Models = model.Models,
            };

            var opts = new JsonSerializerOptions { WriteIndented = true };
            System.IO.File.WriteAllText(path, JsonSerializer.Serialize(onDisk, opts));
            Log($"settings saved to '{path}' (ApiKey {(cipher is null ? "absent" : "encrypted")}).");
            return true;
        }
        catch (Exception ex)
        {
            Log($"failed to save settings ({ex.GetType().Name}: {ex.Message}).");
            return false;
        }
    }

    /// <summary>
    /// Writes a first-run template (defaults, no key) when no settings file exists yet (spec §7).
    /// No-op if the file is already present.
    /// </summary>
    public static void EnsureTemplate()
    {
        if (System.IO.File.Exists(SettingsFilePath))
            return;
        Save(new SettingsModel { BaseUrl = DefaultBaseUrl, Model = DefaultModel });
    }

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
            if (!string.IsNullOrWhiteSpace(fromFile.Hotkey)) model.Hotkey = fromFile.Hotkey;
            if (fromFile.Models is { Length: > 0 }) model.Models = fromFile.Models;

            // ApiKey on disk is a DPAPI ciphertext (base64). Decrypt it; a failure (corrupt blob,
            // copied profile, or a legacy plaintext key) leaves the key absent so the user
            // re-enters it via the settings panel (spec §10). The env-var fallback still applies.
            if (!string.IsNullOrWhiteSpace(fromFile.ApiKey))
            {
                string? plain = Dpapi.Unprotect(fromFile.ApiKey);
                if (!string.IsNullOrWhiteSpace(plain))
                    model.ApiKey = plain;
                else
                    Log("stored ApiKey could not be decrypted (corrupt or different user); treating as absent.");
            }

            Log($"settings loaded from '{path}' (ApiKey {(string.IsNullOrWhiteSpace(model.ApiKey) ? "absent" : "present")}).");
        }
        catch (Exception ex)
        {
            Log($"failed to parse '{path}' ({ex.GetType().Name}: {ex.Message}); using defaults.");
        }
    }

    private static void Log(string m) => Console.WriteLine($"[SettingsService] {m}");
}
