using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Spotlight.Core.Abstractions;
using Spotlight.Core.Models;
using Spotlight.Core.Routing;
using Xunit;

namespace Spotlight.Core.Tests;

public sealed class QueryRouterTests
{
    /// <summary>
    /// Minimal in-memory index: returns preset entries whose DisplayName contains
    /// the query (case-insensitive). Empty/whitespace query returns empty.
    /// </summary>
    private sealed class FakeIndex : IAppIndexService
    {
        private readonly IReadOnlyList<AppEntry> _apps;

        public FakeIndex(params string[] names)
            => _apps = names.Select(n => new AppEntry(n, n, null, null)).ToList();

        public int Count => _apps.Count;

        public Task BuildAsync(CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public IReadOnlyList<AppEntry> Search(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return Array.Empty<AppEntry>();

            return _apps
                .Where(a => a.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase))
                .ToList();
        }
    }

    private static readonly QueryRouter Router = new();

    [Fact]
    public void Route_WithMatches_LaunchesTopApp()
    {
        var index = new FakeIndex("Code", "Calculator");

        var result = Router.Route("cal", index);

        Assert.NotEmpty(result.FilteredApps);
        Assert.Equal(DefaultAction.LaunchTopApp, result.DefaultAction);
        Assert.False(result.AskAiSuggested);
    }

    [Fact]
    public void Route_NoMatches_SuggestsAskAi()
    {
        var index = new FakeIndex("Code", "Calculator");

        var result = Router.Route("zzzz", index);

        Assert.Empty(result.FilteredApps);
        Assert.Equal(DefaultAction.AskAi, result.DefaultAction);
        Assert.True(result.AskAiSuggested);
    }

    [Fact]
    public void Route_EmptyQuery_EmptyAndAskAiNotSuggested()
    {
        var index = new FakeIndex("Code", "Calculator");

        var result = Router.Route("", index);

        Assert.Empty(result.FilteredApps);
        Assert.Equal(DefaultAction.AskAi, result.DefaultAction);
        Assert.False(result.AskAiSuggested);
    }

    [Fact]
    public void Route_WhitespaceQuery_TreatedAsEmpty()
    {
        var index = new FakeIndex("Code");

        var result = Router.Route("   ", index);

        Assert.Empty(result.FilteredApps);
        Assert.Equal(DefaultAction.AskAi, result.DefaultAction);
        Assert.False(result.AskAiSuggested);
    }

    [Fact]
    public void Route_QuestionLikeQuery_NoMatches_SuggestsAskAi()
    {
        // Empty index => no matches, and the phrase reads like a question;
        // both reasons drive AskAiSuggested = true and DefaultAction = AskAi.
        var index = new FakeIndex();

        var result = Router.Route("what is the weather?", index);

        Assert.Empty(result.FilteredApps);
        Assert.Equal(DefaultAction.AskAi, result.DefaultAction);
        Assert.True(result.AskAiSuggested);
    }

    [Fact]
    public void Route_QuestionLeadWord_SuggestsAskAi_EvenWhenAppMatches()
    {
        // The whole query "is" both Contains-matches an app ("Is Tool") AND is a
        // question lead word. So an app match exists (DefaultAction.LaunchTopApp)
        // yet AskAiSuggested is still true, driven purely by the question heuristic.
        var index = new FakeIndex("Is Tool");

        var result = Router.Route("is", index);

        Assert.NotEmpty(result.FilteredApps);
        Assert.Equal(DefaultAction.LaunchTopApp, result.DefaultAction);
        Assert.True(result.AskAiSuggested);
    }

    [Fact]
    public void Route_NullQuery_TreatedAsEmpty()
    {
        var index = new FakeIndex("Code");

        var result = Router.Route(null!, index);

        Assert.Empty(result.FilteredApps);
        Assert.Equal(DefaultAction.AskAi, result.DefaultAction);
        Assert.False(result.AskAiSuggested);
    }
}
