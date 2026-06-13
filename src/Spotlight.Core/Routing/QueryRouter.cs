using Spotlight.Core.Abstractions;
using Spotlight.Core.Models;

namespace Spotlight.Core.Routing;

/// <summary>
/// Pure, allocation-light decision logic that turns a raw query string plus the
/// app index into a <see cref="RouterResult"/>. No I/O, never throws.
/// </summary>
public sealed class QueryRouter
{
    /// <summary>
    /// Word-boundary question-lead words. If the query's first token is one of
    /// these (case-insensitive), the query "looks like a question".
    /// </summary>
    private static readonly HashSet<string> QuestionLeadWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "who", "what", "when", "where", "why", "how", "which",
        "is", "are", "can", "does", "do", "should", "could", "would",
    };

    /// <summary>
    /// Decide what the launcher should show / do for <paramref name="query"/>.
    /// Never throws; a null query is treated as empty.
    /// </summary>
    public RouterResult Route(string query, IAppIndexService index)
    {
        var trimmed = (query ?? string.Empty).Trim();

        // Nothing typed yet: no app matches, Ask AI is the fallback default but
        // not "suggested" (no emphasis until the user actually types something).
        if (trimmed.Length == 0)
        {
            return new RouterResult(
                FilteredApps: Array.Empty<AppEntry>(),
                AskAiSuggested: false,
                DefaultAction: DefaultAction.AskAi);
        }

        var filtered = index.Search(trimmed);
        var hasMatches = filtered.Count > 0;

        // Enter launches the top app when we have matches; otherwise Ask AI.
        var defaultAction = hasMatches ? DefaultAction.LaunchTopApp : DefaultAction.AskAi;

        // Emphasise Ask AI when there are no app matches OR the query reads like a
        // natural-language question. The Ask AI row is always offered by the UI;
        // this flag only controls visual emphasis.
        var askAiSuggested = !hasMatches || LooksLikeQuestion(trimmed);

        return new RouterResult(filtered, askAiSuggested, defaultAction);
    }

    /// <summary>
    /// Heuristic for "looks like a question": ends with '?', OR the first word is
    /// a known question/lead word, OR it's a long multi-word phrase
    /// (contains a space AND length &gt; 18). Input is assumed already trimmed.
    /// </summary>
    private static bool LooksLikeQuestion(string trimmed)
    {
        if (trimmed.EndsWith('?'))
        {
            return true;
        }

        // First whitespace-delimited token, compared at a word boundary.
        var firstSpace = trimmed.IndexOf(' ');
        var firstWord = firstSpace < 0 ? trimmed : trimmed[..firstSpace];
        if (QuestionLeadWords.Contains(firstWord))
        {
            return true;
        }

        // Long natural-language phrase: multiple words and noticeably long.
        if (trimmed.Length > 18 && trimmed.Contains(' '))
        {
            return true;
        }

        return false;
    }
}
