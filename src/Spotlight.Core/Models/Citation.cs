namespace Spotlight.Core.Models;

/// <summary>A web-search source cited by an AI answer.</summary>
/// <param name="Index">1-based citation number as shown in the UI.</param>
/// <param name="Title">Human-readable source title.</param>
/// <param name="Url">Absolute source URL.</param>
public sealed record Citation(int Index, string Title, string Url);
