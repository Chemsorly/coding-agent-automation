using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Unified lifecycle manager for dispatched pipeline runs. Coordinates all state transitions
/// across the in-memory dictionary, database WorkItem rows, agent registry, label state,
/// history persistence, and issue deduplication tracking.
///
/// Every caller that terminates a run (ReconciliationService, AgentHub.ReportJobCompleted,
/// CancelJob, RevertFailedDistribution) MUST use this interface rather than individually
/// calling RemoveRun + TransitionWorkItem + SwapLabel + etc.
/// </summary>
public interface IRunLifecycleManager
{
    /// <summary>
    /// Atomically terminates a run as Failed. Performs in order:
    /// 1. Marks the PipelineRun as Failed (sets FailureReason, CompletedAt, CurrentStep)
    /// 2. Removes from in-memory active runs (OrchestratorRunService)
    /// 3. Transitions the DB WorkItem to Failed
    /// 4. Persists to run history
    /// 5. Marks issue as complete in dedup tracker
    /// 6. Clears agent state (ActiveJobId, OrphanRestoredAt) and transitions to Idle
    /// 7. Swaps label to agent:state:error
    ///
    /// Returns the removed PipelineRun, or null if the run wasn't found (already processed).
    /// Thread-safe: uses RemoveRun as atomic claim to prevent double-processing.
    /// </summary>
    Task<PipelineRun?> FailRunAsync(RunId runId, string failureReason, FailureReason? failureReasonEnum = null, CancellationToken ct = default);

    /// <summary>
    /// Atomically terminates a run as Failed with a pre-resolved terminal label.
    /// Identical to <see cref="FailRunAsync(RunId,string,FailureReason?,CancellationToken)"/> except
    /// that <paramref name="resolvedFinalLabel"/> is assigned to <c>run.FinalLabel</c> before the
    /// label computation step, overriding the default <c>agent:state:error</c> fallback.
    ///
    /// <para>
    /// Only <see cref="AgentLabels.NeedsRefinement"/> is a valid value for <paramref name="resolvedFinalLabel"/>
    /// on the HTTP <c>Failed</c> path. The caller is responsible for validating the allowlist before
    /// calling this overload; passing <c>null</c> is equivalent to calling the standard overload.
    /// </para>
    ///
    /// Do NOT add an optional parameter to the existing overload instead of this method —
    /// the existing signature already carries one optional parameter (<c>failureReasonEnum</c>)
    /// and adding a second would break Moq expression-tree setups (CS0854) in test projects.
    /// </summary>
    // NOTE: [WARNING] This overload itself carries one optional parameter (failureReasonEnum = null),
    // which creates the same CS0854 hazard it was introduced to avoid. Any test that sets up
    // FailRunWithLabelAsync using a Moq Setup expression that omits failureReasonEnum will trigger
    // CS0854. Existing tests in PostStatusIdempotencyTests.cs and WorkItemStatusTransitionServiceTests.cs
    // avoid this by passing It.IsAny<FailureReason?>() explicitly, but future callers should do the same.
    // Consider converting the optional parameter to a parameter object (e.g., FailRunOptions) in a
    // future cleanup to eliminate the hazard at the interface boundary. See review finding [WARNING] #1.
    Task<PipelineRun?> FailRunWithLabelAsync(RunId runId, string failureReason, string? resolvedFinalLabel, FailureReason? failureReasonEnum = null, IReadOnlyList<string>? podLogTail = null, CancellationToken ct = default);

    /// <summary>
    /// Spec 056 DD11 step 3: ends a run whose credential could not be used, after the caller ended its work item (Failed,
    /// <c>ProviderUnavailable</c>) and before it queues the work again: removes the in-memory run, marks the issue
    /// recently completed, clears the agent's state, writes the history row (only when the run is still known), puts the
    /// issue's queue label back instead of <c>agent:state:error</c> (none for consolidation) and deletes the Job. The steps that
    /// need only <paramref name="target"/> run without the in-memory run.
    /// </summary>
    Task<PipelineRun?> RequeueRunAsync(RunId runId, string reason, RequeueTarget target, CancellationToken ct);

