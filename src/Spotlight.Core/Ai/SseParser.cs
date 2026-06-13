using System.Text.Json;
using Spotlight.Core.Models;

namespace Spotlight.Core.Ai;

/// <summary>
/// Pure, network-free parser for OpenAI-compatible Chat Completions
/// Server-Sent-Events (SSE) streams.
/// </summary>
public static class SseParser
{
    /// <summary>
    /// Parses raw event-stream lines into <see cref="AiStreamEvent"/>s.
    /// Lenient: malformed <c>data:</c> payloads are skipped (no throw, no Error event).
    /// Emits <see cref="AiStreamEvent.Done"/> only when <c>data: [DONE]</c> is actually seen;
    /// the caller decides whether to synthesize a terminal Done otherwise.
    /// Citation <c>Index</c> is 1-based, assigned in first-seen order across the whole
    /// stream and deduplicated by URL.
    /// </summary>
    public static IEnumerable<AiStreamEvent> ParseLines(IEnumerable<string> rawLines)
    {
        var state = new ParseState();
        foreach (var line in rawLines)
        {
            foreach (var ev in ParseLine(line, state))
            {
                yield return ev;
                if (ev.Kind == AiStreamEventKind.Done)
                    yield break;
            }
        }
    }

    /// <summary>
    /// Mutable parse state shared across lines so that citation dedupe/indexing
    /// is consistent whether lines are parsed in bulk or incrementally (e.g. by AiClient).
    /// </summary>
    internal sealed class ParseState
    {
        public readonly HashSet<string> SeenUrls = new(StringComparer.Ordinal);
        public int NextCitationIndex = 1;
    }

    /// <summary>
    /// Parses a single raw line, advancing <paramref name="state"/>. Yields zero or
    /// more events. A <c>[DONE]</c> line yields a single <see cref="AiStreamEventKind.Done"/>.
    /// </summary>
    internal static IEnumerable<AiStreamEvent> ParseLine(string line, ParseState state)
    {
        if (string.IsNullOrEmpty(line))
            yield break;

        const string prefix = "data: ";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
            yield break;

        var payload = line.Substring(prefix.Length).Trim();
        if (payload.Length == 0)
            yield break;

        if (payload == "[DONE]")
        {
            yield return AiStreamEvent.Done();
            yield break;
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload);
        }
        catch (JsonException)
        {
            // Lenient: skip malformed lines silently.
            yield break;
        }

        using (doc)
        {
            if (!doc.RootElement.TryGetProperty("choices", out var choices)
                || choices.ValueKind != JsonValueKind.Array
                || choices.GetArrayLength() == 0)
            {
                yield break;
            }

            var delta = choices[0];
            if (!delta.TryGetProperty("delta", out delta)
                || delta.ValueKind != JsonValueKind.Object)
            {
                yield break;
            }

            // Token content.
            if (delta.TryGetProperty("content", out var content)
                && content.ValueKind == JsonValueKind.String)
            {
                var text = content.GetString();
                if (!string.IsNullOrEmpty(text))
                    yield return AiStreamEvent.Token(text);
            }

            // Annotations / citations.
            if (delta.TryGetProperty("annotations", out var annotations)
                && annotations.ValueKind == JsonValueKind.Array)
            {
                foreach (var ann in annotations.EnumerateArray())
                {
                    if (ann.ValueKind != JsonValueKind.Object)
                        continue;
                    if (!ann.TryGetProperty("type", out var type)
                        || type.ValueKind != JsonValueKind.String
                        || type.GetString() != "url_citation")
                    {
                        continue;
                    }
                    if (!ann.TryGetProperty("url_citation", out var uc)
                        || uc.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var url = uc.TryGetProperty("url", out var urlEl)
                        && urlEl.ValueKind == JsonValueKind.String
                        ? urlEl.GetString()
                        : null;
                    if (string.IsNullOrEmpty(url))
                        continue;

                    if (!state.SeenUrls.Add(url))
                        continue; // duplicate URL — keep first, do not re-emit.

                    var title = uc.TryGetProperty("title", out var titleEl)
                        && titleEl.ValueKind == JsonValueKind.String
                        ? titleEl.GetString() ?? string.Empty
                        : string.Empty;

                    yield return AiStreamEvent.ForCitation(
                        new Citation(state.NextCitationIndex++, title, url));
                }
            }
        }
    }
}
