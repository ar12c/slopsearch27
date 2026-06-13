using System.Runtime.CompilerServices;
using System.Text.Json;

namespace Spotlight.Core.Ai;

/// <summary>
/// Pure, network-free parser that turns a stream of raw Server-Sent-Events lines
/// (as produced by an OpenAI-compatible <c>/chat/completions</c> call with
/// <c>stream: true</c>) into <see cref="AiStreamEvent"/>s.
///
/// Splitting parsing from transport keeps this unit-testable against recorded
/// fixtures with no live network. <c>AiService</c> is responsible only for the
/// HTTP request and feeding response lines into <see cref="ParseAsync"/>.
/// </summary>
/// <remarks>
/// Contract (implemented by the AI agent; relied on by tests):
/// <list type="bullet">
/// <item>Each input string is one line from the SSE body (no trailing newline).</item>
/// <item>Lines are typically <c>data: {json}</c>; blank lines and non-<c>data:</c> lines are ignored.</item>
/// <item>The sentinel line <c>data: [DONE]</c> ends the stream and yields <see cref="AiStreamEvent.Done"/>.</item>
/// <item>Answer text comes from <c>choices[0].delta.content</c> → <see cref="AiStreamEvent.TokenDelta"/>.</item>
/// <item>
/// Citations are accumulated from <c>url_citation</c> annotations found on either
/// <c>choices[0].delta.annotations[]</c> or <c>choices[0].message.annotations[]</c>,
/// and emitted once as a single <see cref="AiStreamEvent.Citations"/> before <see cref="AiStreamEvent.Done"/>.
/// </item>
/// <item>Malformed JSON on an individual line is skipped (tolerant), not fatal.</item>
/// </list>
/// </remarks>
public static class OpenAiSseParser
{
    /// <summary>
    /// Parse a sequence of raw SSE lines into answer events. Implemented by the
    /// AI agent; this stub exists only to pin the signature for parallel work.
    /// </summary>
    public static async IAsyncEnumerable<AiStreamEvent> ParseAsync(
        IAsyncEnumerable<string> sseLines,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        // Citations accumulated across the stream, deduplicated by URL, first-seen order preserved.
        var citations = new List<Citation>();
        var seenUrls = new HashSet<string>(StringComparer.Ordinal);
        var done = false;

        await foreach (var rawLine in sseLines.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(rawLine))
                continue;

            // Only "data:" lines carry payloads; everything else (comments, event:, blank) is ignored.
            if (!rawLine.StartsWith("data:", StringComparison.Ordinal))
                continue;

            var payload = rawLine.Substring("data:".Length);
            // Trim exactly one optional leading space after "data:".
            if (payload.StartsWith(" ", StringComparison.Ordinal))
                payload = payload.Substring(1);

            if (payload == "[DONE]")
            {
                done = true;
                break;
            }

            // Per-line tolerant JSON parse: a malformed line is skipped, never fatal.
            JsonDocument? doc = null;
            try
            {
                doc = JsonDocument.Parse(payload);
            }
            catch (JsonException)
            {
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                    continue;

                if (!root.TryGetProperty("choices", out var choices)
                    || choices.ValueKind != JsonValueKind.Array
                    || choices.GetArrayLength() == 0)
                {
                    continue;
                }

                var choice = choices[0];

                // Token text from choices[0].delta.content.
                string? text = null;
                if (choice.TryGetProperty("delta", out var delta)
                    && delta.ValueKind == JsonValueKind.Object)
                {
                    if (delta.TryGetProperty("content", out var content)
                        && content.ValueKind == JsonValueKind.String)
                    {
                        text = content.GetString();
                    }

                    CollectAnnotations(delta, citations, seenUrls);
                }

                // Annotations may instead live on choices[0].message.annotations[].
                if (choice.TryGetProperty("message", out var message)
                    && message.ValueKind == JsonValueKind.Object)
                {
                    CollectAnnotations(message, citations, seenUrls);
                }

                if (!string.IsNullOrEmpty(text))
                    yield return new AiStreamEvent.TokenDelta(text!);
            }
        }

        // Whether or not [DONE] was seen, emit collected citations before Done.
        if (citations.Count > 0)
            yield return new AiStreamEvent.Citations(citations);

        yield return new AiStreamEvent.Done();

        // 'done' is informational; behavior (citations then Done) is identical either way.
        _ = done;
    }

    /// <summary>
    /// Scan the <c>annotations</c> array on <paramref name="container"/> (a delta or
    /// message element) for <c>url_citation</c> entries and append new ones (by URL).
    /// </summary>
    private static void CollectAnnotations(
        JsonElement container,
        List<Citation> citations,
        HashSet<string> seenUrls)
    {
        if (!container.TryGetProperty("annotations", out var annotations)
            || annotations.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        foreach (var ann in annotations.EnumerateArray())
        {
            if (ann.ValueKind != JsonValueKind.Object)
                continue;

            if (ann.TryGetProperty("type", out var type)
                && type.ValueKind == JsonValueKind.String
                && type.GetString() != "url_citation")
            {
                continue;
            }

            // Nested form: { "url_citation": { ... } }. Tolerant: fall back to the
            // annotation object itself when fields are inlined.
            var source = ann;
            if (ann.TryGetProperty("url_citation", out var nested)
                && nested.ValueKind == JsonValueKind.Object)
            {
                source = nested;
            }

            var url = GetString(source, "url");
            if (string.IsNullOrEmpty(url))
                continue;

            if (!seenUrls.Add(url!))
                continue;

            var title = GetString(source, "title") ?? string.Empty;
            var startIndex = GetInt(source, "start_index");
            var endIndex = GetInt(source, "end_index");

            citations.Add(new Citation(title, url!, startIndex, endIndex));
        }
    }

    private static string? GetString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static int GetInt(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.Number
            && v.TryGetInt32(out var i)
            ? i
            : 0;
}
