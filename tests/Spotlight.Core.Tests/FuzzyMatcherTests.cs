using System.Linq;
using Spotlight.Core.Indexing;
using Spotlight.Core.Models;
using Xunit;

namespace Spotlight.Core.Tests;

public sealed class FuzzyMatcherTests
{
    private static AppEntry App(string name) => new(name, name, null, null);

    private static IReadOnlyList<AppEntry> Sample() => new[]
    {
        App("Code"),
        App("Visual Studio Code"),
        App("Notepad"),
        App("Command Prompt"),
        App("Calculator"),
        App("Control Panel"),
    };

    private static string[] Names(IReadOnlyList<AppEntry> apps)
        => apps.Select(a => a.DisplayName).ToArray();

    [Fact]
    public void Score_NonSubsequence_ReturnsZero()
    {
        // "zzz" is not a subsequence of the text -> no match.
        Assert.Equal(0, FuzzyMatcher.Score("Visual Studio Code", "zzz"));
    }

    [Fact]
    public void Score_EmptyOrWhitespaceQuery_ReturnsZero()
    {
        Assert.Equal(0, FuzzyMatcher.Score("Code", ""));
        Assert.Equal(0, FuzzyMatcher.Score("Code", "   "));
    }

    [Fact]
    public void Score_EmptyText_ReturnsZero()
    {
        Assert.Equal(0, FuzzyMatcher.Score("", "code"));
    }

    [Fact]
    public void Score_ExactMatch_OutranksSubstringMatch()
    {
        // "code" exactly equals "Code" (case-insensitive), but is only an
        // embedded subsequence of "Visual Studio Code".
        var exact = FuzzyMatcher.Score("Code", "code");
        var substring = FuzzyMatcher.Score("Visual Studio Code", "code");

        Assert.True(exact > 0);
        Assert.True(substring > 0);
        Assert.True(exact > substring);
    }

    [Fact]
    public void Score_Acronym_Subsequence_Matches()
    {
        // v-s-c appears in order across "Visual Studio Code".
        Assert.True(FuzzyMatcher.Score("Visual Studio Code", "vsc") > 0);
    }

    [Fact]
    public void Rank_EmptyQuery_ReturnsEmpty()
    {
        Assert.Empty(FuzzyMatcher.Rank(Sample(), ""));
        Assert.Empty(FuzzyMatcher.Rank(Sample(), "   "));
    }

    [Fact]
    public void Rank_NullApps_ReturnsEmpty()
    {
        Assert.Empty(FuzzyMatcher.Rank(null!, "code"));
    }

    [Fact]
    public void Rank_FiltersNonMatches()
    {
        var ranked = FuzzyMatcher.Rank(Sample(), "code");

        // Only "Code" and "Visual Studio Code" contain c-o-d-e as a subsequence.
        Assert.All(ranked, a => Assert.True(FuzzyMatcher.Score(a.DisplayName, "code") > 0));
        Assert.DoesNotContain(ranked, a => a.DisplayName == "Notepad");
        Assert.DoesNotContain(ranked, a => a.DisplayName == "Calculator");
    }

    [Fact]
    public void Rank_ExactBeatsSubstring_OrderingStable()
    {
        var ranked = FuzzyMatcher.Rank(Sample(), "code");

        // "Code" (exact) must come before "Visual Studio Code" (substring).
        Assert.Equal(new[] { "Code", "Visual Studio Code" }, Names(ranked));
    }

    [Fact]
    public void Rank_Acronym_YieldsOnlyMatchingEntry()
    {
        var ranked = FuzzyMatcher.Rank(Sample(), "vsc");

        Assert.Equal(new[] { "Visual Studio Code" }, Names(ranked));
    }

    [Fact]
    public void Rank_TieBreaksByDisplayNameAscending()
    {
        // Two entries that score identically for query "ca": both match at the
        // first word boundary with the same length pattern differences resolved
        // by the ordinal-ignore-case display-name tie-break.
        var apps = new[] { App("Cb"), App("Ca") };
        var ranked = FuzzyMatcher.Rank(apps, "c");

        // Same first-char boundary score; tie-break orders "Ca" before "Cb".
        Assert.Equal(new[] { "Ca", "Cb" }, Names(ranked));
    }
}
