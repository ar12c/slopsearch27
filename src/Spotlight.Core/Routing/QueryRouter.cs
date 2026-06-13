using Spotlight.Core.Models;

namespace Spotlight.Core.Routing;

/// <summary>
/// Decides what to do with a user query. For v1 every non-empty query is routed
/// to the Ask-AI engine.
/// </summary>
/// <remarks>
/// App-search routing (e.g. launching or listing installed apps) is a reserved
/// seam for a later milestone: it would inspect the query here and return a
/// <see cref="QueryAction"/> such as <c>LaunchApp</c>/<c>ShowAppResults</c> before
/// falling back to <see cref="QueryAction.AskAi"/>.
/// </remarks>
public sealed class QueryRouter
{
    /// <summary>
    /// Routes <paramref name="query"/> to an action. The query is trimmed; a null,
    /// empty, or whitespace-only query is invalid.
    /// </summary>
    /// <exception cref="ArgumentException">The query is null, empty, or whitespace-only.</exception>
    public RouterResult Route(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            throw new ArgumentException("Query must be a non-empty, non-whitespace string.", nameof(query));

        return new RouterResult(QueryAction.AskAi, query.Trim());
    }
}
