using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Spotlight.Core.Models;

namespace Spotlight.Core.Ai;

/// <summary>
/// Streams Ask-AI answers from an OpenAI-compatible Chat Completions endpoint.
/// Network failures, non-success HTTP, and parse errors are surfaced as a single
/// terminal <see cref="AiStreamEventKind.Error"/> event rather than thrown.
/// </summary>
public sealed class AiClient : IAiClient
{
    /// <summary>
    /// Sent on every request. Cloudflare-fronted endpoints (e.g. voidai) reject
    /// requests that arrive with no User-Agent — and .NET's <see cref="HttpClient"/>
    /// sends none by default — so an explicit value is required or every call 403s.
    /// </summary>
    private const string UserAgent = "LiquidSpotlight/1.0";

    /// <summary>
    /// Builds the <c>Authorization: Bearer</c> header from a key that may have been pasted with
    /// surrounding whitespace or embedded newlines (a very common copy artifact). .NET throws
    /// <see cref="FormatException"/> if a header value contains a newline, which otherwise surfaces
    /// as a silent "couldn't reach" — so strip CR/LF and trim. An empty key is left unset (some
    /// OpenAI-compatible gateways allow unauthenticated GET /models).
    /// </summary>
    private static void SetAuth(HttpRequestMessage request, string? apiKey)
    {
        string key = (apiKey ?? string.Empty).Replace("\r", "").Replace("\n", "").Trim();
        if (key.Length > 0)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    private readonly HttpClient _http;

    /// <summary>Creates a client with an injected <see cref="HttpClient"/> (used in tests).</summary>
    public AiClient(HttpClient http) => _http = http ?? throw new ArgumentNullException(nameof(http));

    /// <summary>Creates a client backed by a default <see cref="HttpClient"/>.</summary>
    public AiClient() : this(new HttpClient()) { }

    /// <inheritdoc />
    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        string query,
        AiEndpoint endpoint,
        IReadOnlyList<AiAttachment>? attachments = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var url = endpoint.BaseUrl.TrimEnd('/') + "/chat/completions";

        using var request = new HttpRequestMessage(HttpMethod.Post, url);
        request.Headers.UserAgent.ParseAdd(UserAgent);
        SetAuth(request, endpoint.ApiKey);

        var messages = new List<object>();
        if (!string.IsNullOrEmpty(endpoint.SystemPrompt))
            messages.Add(new { role = "system", content = endpoint.SystemPrompt });

        // When attachments are present the content field becomes a multimodal parts
        // array (OpenAI vision shape). When there are no attachments the content is
        // kept as a plain string so the serialized body is byte-identical to requests
        // made before multimodal support was added.
        if (attachments is { Count: > 0 })
        {
            var parts = new List<object>();
            parts.Add(new { type = "text", text = query });
            foreach (var attachment in attachments)
                parts.Add(attachment.ToContentPart());
            messages.Add(new { role = "user", content = (object)parts });
        }
        else
        {
            messages.Add(new { role = "user", content = query });
        }

        var bodyJson = JsonSerializer.Serialize(new
        {
            model = endpoint.Model,
            messages,
            stream = true,
        });
        request.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        HttpResponseMessage? response = null;
        string? sendError = null;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct)
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
                yield break;
            sendError = ex.Message;
        }

        if (sendError is not null)
        {
            yield return AiStreamEvent.ForError(sendError);
            yield break;
        }

        using (response!)
        {
            if (!response!.IsSuccessStatusCode)
            {
                string detail = await ReadErrorBodyAsync(response, ct).ConfigureAwait(false);
                var message = detail.Length > 0
                    ? $"HTTP {(int)response.StatusCode} {response.ReasonPhrase?.TrimEnd()}: {detail}"
                    : $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd();
                yield return AiStreamEvent.ForError(message);
                yield break;
            }

            var state = new SseParser.ParseState();
            var sawDone = false;

            await foreach (var ev in ReadEventsAsync(response, state, ct).ConfigureAwait(false))
            {
                if (ev.Kind == AiStreamEventKind.Done)
                    sawDone = true;
                yield return ev;
                if (ev.Kind == AiStreamEventKind.Done || ev.Kind == AiStreamEventKind.Error)
                    yield break;
            }

            if (!sawDone)
                yield return AiStreamEvent.Done();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListModelsAsync(AiEndpoint endpoint, CancellationToken ct = default)
    {
        var url = endpoint.BaseUrl.TrimEnd('/') + "/models";
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.ParseAdd(UserAgent);
            SetAuth(request, endpoint.ApiKey);

            using var response = await _http.SendAsync(request, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return Array.Empty<string>();

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("data", out var data))
                return Array.Empty<string>();

            var ids = new List<string>();
            foreach (var item in data.EnumerateArray())
            {
                if (item.TryGetProperty("id", out var idProp))
                {
                    var id = idProp.GetString();
                    if (!string.IsNullOrEmpty(id))
                        ids.Add(id);
                }
            }
            return ids;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>
    /// Reads the body of a non-success response so the provider's actual error (unknown model,
    /// unsupported parameter, gateway/upstream message, …) is surfaced instead of a bare status
    /// code — the difference between "HTTP 500" and "HTTP 500: model 'x' does not exist". OpenAI
    /// -compatible APIs return a <c>{ "error": { "message": ... } }</c> envelope, so we extract
    /// that message when present and fall back to the raw body otherwise (HTML/plain error pages).
    /// Never throws — a diagnostic read must not mask the original failure — and truncates so the
    /// inline error stays readable.
    /// </summary>
    private static async Task<string> ReadErrorBodyAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string body;
        try
        {
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            return string.Empty;
        }

        body = body.Trim();
        if (body.Length == 0)
            return string.Empty;

        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object &&
                doc.RootElement.TryGetProperty("error", out var err))
            {
                string? msg = err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m)
                    ? m.GetString()
                    : err.GetString();
                if (!string.IsNullOrWhiteSpace(msg))
                    body = msg!.Trim();
            }
        }
        catch (JsonException)
        {
            // Not JSON (e.g. an HTML 500 page or plain text) — keep the raw body.
        }

        const int max = 500;
        if (body.Length > max)
            body = body[..max] + "…";
        return body;
    }

    /// <summary>
    /// Reads the response body line-by-line, driving the incremental <see cref="SseParser"/>
    /// so citation indexing/dedupe is preserved. Yields a single Error event on read failure.
    /// </summary>
    private static async IAsyncEnumerable<AiStreamEvent> ReadEventsAsync(
        HttpResponseMessage response,
        SseParser.ParseState state,
        [EnumeratorCancellation] CancellationToken ct)
    {
        StreamReader? reader = null;
        string? openError = null;
        try
        {
            var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            reader = new StreamReader(stream, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            if (ct.IsCancellationRequested)
                yield break;
            openError = ex.Message;
        }

        if (openError is not null)
        {
            yield return AiStreamEvent.ForError(openError);
            yield break;
        }

        using (reader!)
        {
            while (true)
            {
                string? line = null;
                string? readError = null;
                try
                {
                    line = await reader!.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    if (ct.IsCancellationRequested)
                        yield break;
                    readError = ex.Message;
                }

                if (readError is not null)
                {
                    yield return AiStreamEvent.ForError(readError);
                    yield break;
                }

                if (line is null)
                    yield break;

                foreach (var ev in SseParser.ParseLine(line, state))
                {
                    yield return ev;
                    if (ev.Kind == AiStreamEventKind.Done)
                        yield break;
                }
            }
        }
    }
}
