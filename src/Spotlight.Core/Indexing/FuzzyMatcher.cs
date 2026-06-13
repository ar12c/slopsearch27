using Spotlight.Core.Models;

namespace Spotlight.Core.Indexing;

/// <summary>
/// A small, dependency-free fuzzy matcher used to rank <see cref="AppEntry"/>
/// instances against a user query.
///
/// The algorithm is a subsequence matcher with positional bonuses. A query only
/// matches when every one of its characters appears, in order, somewhere in the
/// candidate text (a classic "fuzzy" / subsequence match). On top of that base
/// requirement the score is shaped so the ordering is predictable:
///
///   * exact full-string match           -> largest bonus
///   * the whole query is a prefix        -> large bonus
///   * each matched char at a word        -> per-char bonus
///     boundary (start, or after a
///     space / '-' / '.' / camelCase hump)
///   * contiguous runs of matched chars   -> per-char bonus (rewards adjacency)
///   * shorter text                       -> small tie-break bonus
///
/// All bonuses are non-negative and monotonic, so "better" matches always score
/// strictly higher than "worse" ones for the same query.
/// </summary>
public static class FuzzyMatcher
{
    // Scoring weights. Chosen so the categories form a clear hierarchy:
    // an exact match always beats a prefix match, which always beats an
    // arbitrary subsequence match, regardless of incidental per-char bonuses.
    private const int ExactMatchBonus = 1_000_000;
    private const int PrefixBonus = 100_000;
    private const int WordBoundaryBonus = 100;   // per query char landing on a boundary
    private const int ContiguousBonus = 25;      // per query char adjacent to the previous match
    private const int MatchedCharBonus = 5;       // per matched char (baseline for any match)
    private const int MaxShortnessBonus = 50;     // tie-break: shorter text scores slightly higher

    /// <summary>
    /// Compute a non-negative relevance score for <paramref name="query"/> against
    /// <paramref name="text"/>. Returns 0 when there is no match (including empty /
    /// whitespace queries, or when the query is not a subsequence of the text).
    /// Higher is better. Comparison is case-insensitive.
    /// </summary>
    public static int Score(string text, string query)
    {
        if (string.IsNullOrWhiteSpace(query) || string.IsNullOrEmpty(text))
            return 0;

        // Normalize case once; we trim the query so leading/trailing spaces the
        // user typed do not break the subsequence walk.
        var t = text;
        var q = query.Trim();
        if (q.Length == 0)
            return 0;

        var lowerT = t.ToLowerInvariant();
        var lowerQ = q.ToLowerInvariant();

        // Exact full-string match (case-insensitive) is the strongest signal.
        if (lowerT.Equals(lowerQ, StringComparison.Ordinal))
            return ExactMatchBonus + ShortnessBonus(t.Length);

        // Walk the query as a subsequence of the text, accumulating bonuses.
        int score = 0;
        int qi = 0;                  // index into the query
        int lastMatchIndex = -2;     // index in text of the previously matched char

        for (int ti = 0; ti < lowerT.Length && qi < lowerQ.Length; ti++)
        {
            if (lowerT[ti] != lowerQ[qi])
                continue;

            // Baseline reward for matching a character at all.
            score += MatchedCharBonus;

            // Word-boundary bonus: char starts the text, or follows a separator,
            // or is a camelCase hump (lower/digit -> Upper) in the ORIGINAL text.
            if (IsWordBoundary(t, ti))
                score += WordBoundaryBonus;

            // Contiguity bonus: this matched char immediately follows the previous
            // matched char, i.e. the query is being matched as a tight run.
            if (ti == lastMatchIndex + 1)
                score += ContiguousBonus;

            lastMatchIndex = ti;
            qi++;
        }

        // Not all query chars were consumed -> not a subsequence -> no match.
        if (qi < lowerQ.Length)
            return 0;

        // Prefix bonus: the whole query matches the start of the text.
        if (lowerT.StartsWith(lowerQ, StringComparison.Ordinal))
            score += PrefixBonus;

        // Tie-break toward shorter names.
        score += ShortnessBonus(t.Length);

        return score;
    }

    /// <summary>
    /// Rank <paramref name="apps"/> by <see cref="Score"/> of their
    /// <see cref="AppEntry.DisplayName"/> against <paramref name="query"/>.
    /// Only entries with a positive score are kept. Ordered by score descending,
    /// then by display name (ordinal, case-insensitive) ascending. An empty or
    /// whitespace query yields an empty list. Never throws; null input is treated
    /// as empty.
    /// </summary>
    public static IReadOnlyList<AppEntry> Rank(IEnumerable<AppEntry> apps, string query)
    {
        if (apps is null || string.IsNullOrWhiteSpace(query))
            return Array.Empty<AppEntry>();

        return apps
            .Where(a => a is not null && !string.IsNullOrEmpty(a.DisplayName))
            .Select(a => (App: a, Score: Score(a.DisplayName, query)))
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.App.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.App)
            .ToList();
    }

    /// <summary>
    /// True when the character at <paramref name="index"/> begins a "word":
    /// it is the first char, follows a separator (space, '-', '.'), or is a
    /// camelCase boundary (a non-upper char followed by an upper char).
    /// </summary>
    private static bool IsWordBoundary(string text, int index)
    {
        if (index <= 0)
            return true;

        char prev = text[index - 1];
        if (prev is ' ' or '-' or '.' or '_')
            return true;

        // camelCase hump: previous char is lower/digit, current is upper.
        char cur = text[index];
        if (char.IsUpper(cur) && !char.IsUpper(prev))
            return true;

        return false;
    }

    /// <summary>
    /// Small monotonic-decreasing bonus that favors shorter text. Always in
    /// [0, <see cref="MaxShortnessBonus"/>] so it can only break ties, never
    /// override a higher-tier bonus.
    /// </summary>
    private static int ShortnessBonus(int length)
    {
        if (length <= 0)
            return MaxShortnessBonus;
        int bonus = MaxShortnessBonus - length;
        return bonus > 0 ? bonus : 0;
    }
}
