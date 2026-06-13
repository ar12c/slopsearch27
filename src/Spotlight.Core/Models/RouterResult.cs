using Spotlight.Core.Models;

namespace Spotlight.Core.Routing;

/// <summary>
/// The default action the launcher should take if the user presses Enter
/// without explicitly choosing a row.
/// </summary>
public enum DefaultAction
{
    /// <summary>Launch the highest-ranked matching app.</summary>
    LaunchTopApp,

    /// <summary>Send the query to the "Ask AI" flow.</summary>
    AskAi,
}

/// <summary>
/// Pure presentation decision for a single query, produced by <c>QueryRouter</c>.
/// </summary>
/// <param name="FilteredApps">Apps matching the query, ranked best-first.</param>
/// <param name="AskAiSuggested">
/// True when "Ask AI" should be visually emphasised (e.g. there are no app
/// matches, or the query looks like a natural-language question). The Ask AI
/// row is <em>always</em> offered regardless of this flag.
/// </param>
/// <param name="DefaultAction">What Enter does when no row is explicitly selected.</param>
public sealed record RouterResult(
    IReadOnlyList<AppEntry> FilteredApps,
    bool AskAiSuggested,
    DefaultAction DefaultAction);
