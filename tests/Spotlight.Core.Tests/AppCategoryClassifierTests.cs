using System.Linq;
using Spotlight.Core.Indexing;
using Spotlight.Core.Models;
using Xunit;

namespace Spotlight.Core.Tests;

public sealed class AppCategoryClassifierTests
{
    private static readonly AppCategoryClassifier Classifier = new();

    // -------------------------------------------------------------------------
    // Categories contract
    // -------------------------------------------------------------------------

    [Fact]
    public void Categories_IsNonEmpty()
    {
        Assert.NotEmpty(Classifier.Categories);
    }

    [Fact]
    public void Categories_IsStable_AcrossCalls()
    {
        // Two separate instances must expose the same stable category list.
        var a = new AppCategoryClassifier();
        var b = new AppCategoryClassifier();
        Assert.True(a.Categories.SequenceEqual(b.Categories));
    }

    [Fact]
    public void Categories_DoesNotContainAll()
    {
        // "All" is a UI-layer concept prepended by the caller; classifier never emits it.
        Assert.DoesNotContain("All", Classifier.Categories, StringComparer.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // Null / empty guard — never throws
    // -------------------------------------------------------------------------

    [Fact]
    public void Classify_NullDisplayName_ReturnsNull()
    {
        var app = new AppEntry(null!, "launch", null, null);
        Assert.Null(Classifier.Classify(app));
    }

    [Fact]
    public void Classify_EmptyDisplayName_ReturnsNull()
    {
        var app = new AppEntry(string.Empty, "launch", null, null);
        Assert.Null(Classifier.Classify(app));
    }

    [Fact]
    public void Classify_WhitespaceDisplayName_ReturnsNull()
    {
        var app = new AppEntry("   ", "launch", null, null);
        Assert.Null(Classifier.Classify(app));
    }

    [Fact]
    public void Classify_NullApp_DoesNotThrow()
    {
        // AppEntry is a record so we cannot pass null directly, but we can pass
        // an app whose every field is null to exercise all null guards.
        var app = new AppEntry(null!, null!, null, null);
        var ex = Record.Exception(() => Classifier.Classify(app));
        Assert.Null(ex);
    }

    // -------------------------------------------------------------------------
    // Unclassified app → null
    // -------------------------------------------------------------------------

    [Fact]
    public void Classify_UnknownApp_ReturnsNull()
    {
        var app = new AppEntry("Zyzzyx Widget", "zyzzyx.exe", null, null);
        Assert.Null(Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Determinism
    // -------------------------------------------------------------------------

    [Fact]
    public void Classify_SameInput_ReturnsSameOutput()
    {
        var app = new AppEntry("Visual Studio Code", "code.exe", null, null);
        var first  = Classifier.Classify(app);
        var second = Classifier.Classify(app);
        Assert.Equal(first, second);
    }

    // -------------------------------------------------------------------------
    // Case-insensitivity
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("photoshop",   "Creativity")]
    [InlineData("PHOTOSHOP",   "Creativity")]
    [InlineData("Photoshop",   "Creativity")]
    [InlineData("pHoToShOp",   "Creativity")]
    public void Classify_CaseInsensitive_Creativity(string name, string expected)
    {
        var app = new AppEntry(name, "adobe.exe", null, null);
        Assert.Equal(expected, Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Developer
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Visual Studio Code")]
    [InlineData("Visual Studio 2022")]
    [InlineData("Windows Terminal")]
    [InlineData("Git Bash")]
    [InlineData("Docker Desktop")]
    [InlineData("Node.js")]
    [InlineData("Python 3.12")]
    [InlineData("IntelliJ IDEA")]
    [InlineData("PyCharm")]
    [InlineData("Vim")]
    [InlineData("Windows PowerShell")]
    [InlineData("WSL")]
    [InlineData("Android SDK Manager")]
    public void Classify_DeveloperApps_ReturnsDeveloper(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Developer", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Creativity
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Adobe Photoshop 2025")]
    [InlineData("Adobe Illustrator")]
    [InlineData("Adobe Premiere Pro")]
    [InlineData("Adobe After Effects")]
    [InlineData("Adobe Lightroom")]
    [InlineData("Blender")]
    [InlineData("Figma")]
    [InlineData("GIMP")]
    [InlineData("Inkscape")]
    [InlineData("Audacity")]
    [InlineData("DaVinci Resolve")]
    public void Classify_CreativityApps_ReturnsCreativity(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Creativity", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Productivity
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Microsoft Word")]
    [InlineData("Microsoft Excel")]
    [InlineData("Microsoft PowerPoint")]
    [InlineData("Notion")]
    [InlineData("Obsidian")]
    [InlineData("Microsoft Office")]
    [InlineData("Microsoft OneNote")]
    [InlineData("Adobe Acrobat")]
    [InlineData("PDF Reader")]
    [InlineData("Windows Calendar")]
    public void Classify_ProductivityApps_ReturnsProductivity(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Productivity", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Communication
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Slack")]
    [InlineData("Microsoft Teams")]
    [InlineData("Discord")]
    [InlineData("Zoom")]
    [InlineData("Microsoft Outlook")]
    [InlineData("Telegram")]
    [InlineData("WhatsApp")]
    [InlineData("Skype")]
    public void Classify_CommunicationApps_ReturnsCommunication(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Communication", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Media
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Spotify")]
    [InlineData("VLC media player")]
    [InlineData("Netflix")]
    [InlineData("iTunes")]
    [InlineData("Windows Media Player")]
    [InlineData("Video Player Pro")]
    public void Classify_MediaApps_ReturnsMedia(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Media", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Games
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Steam")]
    [InlineData("Epic Games Launcher")]
    [InlineData("Minecraft Launcher")]
    [InlineData("Xbox")]
    [InlineData("Riot Client")]
    [InlineData("Solitaire Game")]
    public void Classify_GamesApps_ReturnsGames(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Games", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Web
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Google Chrome")]
    [InlineData("Mozilla Firefox")]
    [InlineData("Microsoft Edge")]
    [InlineData("Opera")]
    [InlineData("Brave Browser")]
    public void Classify_WebApps_ReturnsWeb(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Web", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Utilities
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Windows Settings")]
    [InlineData("Calculator")]
    [InlineData("Notepad")]
    [InlineData("Control Panel")]
    [InlineData("Task Manager")]
    [InlineData("Disk Cleaner")]
    public void Classify_UtilitiesApps_ReturnsUtilities(string name)
    {
        var app = new AppEntry(name, name, null, null);
        Assert.Equal("Utilities", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // First-match-wins: Developer wins over any other category
    // -------------------------------------------------------------------------

    [Fact]
    public void Classify_VisualStudioCode_ReturnsDeveloper_NotOther()
    {
        // "Visual Studio Code" contains "code" → Developer.
        // Ensures it doesn't accidentally fall into Creativity or Productivity.
        var app = new AppEntry("Visual Studio Code", "code.exe", null, null);
        Assert.Equal("Developer", Classifier.Classify(app));
    }

    // -------------------------------------------------------------------------
    // Classify result is always a known category or null
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData("Adobe Photoshop 2025")]
    [InlineData("Slack")]
    [InlineData("Steam")]
    [InlineData("Totally Unknown App XYZ")]
    public void Classify_ResultIsKnownCategoryOrNull(string name)
    {
        var app    = new AppEntry(name, name, null, null);
        var result = Classifier.Classify(app);

        if (result is not null)
            Assert.Contains(result, Classifier.Categories);
    }
}