    /// <summary>
    /// 1. Removes from in-memory active runs
    /// 2. Transitions the DB WorkItem to the given terminal status
    /// 3. Persists to run history
    /// 4. Marks issue as complete in dedup tracker
    ///
    /// Does NOT clear agent state or swap labels (caller handles those for completion,
    /// since the final label depends on business logic in ReportJobCompleted).
    /// Returns the removed PipelineRun, or null if another path terminated the run first: the run was
    /// not found, or the WorkItem already had a different terminal status. In the second case the run
    /// is still removed, and its history and label follow the WorkItem's status.
    /// </summary>
    Task<PipelineRun?> CompleteRunAsync(RunId runId, WorkItemStatus terminalStatus,
        string? errorMessage = null, FailureReason? failureReason = null, CancellationToken ct = default);

    /// <summary>
    /// Atomically cancels a run. Performs in order:
    /// 1. Marks the PipelineRun as Cancelled (sets FailureReason if provided, CompletedAt, CurrentStep)
    /// 2. Removes from in-memory active runs
    /// 3. Transitions the DB WorkItem to Cancelled
    /// 4. Persists to run history
    /// 5. Marks issue as complete in dedup tracker
    /// 6. Clears agent state and transitions to Idle
    /// 7. Swaps label to agent:state:cancelled
    ///
    /// Returns the removed PipelineRun, or null if not found.
    /// </summary>
    Task<PipelineRun?> CancelRunAsync(RunId runId, string? failureReason = null, CancellationToken ct = default);

    /// <summary>
    /// Ends a run that never started, after the caller moved its work item from Pending to Cancelled: removes it from
    /// the active runs and writes the history row as cancelled with <paramref name="reason"/>. Unlike
    /// <see cref="CancelRunAsync"/> it writes no label: a person took the queue label off on purpose, and
    /// <c>agent:state:cancelled</c> would keep conflict rework away from the issue. There is no agent and no Job to clean up.
    /// Returns the removed run, or null when it is not known.
    /// </summary>
    Task<PipelineRun?> CancelQueuedRunAsync(RunId runId, string reason, CancellationToken ct);

    /// <summary>
    /// Signals that an agent has accepted a run. Performs in order:
    /// 1. Sets AgentId on the in-memory PipelineRun
    /// 2. Sets ActiveJobId on the agent registry entry and transitions to Busy
    /// 3. Swaps label to agent:state:in-progress (best-effort)
    ///
    /// Called on every path that hands a run to an agent, so that label swap timing stays
    /// consistent: labels only change when an agent actually starts working on the issue.
    /// </summary>
    Task AgentAcceptedRunAsync(RunId runId, AgentId agentId, IssueIdentifier issueIdentifier,
        ProviderConfigId issueProviderConfigId, ProviderConfigId repoProviderConfigId,
        PipelineRunType runType, CancellationToken ct);

    /// <summary>
    /// Transitions a WorkItem to Failed in the database without touching in-memory state.
    /// Used when the in-memory run was already removed by other means (e.g., RevertFailedDistribution)
    /// but the DB row is still in a non-terminal state.
    /// No-op when WorkItemFallbackTransitionService is not registered.
    /// </summary>
    Task TransitionWorkItemToFailedAsync(RunId runId,
        string? errorMessage = null, FailureReason? failureReason = null, CancellationToken ct = default);
}

/// <summary>Spec 056 DD11: what a requeue needs of the ended work item when its in-memory run is gone.</summary>
/// <param name="RunType">The run type (gives the queue label).</param>
/// <param name="IssueIdentifier">The issue (a review's pull request).</param>
/// <param name="IssueProviderConfigId">The issue provider.</param>
/// <param name="RepoProviderConfigId">The repository provider (a review's labels live there).</param>
/// <param name="AgentId">The agent that ran it (its state is cleared).</param>
/// <param name="IsEpicCheck">The triage is an epic check (gives the queue label).</param>
public sealed record RequeueTarget(
    PipelineRunType RunType,
    string IssueIdentifier,
    string IssueProviderConfigId,
    string? RepoProviderConfigId,
    string? AgentId,
    bool RestoreQueueLabel = true,
    bool IsEpicCheck = false);
