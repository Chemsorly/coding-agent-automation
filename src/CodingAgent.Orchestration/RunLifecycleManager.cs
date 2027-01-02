using CodingAgent.Contracts;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Notifications;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration;

/// <summary>
/// Default implementation of <see cref="IRunLifecycleManager"/>.
/// Coordinates terminal state transitions across all stores:
/// - In-memory (OrchestratorRunService)
/// - Database (WorkItemFallbackTransitionService / WorkItemTransitionService) — null in test environments
/// - Agent registry (IAgentRegistryService)
/// - Labels (ILabelService)
/// - History (IPipelineRunHistoryService)
/// </summary>
public sealed class RunLifecycleManager : IRunLifecycleManager
{
    private readonly IOrchestratorRunService _runService;
    private readonly IWorkItemFallbackTransitionService? _workItemFallbackTransition;
    private readonly IPipelineRunHistoryService _historyService;
    private readonly IAgentRegistryService _registry;
    private readonly ILabelService _labelService;
    private readonly ILogger _logger;
    private readonly IJobCleanupStrategy? _jobCleanup;
    private readonly INotificationPublisher? _notifications;

    public RunLifecycleManager(
        RunLifecycleManagerDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(deps.RunService);
        ArgumentNullException.ThrowIfNull(deps.HistoryService);
        ArgumentNullException.ThrowIfNull(deps.Registry);
        ArgumentNullException.ThrowIfNull(deps.LabelService);
        ArgumentNullException.ThrowIfNull(deps.Logger);

        _runService = deps.RunService;
        _workItemFallbackTransition = deps.WorkItemFallbackTransition;
        _historyService = deps.HistoryService;
        _registry = deps.Registry;
        _labelService = deps.LabelService;
        _logger = deps.Logger;
        _jobCleanup = deps.JobCleanup;
        _notifications = deps.Notifications;
    }

    /// <inheritdoc />
    public async Task<PipelineRun?> FailRunAsync(RunId runId, string failureReason, FailureReason? failureReasonEnum = null, CancellationToken ct = default)
    {
        return await FailRunCoreAsync(runId, failureReason, resolvedFinalLabel: null, failureReasonEnum: failureReasonEnum, ct: ct);
    }

    /// <inheritdoc />
    public async Task<PipelineRun?> FailRunWithLabelAsync(RunId runId, string failureReason, string? resolvedFinalLabel, FailureReason? failureReasonEnum = null, IReadOnlyList<string>? podLogTail = null, CancellationToken ct = default)
    {
        return await FailRunCoreAsync(runId, failureReason, resolvedFinalLabel, failureReasonEnum, podLogTail, ct);
    }

    private async Task<PipelineRun?> FailRunCoreAsync(RunId runId, string failureReason, string? resolvedFinalLabel, FailureReason? failureReasonEnum, IReadOnlyList<string>? podLogTail = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId.Value);

        // Atomic claim: RemoveRun returns null if another thread already processed this run
        var run = _runService.RemoveRun(runId);
        if (run is null)
        {
            _logger.Debug("FailRunAsync: run {RunId} not found (already processed)", runId);
            return null;
        }

        // Record recently-completed so OrphanedLabelRecoveryService won't race with us
        _runService.MarkRecentlyCompleted(run.IssueIdentifier, run.IssueProviderConfigId);

        // 1. Mark the run as failed
        run.FailureReason = failureReason;
        if (failureReasonEnum is not null)
            run.FailureCategory = failureReasonEnum;
        if (podLogTail is { Count: > 0 })
            run.PodLogTail = podLogTail;
        run.MarkCompleted();
        if (!run.CurrentStep.IsTerminal()) run.StoppedAtStep = run.CurrentStep;
        run.CurrentStep = PipelineStep.Failed;

        // 2. Transition WorkItem in DB (no-op when WorkItemFallbackTransitionService is not registered)
        await TransitionWorkItemAsync(runId, WorkItemStatus.Failed, ct, failureReason, failureReasonEnum);

        // NOTE: [WARNING] ClearAgentState is called here (before history-persist), which deviates from the
        //       originally documented ordering (history → ClearAgentState → label-swap). This is structurally
        //       safe because ClearAgentStateAsync only mutates the agent registry entry and does not affect
        //       run.AgentId, so history-persist is unaffected. However, it means ClearAgentState is outside the
        //       "single canonical place" in RunTerminalCleanupAsync. Consider moving it inside
        //       RunTerminalCleanupAsync (parameterised) to restore the documented ordering.
        // 3. Clear agent state
        await ClearAgentStateAsync(run.AgentId);

