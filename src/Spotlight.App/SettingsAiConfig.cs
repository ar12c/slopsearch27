using Spotlight.Core.Abstractions;
using Spotlight.Core.Settings;

namespace Spotlight.App;

/// <summary>
/// Adapts the live, persisted <see cref="SettingsModel"/> onto the
/// <see cref="IAiConfig"/> that <c>AiService</c> consumes. Holds a reference to
/// the current model so a save can be reflected without rebuilding the
/// <c>AiService</c> instance: <see cref="Update"/> swaps the wrapped model.
/// </summary>
public sealed class SettingsAiConfig : IAiConfig
{
    private SettingsModel _model;

    public SettingsAiConfig(SettingsModel model) => _model = model;

    /// <summary>Replace the wrapped model after settings are saved.</summary>
    public void Update(SettingsModel model) => _model = model;

    public string BaseUrl => _model.BaseUrl;

    public string Model => _model.Model;

    public string ApiKey => _model.ApiKey;
}
