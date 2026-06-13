using Spotlight.Core.Models;
using Spotlight.Core.Routing;

namespace Spotlight.Core.Tests;

public class QueryRouterTests
{
    private readonly QueryRouter _router = new();

    [Fact]
    public void Route_NonEmptyQuery_ReturnsAskAiWithSameQuery()
    {
        var result = _router.Route("what is the weather");

        Assert.Equal(QueryAction.AskAi, result.Action);
        Assert.Equal("what is the weather", result.Query);
    }

    [Fact]
    public void Route_WhitespacePaddedQuery_ReturnsAskAiWithTrimmedQuery()
    {
        var result = _router.Route("   hello world   ");

        Assert.Equal(QueryAction.AskAi, result.Action);
        Assert.Equal("hello world", result.Query);
    }

    [Fact]
    public void Route_NullQuery_Throws()
    {
        Assert.Throws<ArgumentException>(() => _router.Route(null!));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void Route_WhitespaceOnlyQuery_Throws(string query)
    {
        Assert.Throws<ArgumentException>(() => _router.Route(query));
    }
}
