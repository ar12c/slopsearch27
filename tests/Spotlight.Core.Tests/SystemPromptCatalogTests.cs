using Spotlight.Core.Ai;

namespace Spotlight.Core.Tests;

public class SystemPromptCatalogTests
{
    // Mirrors the bundled src/Spotlight.Shell/system_prompt.json document.
    private const string BundledJson = """
        {
          "text_display_direct": "You are a helpful assistant built into a desktop spotlight search box. Answer the user's question directly and concisely, leading with the most useful information."
        }
        """;

    [Fact]
    public void Resolve_KnownVariant_ReturnsNonEmptyString()
    {
        string? prompt = SystemPromptCatalog.Resolve(BundledJson, "text_display_direct");

        Assert.False(string.IsNullOrWhiteSpace(prompt));
    }

    [Fact]
    public void Resolve_MissingKey_ReturnsNull()
    {
        Assert.Null(SystemPromptCatalog.Resolve(BundledJson, "does_not_exist"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{ not valid json")]
    [InlineData("[1,2,3]")]
    public void Resolve_InvalidOrNonObjectJson_ReturnsNull(string json)
    {
        Assert.Null(SystemPromptCatalog.Resolve(json, "text_display_direct"));
    }

    [Fact]
    public void Resolve_NonStringValue_ReturnsNull()
    {
        Assert.Null(SystemPromptCatalog.Resolve("""{ "text_display_direct": 42 }""", "text_display_direct"));
    }
}
