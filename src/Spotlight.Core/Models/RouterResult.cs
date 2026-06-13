namespace Spotlight.Core.Models;

/// <summary>What the router decided to do with a query.</summary>
public enum QueryAction
{
    /// <summary>Send the query to the OpenAI-compatible Ask-AI engine.</summary>
    AskAi,

    // Reserved for later milestones (app indexing/launching is out of scope for v1):
    // LaunchApp,
    // ShowAppResults,
}

/// <summary>The router's decision for a given query.</summary>
public sealed record RouterResult(QueryAction Action, string Query);
