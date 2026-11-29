using CodingAgent.Pipeline.Models;

namespace CodingAgent.Orchestration.Dispatch;

/// <summary>
/// Spec 058 DD4: the result of one model-fetch Job. On failure <see cref="Error"/> is the reason to show and
/// <see cref="Reason"/> one of <see cref="ModelFetchReasons"/>; both are null on success.
/// </summary>
/// <param name="Models">The models the tool reported; empty on failure.</param>
/// <param name="Error">The reason of a failure, for the UI; null on success.</param>
/// <param name="Reason">The metric reason of a failure (req 8.1); null on success.</param>
/// <param name="JobName">The model-fetch Job's name; null when no Job was built.</param>
public sealed record ModelFetchOutcome(IReadOnlyList<AgentModelInfo> Models, string? Error, string? Reason, string? JobName)
{
    /// <summary>A failure with <paramref name="reason"/>.</summary>
    public static ModelFetchOutcome Failed(string reason, string error, string? jobName = null) => new([], error, reason, jobName);
}

/// <summary>Spec 058 req 8.1: the <c>reason</c> tag values of a failed model list update.</summary>
public static class ModelFetchReasons
{
    public const string NoTemplate = "no_template";
    public const string NoCredentialPvc = "no_credential_pvc";
    public const string StartLock = "start_lock";
    public const string JobFailed = "job_failed";
    public const string NotScheduled = "not_scheduled";
    public const string NotConnected = "not_connected";
    public const string NoAnswer = "no_answer";
    public const string ToolError = "tool_error";
    public const string NoModels = "no_models";
    public const string Cancelled = "cancelled";
}
