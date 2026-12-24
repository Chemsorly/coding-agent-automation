using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Mcp;

// What the tools answer. Every field is chosen here, so a new field of a run, work item or credential never reaches an MCP
// client by itself. Provider configuration IDs and brain review detail are left out on purpose.

/// <summary>A project the caller can read.</summary>
internal sealed record McpProject(string Id, string Name);

/// <summary>One run in a list.</summary>
internal sealed record McpRun(
    string RunId, string Issue, string IssueTitle, string? IssueUrl, string? PullRequestUrl, string? Project,
    PipelineRunType Type, PipelineStep Step, RunOutcome? Outcome, FailureReason? FailureCategory,
    DateTimeOffset StartedAt, DateTimeOffset? CompletedAt)
{
    public static McpRun From(PipelineRunSummary run) => new(
        run.RunId, run.IssueIdentifier, run.IssueTitle, run.IssueUrl, run.PullRequestUrl ?? run.ReviewPrUrl, run.ProjectName,
        run.RunType, run.FinalStep, run.Outcome, run.FailureCategory, run.StartedAtOffset, run.CompletedAtOffset);
}

/// <param name="HasMore">Older runs match too; ask with a narrower filter.</param>
internal sealed record McpRunList(IReadOnlyList<McpRun> Runs, bool HasMore);

/// <summary>One run in full, without settings and brain review detail.</summary>
internal sealed record McpRunDetail(
    McpRun Run,
    string? FailureReason,
    McpDiagnosis? Diagnosis,
    IReadOnlyList<GateOutcome>? QualityGates,
    McpAgent Agent,
    McpUsage Usage,
    McpChange Change,
    McpReview? Review,
    IReadOnlyList<string> Output,
    IReadOnlyList<string> PodLog);

/// <summary>The rule-based diagnosis of a failed run, the same as on the run page.</summary>
internal sealed record McpDiagnosis(
    RunDiagnosisVerdict Verdict, string Title, string Explanation, string NextStep, IReadOnlyList<string> Evidence)
{
    public static McpDiagnosis? From(RunDiagnosis? d) =>
        d is null ? null : new(d.Verdict, d.Title, d.Explanation, d.NextStep, d.Evidence);
}

internal sealed record McpAgent(string? Profile, string? Model, string? Effort, string? Fallback);

/// <param name="CostUsd">Null when the provider reports no cost.</param>
internal sealed record McpUsage(long TotalTokens, decimal? CostUsd);

/// <param name="Retries">How often the run went back to the agent after a failed quality gate.</param>
internal sealed record McpChange(string? Branch, int? FilesChanged, int? LinesAdded, int? LinesRemoved, int Retries);

/// <summary>What the code review of the run found.</summary>
internal sealed record McpReview(IReadOnlyList<string> Reviewers, int Critical, int Warnings, int Suggestions);

/// <summary>A queued item and why it still waits.</summary>
internal sealed record McpWaitingItem(
    string Issue, string? IssueTitle, WorkItemTaskType Type, string? Project, DateTimeOffset QueuedAt, int Priority,
    string? WaitsFor, DateTimeOffset? HeldSince)
{
    public static McpWaitingItem From(PendingWorkItemDto item) => new(
        item.IssueIdentifier, item.IssueTitle, item.TaskType, item.ProjectName, item.CreatedAt, item.PriorityWeight,
        item.HoldText, item.HeldAt);
}

/// <summary>A dispatched or running item. Its run ID works with <c>get_run</c>.</summary>
internal sealed record McpActiveItem(
    string RunId, string Issue, string? IssueTitle, string? IssueUrl, WorkItemStatus Status, PipelineStep? Step,
    DateTimeOffset? DispatchedAt)
{
    public static McpActiveItem From(ActiveWorkItemDto item) => new(
        item.Id.ToString(), item.IssueIdentifier, item.IssueTitle, item.IssueUrl, item.Status, item.CurrentStep, item.DispatchedAt);
}

/// <param name="Waiting">In dispatch order.</param>
/// <param name="MoreWaiting">More items wait than the answer lists.</param>
internal sealed record McpQueue(IReadOnlyList<McpActiveItem> Active, IReadOnlyList<McpWaitingItem> Waiting, bool MoreWaiting);

/// <summary>The loop that picks up labelled issues.</summary>
internal sealed record McpLoop(
    bool Running, bool TurnedOn, bool PausedAfterFailures, string? Message, string? LastPollError, DateTimeOffset? ReportedAt);

/// <summary>An agent credential that is paused, so work that needs it waits.</summary>
internal sealed record McpPausedCredential(string Name, string? Reason, DateTimeOffset? Since, DateTimeOffset? Until, int WaitingItems);

internal sealed record McpStatus(McpLoop Loop, IReadOnlyList<McpPausedCredential> PausedCredentials, IReadOnlyList<McpProject> Projects);
