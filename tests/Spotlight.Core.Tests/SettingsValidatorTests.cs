using System.Linq;
using Spotlight.Core.Settings;
using Xunit;

namespace Spotlight.Core.Tests;

public sealed class SettingsValidatorTests
{
    private static SettingsModel Valid() => new()
    {
        ApiKey = "",                       // intentionally not required
        BaseUrl = "https://api.openai.com/v1",
        Model = "gpt-4o-mini",
        Hotkey = "Alt+Space",
    };

    [Fact]
    public void Validate_DefaultModel_IsValid()
    {
        var result = SettingsValidator.Validate(Valid());

        Assert.True(result.IsValid);
        Assert.Empty(result.Errors);
    }

    [Fact]
    public void Validate_MissingApiKey_StillValid()
    {
        var model = Valid();
        model.ApiKey = "";

        Assert.True(SettingsValidator.Validate(model).IsValid);
    }

    [Theory]
    [InlineData("ftp://example.com")]
    [InlineData("not-a-url")]
    [InlineData("/relative/path")]
    [InlineData("")]
    public void Validate_BadBaseUrl_IsInvalid(string baseUrl)
    {
        var model = Valid();
        model.BaseUrl = baseUrl;

        var result = SettingsValidator.Validate(model);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Base URL", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Validate_HttpBaseUrl_IsValid()
    {
        var model = Valid();
        model.BaseUrl = "http://localhost:1234/v1";

        Assert.True(SettingsValidator.Validate(model).IsValid);
    }

    [Fact]
    public void Validate_MissingModel_IsInvalid()
    {
        var model = Valid();
        model.Model = "   ";

        var result = SettingsValidator.Validate(model);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Model", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Space")]    // no modifier
    [InlineData("Alt")]      // modifier only, no key
    [InlineData("Alt+")]     // trailing key empty
    [InlineData("Ctrl+Shift")] // ends on a modifier, no key
    [InlineData("")]
    public void Validate_BadHotkey_IsInvalid(string hotkey)
    {
        var model = Valid();
        model.Hotkey = hotkey;

        var result = SettingsValidator.Validate(model);

        Assert.False(result.IsValid);
        Assert.Contains(result.Errors, e => e.Contains("Hotkey", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("Alt+Space")]
    [InlineData("Ctrl+Shift+P")]
    [InlineData("Win+K")]
    public void Validate_GoodHotkey_IsValid(string hotkey)
    {
        var model = Valid();
        model.Hotkey = hotkey;

        Assert.True(SettingsValidator.Validate(model).IsValid);
    }

    [Fact]
    public void Validate_MultipleFailures_AllReported()
    {
        var model = new SettingsModel
        {
            BaseUrl = "bad",
            Model = "",
            Hotkey = "x",
        };

        var result = SettingsValidator.Validate(model);

        Assert.False(result.IsValid);
        Assert.Equal(3, result.Errors.Count);
    }
}
