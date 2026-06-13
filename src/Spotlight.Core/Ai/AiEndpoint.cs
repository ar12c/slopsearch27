namespace Spotlight.Core.Ai;

/// <summary>Connection details for an OpenAI-compatible Chat Completions endpoint.</summary>
/// <param name="BaseUrl">API base, e.g. <c>https://api.openai.com/v1</c> (no trailing slash required).</param>
/// <param name="Model">Model id, e.g. a web-search-capable chat model.</param>
/// <param name="ApiKey">Bearer token. Held in memory only; encrypted at rest by the Shell.</param>
public sealed record AiEndpoint(string BaseUrl, string Model, string ApiKey);
