using System.Buffers;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

using Spotlight.Core.Abstractions;

namespace Spotlight.Core.Ai;

/// <summary>
/// OpenAI-compatible Chat Completions client. Issues a streaming
/// <c>/chat/completions</c> request with web search enabled and turns the SSE
/// response body into <see cref="AiStreamEvent"/>s via <see cref="OpenAiSseParser"/>.
/// All failures are surfaced as <see cref="AiStreamEvent.Error"/> rather than thrown,
/// except cancellation which propagates as <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class AiService : IAiService
{
    private readonly IAiConfig _config;
    private readonly HttpClient _httpClient;

    public AiService(IAiConfig config, HttpClient? httpClient = null)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _httpClient = httpClient ?? new HttpClient();
    }

    public async IAsyncEnumerable<AiStreamEvent> AskAsync(
        string question,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(_config.ApiKey))
        {
            yield return new AiStreamEvent.Error("No API key configured. Open Settings to add one.");
            yield break;
        }

        var baseUrl = (_config.BaseUrl ?? string.Empty).TrimEnd('/');
        var requestUri = baseUrl + "/chat/completions";

        var bodyJson = BuildRequestBody(question);

        // HTTP send + error-status check live in a try/catch that only records a
        // local error string and the success stream — no yield inside the catch.
        HttpResponseMessage? response = null;
        Stream? bodyStream = null;
        string? error = null;

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, requestUri)
            {
                Content = new StringContent(bodyJson, Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _config.ApiKey);

            response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                var status = (int)response.StatusCode;
                var reason = response.ReasonPhrase ?? string.Empty;
                var bodySnippet = await ReadErrorSnippetAsync(response, cancellationToken).ConfigureAwait(false);
                error = $"AI request failed: {status} {reason}. {bodySnippet}";
            }
            else
            {
                bodyStream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            response?.Dispose();
            throw;
        }
        catch (Exception ex)
        {
            response?.Dispose();
            error = "AI request error: " + ex.Message;
        }

        if (error is not null)
        {
            yield return new AiStreamEvent.Error(error);
            yield break;
        }

        // Stream the body outside any catch; parsing/yield happens cleanly.
        using (response)
        using (bodyStream)
        {
            await foreach (var evt in OpenAiSseParser
                .ParseAsync(ReadLines(bodyStream!, cancellationToken), cancellationToken)
                .ConfigureAwait(false))
            {
                yield return evt;
            }
        }
    }

    private string BuildRequestBody(string question)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("model", _config.Model);
            writer.WriteBoolean("stream", true);

            writer.WritePropertyName("web_search_options");
            writer.WriteStartObject();
            writer.WriteEndObject();

            writer.WritePropertyName("messages");
            writer.WriteStartArray();
            writer.WriteStartObject();
            writer.WriteString("role", "user");
            writer.WriteString("content", question);
            writer.WriteEndObject();
            writer.WriteEndArray();

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static async Task<string> ReadErrorSnippetAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            body = body.Trim();
            const int max = 300;
            return body.Length > max ? body.Substring(0, max) : body;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Read the response body line by line as an async sequence, suitable for
    /// feeding into <see cref="OpenAiSseParser.ParseAsync"/>.
    /// </summary>
    private static async IAsyncEnumerable<string> ReadLines(
        Stream stream,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
            if (line is null)
                yield break;
            yield return line;
        }
    }
}
