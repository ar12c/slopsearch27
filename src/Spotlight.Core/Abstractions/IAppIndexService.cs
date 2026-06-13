using Spotlight.Core.Models;

namespace Spotlight.Core.Abstractions;

/// <summary>
/// Builds and caches an index of installed Windows applications and answers
/// fuzzy search queries against it.
/// </summary>
public interface IAppIndexService
{
    /// <summary>
    /// Number of indexed apps. 0 before <see cref="BuildAsync"/> completes or
    /// when a scan fails (callers should degrade gracefully).
    /// </summary>
    int Count { get; }

    /// <summary>
    /// Enumerate installed apps and populate the index. Safe to call again to
    /// refresh; must not throw on partial scan failures (log + continue).
    /// </summary>
    Task BuildAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Return apps matching <paramref name="query"/> ranked best-first. An empty
    /// or whitespace query returns an empty list (the UI shows its default grid).
    /// Never throws.
    /// </summary>
    IReadOnlyList<AppEntry> Search(string query);
}
