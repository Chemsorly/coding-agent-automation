using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Pipeline lifecycle callbacks for state transitions, output, and side effects.
/// Implemented by the hosting layer (orchestrator service or agent worker).
/// Consolidates the 7+ callback delegates previously scattered across context objects.
/// </summary>
/// <remarks>
/// <para>
/// <b>Callback Delegation Pattern:</b> Pipeline steps invoke methods on this interface to
/// communicate side effects (state transitions, output, label changes, PR creation) back to
/// the hosting layer without depending on its concrete type. The agent worker provides the
/// implementation via <c>AgentCallbacks</c> (in <c>LocalPipelineExecutor</c>).
/// </para>
/// <para>
/// This decouples pipeline step logic from the execution environment — the same steps run
/// identically whether orchestrated server-side or executed locally by an agent process.
/// Each implementation delegates to its host's internal services (e.g., lifecycle service,
/// SignalR hub, or issue provider) without exposing those dependencies to the steps.
/// </para>
/// </remarks>
public interface IPipelineCallbacks
{
    /// <summary>Transitions the pipeline run to a new step.</summary>
    void TransitionTo(PipelineStep step);

    /// <summary>Emits an output line for real-time display.</summary>
    void EmitOutputLine(string line);

    /// <summary>Notifies the UI that state has changed (triggers re-render).</summary>
    void NotifyChange();

    /// <summary>Adds a completed run to the history store.</summary>
    // TODO: Add CancellationToken parameter to allow callers to propagate cancellation
    Task AddRunToHistoryAsync(PipelineRun run);

    /// <summary>Updates file change statistics (lines added/removed, file count).</summary>
    Task UpdateFileChangeStats(PipelineRun run);

    /// <summary>Swaps the agent label on the issue (removes all agent labels, adds the new one).</summary>
    Task SwapAgentLabel(IssueIdentifier issueIdentifier, string label, CancellationToken ct);

    /// <summary>Removes all agent labels from the issue.</summary>
    Task RemoveAllAgentLabels(IssueIdentifier issueIdentifier, CancellationToken ct);

    /// <summary>Creates a pull request for the completed pipeline run.</summary>
    Task CreatePullRequest(PipelineRun run, bool isDraft, CancellationToken ct);

    /// <summary>
    /// Creates a draft pull request if one does not already exist for this run.
    /// Called after the first push, before polling external CI, so that CI results
    /// (e.g., coverage comments) can be associated with the PR.
    /// No-op when <see cref="PipelineRun.LinkedPullRequest"/> is already set (rework flow)
    /// or when <see cref="PipelineRun.PullRequestUrl"/> is already populated.
    /// </summary>
    Task CreateDraftPrIfNotExists(PipelineRun run, CancellationToken ct);

    /// <summary>
    /// Finalizes an existing draft pull request: updates the body with quality gate results
    /// and marks it ready for review (or leaves it as draft if quality gates failed).
    /// </summary>
    Task FinalizePullRequest(PipelineRun run, bool isDraft, CancellationToken ct);

    /// <summary>Reports brain sync result immediately after the brain sync step completes.</summary>
    Task ReportBrainSyncResult(bool contextLoaded, int knowledgeFileCount);

    /// <summary>
    /// Called after a passing post-PR CI retry, which force-pushed, to run the quality-gate configuration guard again.
    /// Default is a no-op. Overridden on the agent path.
    /// </summary>
    Task RecheckGateConfig(PipelineRun run, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Called after a passing post-PR CI retry to rewrite the brain inbox with the final outcome.
    /// Default is a no-op (spec 054 D21). Overridden on the agent path.
    /// </summary>
    Task RewriteBrainInbox(PipelineRun run, CancellationToken ct) => Task.CompletedTask;

    /// <summary>
    /// Called after every quality gate evaluation (first gates, each fix round, final gates after cleanup) so the
    /// host can report it. Default is a no-op. Overridden on the agent path, which sends it to the API.
    /// </summary>
    void ReportQualityGateResult(QualityGateReport report) { }
}
