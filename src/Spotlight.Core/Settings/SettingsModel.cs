namespace Spotlight.Core.Settings;

/// <summary>
/// User-editable configuration. Persisted to
/// <c>%AppData%\LiquidSpotlight\settings.json</c> by the app layer, with
/// <see cref="ApiKey"/> encrypted at rest via DPAPI. This type itself never
/// performs encryption — it is plain data + validation.
/// </summary>
public sealed class SettingsModel
{
    /// <summary>Default OpenAI-compatible base URL.</summary>
    public const string DefaultBaseUrl = "https://api.openai.com/v1";

    /// <summary>
    /// Default web-search-capable model. User-overridable to target other
    /// providers (OpenRouter <c>:online</c>, Perplexity <c>sonar</c>, a local
    /// server, etc.).
    /// </summary>
    public const string DefaultModel = "gpt-4o-mini-search-preview";

    /// <summary>Default global summon hotkey.</summary>
    public const string DefaultHotkey = "Alt+Space";

    /// <summary>The API bearer key. Stored encrypted at rest; never logged.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>OpenAI-compatible base URL, e.g. <c>https://api.openai.com/v1</c>.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>Chat completions model id.</summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>Global summon hotkey gesture string, e.g. <c>Alt+Space</c>.</summary>
    public string Hotkey { get; set; } = DefaultHotkey;

    /// <summary>True when an API key has been supplied (any non-whitespace value).</summary>
    public bool IsApiKeyConfigured => !string.IsNullOrWhiteSpace(ApiKey);

    public SettingsModel Clone() => new()
    {
        ApiKey = ApiKey,
        BaseUrl = BaseUrl,
        Model = Model,
        Hotkey = Hotkey,
    };
}

/// <summary>Result of validating a <see cref="SettingsModel"/>.</summary>
/// <param name="IsValid">True when there are no errors.</param>
/// <param name="Errors">Human-readable validation messages (empty when valid).</param>
public sealed record SettingsValidationResult(bool IsValid, IReadOnlyList<string> Errors)
{
    public static SettingsValidationResult Ok { get; } =
        new(true, Array.Empty<string>());

    public static SettingsValidationResult Fail(IReadOnlyList<string> errors) =>
        new(errors.Count == 0, errors);
}
