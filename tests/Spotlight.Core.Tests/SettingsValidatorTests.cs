using Spotlight.Core.Settings;

namespace Spotlight.Core.Tests;

public class SettingsValidatorTests
{
    private static SettingsModel Valid() => new()
    {
        BaseUrl = "https://api.openai.com/v1",
        Model = "gpt-4o-mini-search-preview",
        ApiKey = "sk-test",
        Hotkey = "Alt+Space",
    };

    [Fact]
    public void Validate_FullyPopulatedModel_HasNoErrorsAndIsValid()
    {
        var s = Valid();

        Assert.Empty(SettingsValidator.Validate(s));
        Assert.True(SettingsValidator.IsValid(s));
    }

    [Fact]
    public void Validate_BadBaseUrl_ReportsBaseUrlError()
    {
        var s = Valid();
        s.BaseUrl = "not-a-url";

        var errors = SettingsValidator.Validate(s);

        Assert.Contains(errors, e => e.Contains("BaseUrl", StringComparison.OrdinalIgnoreCase));
        Assert.False(SettingsValidator.IsValid(s));
    }

    [Fact]
    public void Validate_EmptyModel_ReportsModelError()
    {
        var s = Valid();
        s.Model = "";

        Assert.Contains(SettingsValidator.Validate(s), e => e.Contains("Model", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Validate_MissingApiKey_ReportsApiKeyError(string? apiKey)
    {
        var s = Valid();
        s.ApiKey = apiKey;

        Assert.Contains(SettingsValidator.Validate(s), e => e.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_EmptyHotkey_ReportsHotkeyError()
    {
        var s = Valid();
        s.Hotkey = "";

        Assert.Contains(SettingsValidator.Validate(s), e => e.Contains("Hotkey", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_MultipleBadFields_AccumulatesMultipleErrors()
    {
        var s = new SettingsModel
        {
            BaseUrl = "not-a-url",
            Model = "",
            ApiKey = "   ",
            Hotkey = "",
        };

        var errors = SettingsValidator.Validate(s);

        Assert.True(errors.Count >= 4, $"expected >= 4 errors, got {errors.Count}");
        Assert.False(SettingsValidator.IsValid(s));
    }
}
