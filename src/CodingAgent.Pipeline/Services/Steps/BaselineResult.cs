namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Result of the workspace baseline: whether it is healthy and, when it failed, the report detail
/// lines that should be given to the coding agent.
/// </summary>
public sealed record BaselineResult(bool? Healthy, IReadOnlyList<string> FailureDetails);