        // 4. Apply the pre-resolved label from the HTTP path (if provided), then compute target label.
        //    resolvedFinalLabel is set by WorkItemStatusTransitionService when the HTTP POST payload
        //    carries agent:state:needs-refinement; it is null for all other callers (timeouts, reconciliation,
        //    operator cancel). When non-null, it overrides the default agent:state:error fallback.
        if (CompletionOutcomeResolver.IsApplicableFinalLabel(resolvedFinalLabel))
            run.FinalLabel = resolvedFinalLabel;

        // 5. Compute the target label — skip for consolidation runs (they have no issue label),
        //    respect pipeline-determined FinalLabel, fall back to agent:state:error.
        string? errorLabel = null;
        if (!run.IsConsolidation())
        {
            // ResolveAgentLabel(Failed, _) always returns a non-null value (either FinalLabel or
            // AgentLabels.Error), so the ?? fallback is purely defensive.
            // Note: run.FinalLabel may have been set above (from resolvedFinalLabel) or earlier by
            // AgentPhaseExecutor. ResolveAgentLabel re-validates it against the swap-target
            // allow-list (agent:generated is rejected), which is intentional — the double-check is
            // harmless and guards against concurrent mutations.
            errorLabel = CompletionOutcomeResolver.ResolveAgentLabel(WorkItemStatus.Failed, run.FinalLabel)
                ?? AgentLabels.Error;
        }

        // 6. Shared terminal cleanup: history-persist → label-swap
        await RunTerminalCleanupAsync(run, errorLabel, ct);

        // 7. Delete K8s Job to prevent pod retries consuming backoffLimit (mirrors CancelRunAsync step 6).
        // Best-effort: if the Job is already gone or K8s is unavailable, the warning is logged by KubernetesJobCleanup.
        if (_jobCleanup is not null)
            await _jobCleanup.TryDeleteJobForRunAsync(runId, ct);

        _logger.Information(
            "RunLifecycleManager.FailRunAsync: run {RunId} terminal (status=Failed, issue={IssueIdentifier}, step={Step}, highWater={HighWater}, reason={Reason}, agent={AgentId})",
            runId, run.IssueIdentifier, run.CurrentStep, run.HighWaterMark, LogSanitizer.SanitizeForLog(failureReason), LogSanitizer.SanitizeForLog(run.AgentId ?? "none"));

        return run;
    }

    /// <inheritdoc />
    public async Task<PipelineRun?> RequeueRunAsync(RunId runId, string reason, RequeueTarget target, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId.Value);
        ArgumentNullException.ThrowIfNull(target);

        var run = _runService.RemoveRun(runId);
        _runService.MarkRecentlyCompleted(
            run?.IssueIdentifier ?? new IssueIdentifier(target.IssueIdentifier),
            run?.IssueProviderConfigId ?? target.IssueProviderConfigId);
        await ClearAgentStateAsync(run?.AgentId ?? target.AgentId);

        if (run is not null)
        {
            run.FailureReason = reason;
            run.FailureCategory = FailureReason.ProviderUnavailable;
            run.MarkCompleted();
            run.CurrentStep = PipelineStep.Failed;
            try
            {
                await _historyService.AddRunToHistoryAsync(run, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Error(ex, "RequeueRunAsync: failed to persist run {RunId} to history", runId);
            }
        }
        else
        {
            _logger.Warning("RequeueRunAsync: run {RunId} is no longer in memory; no history row is written", runId);
        }

        if (target.RestoreQueueLabel)
            await RestoreQueueLabelAsync(run, target, ct);

        if (_jobCleanup is not null)
            await _jobCleanup.TryDeleteJobForRunAsync(runId, ct);

        _logger.Information(
            "RunLifecycleManager.RequeueRunAsync: run {RunId} ended for a requeue (issue {IssueIdentifier}, reason {Reason})",
            runId, LogSanitizer.SanitizeForLog(target.IssueIdentifier), LogSanitizer.SanitizeForLog(reason));
        return run;
    }

    /// <summary>The issue goes back to its queue (spec 056 req 6.3), never to agent:state:error; consolidation has no label.</summary>
    private async Task RestoreQueueLabelAsync(PipelineRun? run, RequeueTarget target, CancellationToken ct)
    {
        const string caller = "RunLifecycleManager.RequeueRunAsync";
        if (QueueLabels.For(run?.RunType ?? target.RunType) is not { } queueLabel)
            return;
        if (run is not null)
        {
            await _labelService.TrySwapLabelAsync(run, queueLabel, _logger, caller, ct);
            return;
        }
        var onPullRequest = target.RunType.IsPullRequestRun();
        await _labelService.TrySwapLabelAsync(
            new ProviderConfigId(onPullRequest ? target.RepoProviderConfigId ?? "" : target.IssueProviderConfigId),
            new IssueIdentifier(target.IssueIdentifier), queueLabel,
            onPullRequest ? LabelTargetKind.PullRequest : LabelTargetKind.Issue,
            _logger, caller, ct);
    }

    /// <inheritdoc />
    public async Task<PipelineRun?> CompleteRunAsync(RunId runId, WorkItemStatus terminalStatus,
        string? errorMessage = null, FailureReason? failureReason = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId.Value);

        var run = _runService.RemoveRun(runId);
        if (run is null)
        {
            _logger.Debug("CompleteRunAsync: run {RunId} not found (already processed)", runId);
            return null;
        }

        // Record recently-completed so OrphanedLabelRecoveryService won't race with us
        _runService.MarkRecentlyCompleted(run.IssueIdentifier, run.IssueProviderConfigId);

        // Ensure CurrentStep is terminal before persist (defense-in-depth).
        // Normal flow: JobCompletionMapper.Apply already sets terminal step via payload.FinalStep.
        // This guard catches edge cases where CurrentStep was not set (e.g., legacy heartbeat paths).
        if (!run.CurrentStep.IsTerminal())
        {
            var mapped = terminalStatus == WorkItemStatus.Succeeded
                ? PipelineStep.Completed
                : PipelineStep.Failed;
            _logger.Warning(
                "CompleteRunAsync: run {RunId} has non-terminal CurrentStep={Step}, mapping to {Mapped}",
                runId, run.CurrentStep, mapped);
            run.CurrentStep = mapped;
        }

        // Mark completion timestamp. FailRunCoreAsync and CancelRunAsync both call run.MarkCompleted()
        // before their respective RunTerminalCleanupAsync. CompleteRunAsync must do the same so that
        // PipelineRunSummary.CompletedAtOffset is non-null in history — GetStatusDisplay returns
        // "Running" when CompletedAtOffset is null, which caused the E2E consolidation success/fail
        // scenarios to show "Running" instead of "Succeeded"/"Failed" in the history table.
        // NOTE [WARNING]: For non-consolidation runs that arrive via JobCompletionMapper,
        // run.SetCompletedAt(payload.CompletedAt) is called by JobCompletionMapper.Apply before the
        // hub dispatches to RunLifecycleManager, so CompletedAtOffset will already be non-null and
        // this guard is a no-op on the normal pipeline completion path. The guard correctly preserves
        // the caller-supplied timestamp in that case. However, this contract is undocumented: a future
        // caller that reaches CompleteRunAsync with a pre-populated CompletedAtOffset expecting the
        // timestamp to be preserved will get the correct behaviour, but only because the guard skips
        // re-stamping — not because the intent is stated. Document the invariant explicitly if this
        // method is called from additional sites. (DotNetSpecialist WARNING)
        if (run.CompletedAtOffset is null)
            run.MarkCompleted();

        // 1. Transition WorkItem in DB
        var effectiveStatus = await TransitionWorkItemAsync(runId, terminalStatus, ct, errorMessage, failureReason);

        // Another path (e.g. the JobController's HTTP Failed for a timeout) moved the WorkItem to a
        // different terminal status first, but this call removed the run, so that path found no run to
        // label. The run's history and label follow the WorkItem's status, not this report.
        var otherPathWon = effectiveStatus != terminalStatus;
        if (otherPathWon)
        {
            _logger.Warning(
                "CompleteRunAsync: WorkItem {RunId} is already {Effective}, not {Requested}; the run's history and label follow the WorkItem",
                runId, effectiveStatus, terminalStatus);
            run.CurrentStep = effectiveStatus switch
            {
                WorkItemStatus.Succeeded => PipelineStep.Completed,
                WorkItemStatus.Cancelled => PipelineStep.Cancelled,
                _ => PipelineStep.Failed,
            };
            run.FinalLabel = null;
        }

        // 2. Compute the target label — skip for consolidation runs (they have no issue label).
        //    Best-effort fallback for hub crash scenario — PostCompletionBookkeepingAsync is the
        //    authoritative path but may not execute if the hub pod is killed between DB write and
        //    the hub method returning. AgentLabelOperations.SwapAsync is idempotent, so calling
        //    this here and in PostCompletionBookkeepingAsync in the happy path is safe.
        string? label = null;
        if (!run.IsConsolidation())
        {
            label = CompletionOutcomeResolver.ResolveAgentLabel(effectiveStatus, run.FinalLabel);
        }

        // 3. Shared terminal cleanup: history-persist → label-swap
        //    Note: CompleteRunAsync intentionally does NOT call ClearAgentState or K8s job cleanup.
        //    Those steps are the responsibility of FailRunAsync and CancelRunAsync only.
        await RunTerminalCleanupAsync(run, label, ct);

        _logger.Information(
            "RunLifecycleManager.CompleteRunAsync: run {RunId} terminal (status={Status}, issue={IssueIdentifier}, step={Step}, highWater={HighWater}, agent={AgentId})",
            runId, effectiveStatus, run.IssueIdentifier, run.CurrentStep, run.HighWaterMark, LogSanitizer.SanitizeForLog(run.AgentId ?? "none"));

        // null tells the caller another path won, so it does not apply this report's label again.
        return otherPathWon ? null : run;
    }

    /// <inheritdoc />
    public async Task<PipelineRun?> CancelRunAsync(RunId runId, string? failureReason = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId.Value);

        var run = _runService.RemoveRun(runId);
        if (run is null)
        {
            _logger.Debug("CancelRunAsync: run {RunId} not found (already processed)", runId);
            return null;
        }

        // Record recently-completed so OrphanedLabelRecoveryService won't race with us
        _runService.MarkRecentlyCompleted(run.IssueIdentifier, run.IssueProviderConfigId);

        // 1. Mark the run as cancelled
        if (failureReason is not null)
            run.FailureReason = failureReason;
        run.MarkCompleted();
        run.CurrentStep = PipelineStep.Cancelled;

        // 2. Transition WorkItem in DB. When another path moved it to a different terminal status first (e.g. the
        //    JobController's Failed for a timeout, which keeps agent:state:error, #3009), the run's history and label
        //    follow the WorkItem, as in CompleteRunAsync.
        var effectiveStatus = await TransitionWorkItemAsync(runId, WorkItemStatus.Cancelled, ct);
        if (effectiveStatus != WorkItemStatus.Cancelled)
        {
            _logger.Warning(
                "CancelRunAsync: WorkItem {RunId} is already {Effective}, not Cancelled; the run's history and label follow the WorkItem",
                runId, effectiveStatus);
            run.CurrentStep = effectiveStatus == WorkItemStatus.Succeeded ? PipelineStep.Completed : PipelineStep.Failed;
        }

        // NOTE: [WARNING] ClearAgentState is called here (before history-persist via
        //       RunTerminalCleanupAsync), deviating from the originally documented ordering
        //       (history → ClearAgentState → label-swap). This is safe (ClearAgentStateAsync
        //       only mutates the agent registry, not run.AgentId), but ClearAgentState is outside the
        //       shared cleanup tail. Consider moving it inside RunTerminalCleanupAsync (parameterised)
        //       to restore the documented ordering and keep all terminal steps in one place.
        // 3. Clear agent state
        await ClearAgentStateAsync(run.AgentId);

        // 4. Shared terminal cleanup: history-persist → label-swap
        //    Skip the label swap for consolidation runs (they have no issue label to swap).
        var cancelLabel = run.IsConsolidation()
            ? null
            : CompletionOutcomeResolver.ResolveAgentLabel(effectiveStatus, finalLabel: null);
        await RunTerminalCleanupAsync(run, cancelLabel, ct);

        // 5. Delete K8s Job to prevent pod retries consuming backoffLimit.
        if (_jobCleanup is not null)
            await _jobCleanup.TryDeleteJobForRunAsync(runId, ct);

        _logger.Information(
            "RunLifecycleManager.CancelRunAsync: run {RunId} terminal (status={Status}, issue={IssueIdentifier}, step={Step}, highWater={HighWater}, agent={AgentId}, reason={Reason})",
            runId, effectiveStatus, run.IssueIdentifier, run.CurrentStep, run.HighWaterMark, LogSanitizer.SanitizeForLog(run.AgentId ?? "none"), failureReason ?? "none");

        return run;
    }

    /// <inheritdoc />
    public async Task<PipelineRun?> CancelQueuedRunAsync(RunId runId, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId.Value);

        var run = _runService.RemoveRun(runId);
        if (run is null)
        {
            _logger.Debug("CancelQueuedRunAsync: run {RunId} not found (already processed)", runId);
            return null;
        }

        run.FailureReason = reason;
        run.MarkCompleted();
        run.CurrentStep = PipelineStep.Cancelled;
        await RunTerminalCleanupAsync(run, targetLabel: null, ct);

        _logger.Information(
            "RunLifecycleManager.CancelQueuedRunAsync: run {RunId} left the queue (issue={IssueIdentifier}, reason={Reason})",
            runId, run.IssueIdentifier, LogSanitizer.SanitizeForLog(reason));
        return run;
    }

    /// <inheritdoc />
    public async Task AgentAcceptedRunAsync(RunId runId, AgentId agentId, IssueIdentifier issueIdentifier,
        ProviderConfigId issueProviderConfigId, ProviderConfigId repoProviderConfigId,
        PipelineRunType runType, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId.Value);
        // NOTE: Using ThrowIfNull(agentId.Value) rather than ThrowIfNullOrEmpty(agentId.Value, nameof(agentId))
        // because ThrowIfNull on a struct field reports "Value" as the parameter name in exceptions
        // rather than "agentId". Prefer ThrowIfNullOrEmpty with nameof if this is refactored.
        ArgumentNullException.ThrowIfNull(agentId.Value);

        // 1. Set AgentId on the in-memory PipelineRun and persist
        var run = _runService.GetRun(runId);
        if (run is not null)
        {
            run.AgentId = agentId.Value;
            _runService.ReplaceRun(run);
        }
        else
        {
            _logger.Warning(
                "AgentAcceptedRunAsync: run {RunId} not found in store — AgentId {AgentId} not persisted (run may have expired or been removed by another replica)",
                runId, agentId);
        }

        // 2. Set ActiveJobId on agent + transition to Busy
        var agent = await _registry.GetByAgentIdAsync(agentId, ct);
        if (agent is not null)
        {
            await _registry.UpdateAgentFieldAsync(agentId, AgentFieldNames.ActiveJobId, runId.Value);
            _registry.TransitionStatus(agentId, AgentStatus.Busy);
        }
        else
        {
            _logger.Warning(
                "AgentAcceptedRunAsync: agent {AgentId} not found in registry — activeJobId not set, status not transitioned to Busy",
                agentId);
        }

        // 3. Swap label to agent:state:in-progress (best-effort)
        // For Review and Rework runs, use repoProviderConfigId (PR labels live on repo provider).
        // For all others, use issueProviderConfigId.
        var providerForLabel = runType.IsPullRequestRun()
            ? repoProviderConfigId
            : issueProviderConfigId;
        var targetKind = runType.IsPullRequestRun()
            ? LabelTargetKind.PullRequest
            : LabelTargetKind.Issue;
        // NOTE: [WARNING] TrySwapLabelAsync now returns Task<bool> (true = applied, false = non-fatal
        // exception swallowed). The bool is intentionally discarded here — this is fire-and-forget.
        // If diagnostics on swap failures are ever needed, capture and log the result.
        await _labelService.TrySwapLabelAsync(providerForLabel, issueIdentifier, AgentLabels.InProgress, targetKind, _logger, "RunLifecycleManager", ct);

        _logger.Information(
            "RunLifecycleManager.AgentAcceptedRunAsync: agent {AgentId} accepted run {RunId} for issue {IssueIdentifier}",
            agentId, runId, issueIdentifier);
    }

    /// <inheritdoc />
    public async Task TransitionWorkItemToFailedAsync(RunId runId,
        string? errorMessage = null, FailureReason? failureReason = null, CancellationToken ct = default)
    {
        await TransitionWorkItemAsync(runId, WorkItemStatus.Failed, ct, errorMessage, failureReason);
    }

    // ── Private helpers ─────────────────────────────────────────────────

    /// <summary>
    /// Performs the shared terminal-cleanup tail common to all three terminal paths:
    /// <list type="number">
    ///   <item>Persist run to history (try/catch — downstream cleanup always runs)</item>
    ///   <item>Swap the issue/PR label to the computed terminal label (skipped when <paramref name="targetLabel"/> is null)</item>
    ///   <item>Publish the run's notification (spec 059; never throws)</item>
    /// </list>
    /// This is the single canonical location for the history-persist → label-swap ordering that was
    /// previously duplicated across <c>FailRunAsync</c>, <c>CancelRunAsync</c>, and
    /// <c>CompleteRunAsync</c> (issue #2795).
    /// </summary>
    /// <param name="run">The terminal run.</param>
    /// <param name="targetLabel">Label to swap to, or <c>null</c> to skip the swap (consolidation runs, unrecognised status, a run that left the queue).</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task RunTerminalCleanupAsync(PipelineRun run, string? targetLabel, CancellationToken ct)
    {
        // Step 1: Persist to history — wrapped in try/catch so downstream cleanup always runs.
        try
        {
            await _historyService.AddRunToHistoryAsync(run, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Error(ex, "RunTerminalCleanupAsync: failed to persist run {RunId} to history (run data may be lost)", run.RunId);
        }

        // Step 2: Swap label — skip for consolidation runs (targetLabel null) or unrecognised status.
        if (targetLabel is not null)
        {
            // NOTE: [WARNING] TrySwapLabelAsync now returns Task<bool> (true = applied, false = non-fatal
            // exception swallowed). The bool is intentionally discarded here — this is fire-and-forget.
            // If diagnostics on swap failures are ever needed, capture and log the result.
            await _labelService.TrySwapLabelAsync(run, targetLabel, _logger, "RunLifecycleManager", ct);
        }

        // Step 3: Notify (spec 059). Only the replica that won the RemoveRun claim gets here, so each run
        // publishes at most once. The outcome is the one the history row stores (CurrentStep is terminal here).
        PublishRunNotification(run);
    }

    /// <summary>
    /// Spec 059 DD1: hands the run's notification to the publisher, if its outcome has one. Never throws: a failed
    /// publish must not fail the terminal transition.
    /// </summary>
    private void PublishRunNotification(PipelineRun run)
    {
        if (_notifications is null)
            return;
        try
        {
            var occurredAt = run.CompletedAtOffset ?? DateTimeOffset.UtcNow;
            if (NotificationEventFactory.ForRun(run, run.ResolveTerminalOutcome(), occurredAt) is { } notification)
                _notifications.Publish(notification);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "RunTerminalCleanupAsync: notification for run {RunId} not published", run.RunId);
        }
    }

    /// <summary>
    /// Moves the run's WorkItem to <paramref name="status"/> and returns the status it has afterwards: that
    /// status, or the different terminal status another writer set first (the transition was rejected).
    /// Without a database, or when the status cannot be read, it returns <paramref name="status"/>.
    /// </summary>
    private async Task<WorkItemStatus> TransitionWorkItemAsync(RunId runId, WorkItemStatus status, CancellationToken ct, string? errorMessage = null, FailureReason? failureReason = null)
    {
        if (_workItemFallbackTransition is null || !Guid.TryParse(runId.Value, out var workItemId))
            return status;

        try
        {
            var result = await _workItemFallbackTransition.TryFallbackChainAsync(workItemId, status, errorMessage, failureReason, ct);
            if (result)
                return status;

            var current = await _workItemFallbackTransition.GetCurrentStatusAsync(workItemId, ct);
            if (current == status)
                _logger.Debug("RunLifecycleManager: WorkItem {WorkItemId} is already {Status}", workItemId, status);
            else
                _logger.Warning(
                    "RunLifecycleManager: WorkItem {WorkItemId} transition to {Status} rejected, it is {CurrentStatus}",
                    workItemId, status, current);
            return current is WorkItemStatus.Succeeded or WorkItemStatus.Failed or WorkItemStatus.Cancelled
                ? current.Value
                : status;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex, "RunLifecycleManager: WorkItem {WorkItemId} transition to {Status} failed (non-fatal)", workItemId, status);
            return status;
        }
    }

    private async Task ClearAgentStateAsync(string? agentId)
    {
        if (string.IsNullOrEmpty(agentId))
            return;

        var agent = await _registry.GetByAgentIdAsync(new AgentId(agentId), CancellationToken.None);
        if (agent is null)
        {
            _logger.Warning(
                "ClearAgentState: agent {AgentId} not found in registry (hash expired or agent deregistered) — skipping status transition",
                agentId);
            return;
        }

        await _registry.UpdateAgentFieldAsync(new AgentId(agentId), AgentFieldNames.ActiveJobId, null);
        await _registry.UpdateAgentFieldAsync(new AgentId(agentId), AgentFieldNames.OrphanRestoredAt, null);

        _registry.TransitionStatus(new AgentId(agentId), AgentStatus.Idle);
    }
}
