using System.Diagnostics;
using CodingAgent.Contracts;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Notifications;
using CodingAgent.Pipeline.Telemetry;
using ILogger = Serilog.ILogger;

namespace CodingAgent.AgentGateway;

/// <summary>
/// Encapsulates job-lifecycle business logic extracted from AgentHub.Pipeline.cs.
/// Handles job acceptance, rejection, completion, and step transitions.
/// The hub delegates to this service after resolving SignalR-specific context.
/// </summary>
public sealed class AgentJobLifecycleService : IAgentJobLifecycleService
{
    private const string ResultTag = "result";

    private readonly IAgentHubFacade _facade;
    private readonly ILabelService _labelService;
    private readonly IHubIssueOperations _issueOps;
    private readonly IChangeNotifier _changeNotifier;
    private readonly Microsoft.Extensions.Hosting.IHostApplicationLifetime _appLifetime;
    private readonly IFeedbackCommentOutbox _outbox;
    private readonly ILogger _logger;
    private readonly IProviderFailureHandler? _providerFailures;
    private readonly INotificationPublisher? _notifications;

    private readonly IJobCompletionStrategy _regularStrategy;
    private readonly IJobCompletionStrategy _consolidationStrategy;
    private readonly AgentIdleTransitioner _idleTransitioner;
    private readonly OrphanedRunCompletionHandler _orphanedHandler;

    public AgentJobLifecycleService(AgentJobLifecycleServiceDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        _facade = deps.Facade;
        _labelService = deps.LabelService;
        _issueOps = deps.IssueOps;
        _changeNotifier = deps.ChangeNotifier;
        _appLifetime = deps.AppLifetime;
        _outbox = deps.Outbox;
        _logger = deps.Logger;
        _providerFailures = deps.ProviderFailures;
        _notifications = deps.Notifications;

        _regularStrategy = new RegularJobCompletionStrategy(deps.Facade, deps.LifecycleManager, deps.ChangeNotifier, deps.Logger);
        _consolidationStrategy = new ConsolidationJobCompletionStrategy(deps.LifecycleManager, deps.ChangeNotifier, deps.Logger);
        _idleTransitioner = new AgentIdleTransitioner(deps.Facade, deps.Logger);
        _orphanedHandler = new OrphanedRunCompletionHandler(deps.Facade, deps.LabelService, deps.Logger);
        // Strategies are instantiated with new rather than injected via DI. Follow-up work item:
        // register IJobCompletionStrategy implementations (keyed/named) in DI and inject them through
        // the constructor to make AgentJobLifecycleService fully unit-testable at the strategy level.
    }

    /// <inheritdoc />
    public async Task HandleJobAcceptedAsync(JobId jobId, AgentEntry? agent, CancellationToken ct)
    {
        // Transition WorkItem from Dispatched → Running FIRST.
        // Side-effects (TransitionStatus, NotifyChange) must only be committed after the DB write
        // succeeds. Committing them before risks a split-state: agent registry says Busy while the
        // WorkItem remains Dispatched, causing EnforceTimeoutsAsync to classify the job as Failed.
        bool transitioned;
        try
        {
            transitioned = await _facade.TransitionWorkItemAsync(jobId, WorkItemStatus.Running, ct);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to transition WorkItem {JobId} to Running on JobAccepted", jobId.Value);
            return; // Do not mark agent Busy — leave prior state intact for recovery
        }

        if (!transitioned)
        {
            _logger.Warning("WorkItem {JobId} transition to Running was rejected on JobAccepted — agent will not be marked Busy", jobId.Value);
            return; // Do not mark agent Busy — WorkItem may already be in a terminal state
        }

        // Side-effects committed only after the DB write succeeds.
        if (agent is not null)
        {
            _facade.TransitionStatus(agent.AgentId, AgentStatus.Busy);
            _logger.Information("Agent {AgentId} accepted job {JobId}", agent.AgentId, jobId.Value);
            _changeNotifier.NotifyChange();
        }
    }

    /// <inheritdoc />
    public async Task HandleJobRejectedAsync(JobId jobId, AgentEntry? agent, string reason, CancellationToken ct)
    {
        _logger.Warning("Agent {AgentId} rejected job {JobId}: {Reason}", agent?.AgentId, jobId.Value, LogSanitizer.SanitizeForLog(reason));

        // Clean up the orphaned run so the issue can be re-dispatched
        var run = _facade.GetRun(jobId);
        if (run is not null)
        {
            _facade.RemoveRun(jobId);
            try
            {
                await HandleRejectedRunCleanupAsync(jobId, run, reason, ct);
            }
            finally
            {
                // Transition agent back to Idle unconditionally — even if cleanup throws.
                // Placed in finally so a DB/network failure inside HandleRejectedRunCleanupAsync
                // does not leave the agent stuck Busy until ReconciliationService timeout.
                ResetAgentToIdle(agent);
            }
            return; // agent state already reset in finally above; skip the no-run path below
        }
        else
        {
            _logger.Warning("Agent rejected job {JobId} but no active run found — may have been cleaned up already", jobId.Value);
        }

        // Reached only when run is null — transition agent back to Idle for the no-run path
        ResetAgentToIdle(agent);
    }

    private void ResetAgentToIdle(AgentEntry? agent)
    {
        _idleTransitioner.TransitionToIdle(agent, run: null, jobIdValue: "", callerContext: "ResetAgentToIdle");
    }

    private async Task HandleRejectedRunCleanupAsync(JobId jobId, PipelineRun run, string reason, CancellationToken ct)
    {
        // Check retry count to decide: re-queue or permanently fail
        const int maxRejectionRetries = 3;
        var retryCount = await _facade.GetWorkItemRetryCountAsync(jobId, ct);
        var shouldRequeue = retryCount < maxRejectionRetries;

        if (shouldRequeue)
        {
            shouldRequeue = await TryRequeueRejectedRunAsync(jobId, run, retryCount, maxRejectionRetries, ct);
        }

        if (!shouldRequeue)
        {
            await PermanentlyFailRejectedRunAsync(jobId, run, reason, maxRejectionRetries, ct);
        }

        _logger.Warning("Cleaned up rejected run {JobId} for issue {IssueIdentifier} (step={Step}, agent={AgentId}, retryCount={RetryCount}). " +
            "This indicates a dispatch race condition — investigate if recurring.",
            jobId.Value, run.IssueIdentifier, run.CurrentStep, LogSanitizer.SanitizeForLog(run.AgentId), retryCount);

        _changeNotifier.NotifyChange();
    }

    private async Task<bool> TryRequeueRejectedRunAsync(JobId jobId, PipelineRun run, int retryCount, int maxRejectionRetries, CancellationToken ct)
    {
        // Re-queue: transition back to Pending with incremented RetryCount.
        // The drain service will pick it up again on the next cycle.
        try
        {
            await _facade.RequeueWorkItemAsync(jobId, ct);
            _logger.Information(
                "JobRejected: re-queued job {JobId} for issue {IssueIdentifier} (retry {RetryCount}/{MaxRetries})",
                jobId.Value, run.IssueIdentifier, retryCount + 1, maxRejectionRetries);
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to re-queue WorkItem {JobId}, falling back to permanent failure", jobId.Value);
            return false;
        }
    }

    private async Task PermanentlyFailRejectedRunAsync(JobId jobId, PipelineRun run, string reason, int maxRejectionRetries, CancellationToken ct)
    {
        // Max retries exhausted (or re-queue failed) — permanent failure. Human intervention needed.
        var rejectionError = $"Job rejected by agent after {maxRejectionRetries} attempts: {reason}";

        try
        {
            await _facade.TransitionWorkItemAsync(jobId, WorkItemStatus.Failed, ct,
                rejectionError, FailureReason.InfrastructureFailure);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to transition WorkItem {JobId} to Failed on JobRejected", jobId.Value);
        }

        _logger.Warning("JobRejected: swapping label to agent:error for issue {IssueIdentifier} (jobId={JobId}, retries exhausted)",
            run.IssueIdentifier, jobId.Value);
        // The run-aware overload labels a review's pull request in the repository and every other run's issue
        // in the tracker. This method is reachable for all run types (HandleRejectedRunCleanupAsync does not
        // filter on RunType).
        // NOTE: [WARNING] OCE behavior changed: the old inline catch (Exception ex) swallowed OCE; the new
        // call uses SwallowCancellation=false (the default), so OCE now propagates out of this method into
        // HandleRejectedRunCleanupAsync (called from a finally block in HandleJobRejectedAsync). Verify that
        // propagating OCE here during post-rejection cleanup does not strand agent state.
        // NOTE: [WARNING] TrySwapLabelAsync now returns Task<bool> (true = applied, false = non-fatal
        // exception swallowed). The bool is intentionally discarded here — this is fire-and-forget.
        // If diagnostics on swap failures are ever needed, capture and log the result.
        await _labelService.TrySwapLabelAsync(
            run, AgentLabels.Error, _logger, "AgentJobLifecycleService.PermanentlyFailRejectedRunAsync", ct);
        PublishRejectedRunNotification(run, rejectionError);
    }

    /// <summary>
    /// Spec 059 DD2: a work item failed for good after repeated agent rejection publishes run.failed. Consolidation runs
    /// publish nothing (the factory returns null for them, requirements 1.4). Never throws.
    /// </summary>
    private void PublishRejectedRunNotification(PipelineRun run, string rejectionError)
    {
        if (_notifications is null)
            return;
        try
        {
            if (NotificationEventFactory.ForRejectedRun(run, rejectionError, DateTimeOffset.UtcNow) is { } notification)
                _notifications.Publish(notification);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "JobRejected: notification for run {RunId} not published", run.RunId);
        }
    }

    /// <summary>
    /// Spec 056 DD11: hands a reported provider failure to the handler and releases the agent; true when it did (the
    /// caller then does nothing more).
    /// </summary>
    private async Task<bool> TryHandleProviderFailureAsync(
        JobId jobId, AgentEntry? agent, PipelineRun? run, JobCompletionPayload payload, CancellationToken ct)
    {
        if (payload.ProviderFailure is not { } providerFailure || _providerFailures is null
            || (agent?.AgentId.Value ?? run?.AgentId) is not { Length: > 0 } reporter
            || !Guid.TryParse(jobId.Value, out var workItemId))
        {
            return false;
        }

        await _providerFailures.HandleAsync(workItemId, reporter, providerFailure, ct);
        _idleTransitioner.TransitionToIdle(agent, run, jobId.Value, "HandleJobCompletedAsync");
        return true;
    }

    /// <inheritdoc />
    public async Task HandleJobCompletedAsync(JobId jobId, AgentEntry? agent, JobCompletionPayload payload, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("Hub.ReportJobCompleted");
        activity?.SetTag("job_id", jobId.Value);

        var run = _facade.GetRun(jobId);

        // Spec 056 DD11: a provider failure is handled first and never falls through — the handler ends the run,
        // pauses the credential and queues the work again (or does nothing when another path already did).
        if (await TryHandleProviderFailureAsync(jobId, agent, run, payload, ct))
            return;

        // runWasAlive: true if the run existed in memory and was processed normally (or if the run
        // was not found at all — orphan path has its own handling). false only when
        // RegularJobCompletionStrategy.ExecuteAsync signals that CompleteRunAsync returned null,
        // meaning another path (HTTP Failed POST or RevertFailedDistributionAsync) already
        // terminated the run, and that the work item kept that path's status. In that case we skip
        // the label swap to preserve the other path's label.
        bool runWasAlive = true;

        if (run is not null)
        {
            // Select strategy based on run type and execute run-type-specific completion logic.
            // Neither strategy touches agent state — that is this method's responsibility.
            IJobCompletionStrategy strategy = run.IsConsolidation()
                ? _consolidationStrategy
                : _regularStrategy;

            runWasAlive = await strategy.ExecuteAsync(jobId, run, payload, activity, ct);
        }
        else
        {
            await _orphanedHandler.HandleAsync(jobId, payload, ct);
        }

        // Transition agent to Idle BEFORE slow I/O operations (label swap, comment posting).
        // This ensures agent availability is not gated on external provider latency.
        // NOTE: We do NOT call Signal() here. The agent will send AgentReady after clearing
        // its local _activeJobId (via ReleaseJobSlotAndSignalReadyAsync), which triggers
        // the safe Signal path. Signaling here caused a race condition where the drain
        // service dispatched to the agent before it cleared its local slot, resulting in
        // immediate rejection and permanent work item loss.
        _idleTransitioner.TransitionToIdle(agent, run, jobId.Value, "HandleJobCompletedAsync");

        // Non-fatal post-completion bookkeeping: label swap and feedback comment.
        // These may involve external API calls and can be slow — executed after agent
        // is already marked Idle so it doesn't block availability.
        // Note: These run inline (not fire-and-forget) to maintain testability and ensure
        // label swaps complete before the hub method returns. The agent is already Idle
        // in the registry, so the dispatcher can assign it work via the periodic drain sweep.
        // Consolidation runs skip bookkeeping — they have no associated issue labels or feedback comments.
        if (run is not null && !run.IsConsolidation())
        {
            // Record brain telemetry for runs with a brain provider (spec 054, req 14).
            // BrainUpdatesPushed and BrainSkillsResult are set by JobCompletionMapper.Apply
            // inside strategy.ExecuteAsync above. Use payload.* for the push-result tag to avoid
            // the race where ReplaceRun mutates the local run before we read it (#3897).
            RecordBrainTelemetry(run, payload);

            // skipLabelSwap=true when another path (HTTP Failed POST) terminated the run first and the
            // work item kept that path's status. That path set the label (e.g. agent:needs-refinement,
            // or agent:error for a JobController timeout, #3009) and we must not overwrite it. When this
            // payload's status took effect after all (timeout recovery, a repeated report), the strategy
            // returns true and the label follows it. The outbox enqueue and feedback comment still run.
            await PostCompletionBookkeepingAsync(jobId, run, payload, skipLabelSwap: !runWasAlive, ct);
        }
    }

    /// <summary>Brain telemetry of a run with a brain provider (spec 054, req 14).</summary>
    private static void RecordBrainTelemetry(PipelineRun run, JobCompletionPayload payload)
    {
        if (run.BrainProviderConfigId is null)
            return;

        string updates;
        if (payload.BrainUpdatesPushed)
            updates = "pushed";
        else if (payload.BrainPushFailed == true)
            updates = "failed";
        else
            updates = "none";
        PipelineTelemetry.RunBrainUpdates.Add(1,
            new KeyValuePair<string, object?>(ResultTag, updates));
        PipelineTelemetry.RunBrainSkills.Add(1,
            new KeyValuePair<string, object?>(ResultTag, run.BrainSkillsResult ?? BrainSkillsResults.Unknown),
            PipelineTelemetry.RunTypeTag(run.RunType));
    }

    private async Task PostCompletionBookkeepingAsync(JobId jobId, PipelineRun run, JobCompletionPayload payload, bool skipLabelSwap, CancellationToken ct)
    {
        // Outbox enqueue must happen BEFORE creating the linked CTS (survives ApplicationStopping).
        var outboxEntryId = await EnqueueFeedbackOutboxEntryAsync(jobId, run);

        // Link the caller's token with the host's ApplicationStopping token.
        // Note: cts is disposed after this method returns. Both awaited call sites pass cts.Token
        // directly and do not store it beyond their own await scope, so disposal is safe here.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, _appLifetime.ApplicationStopping);

        await SwapLabelAndPostCommentAsync(jobId, run, payload, outboxEntryId, skipLabelSwap, cts.Token);
    }

    /// <summary>
    /// Enqueues a durable feedback comment outbox entry (best-effort, CancellationToken.None).
    /// Returns the entry ID on success, or <see cref="Guid.Empty"/> if enqueue was skipped or failed.
    /// </summary>
    /// <remarks>
    /// Scope: closes the "pod dies during bookkeeping" window. Does NOT close the "ReportJobCompleted
    /// was rejected / never invoked (reconnect race)" window — PostCompletionBookkeepingAsync is
    /// never reached in that case. Fully closing it would require enqueuing on the durable
    /// HTTP-primary completion path (WorkItemEndpoints), where run.Feedback is unavailable; deferred.
    /// Guard mirrors FeedbackCommentFormatter.FormatComment: only enqueue when Description is non-null
    /// (a null Description would produce no comment body and create an un-deliverable outbox row).
    /// Uses CancellationToken.None so this DB write survives ApplicationStopping — that's the entire
    /// point of the outbox: to persist comments that the cancellable fast path drops.
    /// </remarks>
    private async Task<Guid> EnqueueFeedbackOutboxEntryAsync(JobId jobId, PipelineRun run)
    {
        if (run.Feedback?.Issue?.Description is null)
            return Guid.Empty;

        var entry = BuildOutboxEntry(run);
        // Enqueue is best-effort: a transient DB failure must not abort the label swap below.
        // If the enqueue fails, the comment is not durable for this run (same behaviour as before
        // the outbox was introduced), but the label swap proceeds normally.
        try
        {
            await _outbox.EnqueueAsync(entry, CancellationToken.None);
            return entry.Id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex,
                "Job {JobId} failed to enqueue feedback comment outbox row (run={RunId}) — " +
                "comment durability is degraded for this run but label swap will proceed",
                jobId.Value, entry.RunId);
            return Guid.Empty; // don't attempt MarkCompleted if enqueue failed
        }
    }

    /// <summary>
    /// Swaps the issue label and posts the feedback comment for a completed job.
    /// Catches <see cref="OperationCanceledException"/> (graceful shutdown / connection abort) —
    /// OrphanedLabelRecoveryService will correct any stuck label on its next sweep.
    /// </summary>
    /// <param name="skipLabelSwap">
    /// When <c>true</c>, the label swap is skipped entirely. Used when the run was already terminated
    /// by another path (HTTP <c>Failed</c> POST) that set the authoritative label; this path must not
    /// overwrite it. The outbox row and the feedback comment are still posted regardless.
    /// </param>
    private async Task SwapLabelAndPostCommentAsync(JobId jobId, PipelineRun run, JobCompletionPayload payload, Guid outboxEntryId, bool skipLabelSwap, CancellationToken ct)
    {
        // Swap label based on final outcome (non-fatal).
        // The agent may also attempt a label swap via RequestLabelChange during its own
        // error handling, but that call can race with this handler (run already removed).
        // This is the authoritative swap that guarantees correctness — unless skipLabelSwap
        // is true, in which case the HTTP Failed path already set the authoritative label.
        //
        // Map only the three terminal steps this path handles to their WorkItemStatus equivalents.
        // Other steps (ConflictRestart, PrMerged, PrClosed) map to null → no label swap, preserving
        // current behaviour: those completions are handled by the HTTP primary path, not this
        // SignalR path. Using CompletionOutcomeResolver.Resolve() here would change behaviour for
        // those steps (e.g. ConflictRestart → Succeeded → agent:done), which is out of scope.
        var stepStatus = payload.FinalStep switch
        {
            PipelineStep.Completed => (WorkItemStatus?)WorkItemStatus.Succeeded,
            PipelineStep.Cancelled => WorkItemStatus.Cancelled,
            PipelineStep.Failed => WorkItemStatus.Failed,
            _ => null
        };
        // FinalLabel is honoured iff IsApplicableFinalLabel accepts it (a swap target that needs no person); otherwise the
        // outcome-based fallback applies. Both rules are encapsulated in ResolveAgentLabel (issue #3261).
        // NOTE: [WARNING] Behavioral change from pre-refactor: an unknown PipelineStep (e.g. ConflictRestart,
        // PrMerged, PrClosed) that carries a valid FinalLabel (in AgentLabels.All) previously performed the
        // label swap (old code: `label = finalLabel ?? step-switch`), because finalLabel was evaluated before
        // the step switch. New code maps those steps to stepStatus=null and short-circuits before calling
        // ResolveAgentLabel, discarding the FinalLabel entirely. The inline comment above asserts those steps
        // are handled by the HTTP primary path (not this SignalR path), but this reachability assumption is not
        // guarded by a test. If a ConflictRestart payload with a valid FinalLabel (e.g. agent:next) ever reaches
        // this path, the label swap is silently skipped, leaving the stale label until OrphanedLabelRecoveryService
        // sweeps. To fix: either add a test proving unknown-step payloads never carry a FinalLabel on this path,
        // or route unknown steps through ResolveAgentLabel (preserving original behaviour). See review findings.
        var label = stepStatus is not null
            ? CompletionOutcomeResolver.ResolveAgentLabel(stepStatus.Value, payload.FinalLabel)
            : null;

        try
        {
            if (label is not null && !skipLabelSwap)
            {
                _logger.Information(
                    "Job {JobId} ReportJobCompleted swapping label to {Label} for issue {IssueIdentifier} (finalStep={FinalStep}, finalLabel={FinalLabel})",
                    jobId.Value, label, run.IssueIdentifier, payload.FinalStep, LogSanitizer.SanitizeForLog(payload.FinalLabel ?? "null"));
                var swLabel = Stopwatch.StartNew();
                await _issueOps.SwapLabelAsync(run, label, ct);
                _logger.Information("Job {JobId} SwapLabelAsync completed in {ElapsedMs}ms", jobId.Value, swLabel.ElapsedMilliseconds);
            }
            else if (skipLabelSwap)
            {
                // NOTE: [WARNING] skipLabelSwap=true only suppresses the second swap when the run was
                // already terminated by another path that caused CompleteRunAsync to return null
                // (runWasAlive=false in RegularJobCompletionStrategy). The "no intermediate agent:error"
                // guarantee for the same-replica ordering (hub path wins the race before the HTTP Failed
                // POST) depends on the hub payload carrying the same FinalLabel (agent:needs-refinement)
                // as the HTTP path, not on this skip logic. That invariant holds today because
                // HttpPrimaryCompletionReporter sends the identical JobCompletionPayload over both
                // channels, but if the two payloads ever diverge the same-replica NR outcome would
                // incorrectly use the hub payload's FinalLabel rather than the HTTP path's resolved label.
                _logger.Information(
                    "Job {JobId} ReportJobCompleted skipping label swap — run was already terminated by HTTP path (issue {IssueIdentifier})",
                    jobId.Value, run.IssueIdentifier);
            }

            // Post issue feedback comment if present (non-fatal)
            var swComment = Stopwatch.StartNew();
            var commentDelivered = await _issueOps.PostIssueFeedbackCommentAsync(run, ct);
            _logger.Information("Job {JobId} PostIssueFeedbackCommentAsync completed in {ElapsedMs}ms", jobId.Value, swComment.ElapsedMilliseconds);

            if (outboxEntryId != Guid.Empty && !commentDelivered)
            {
                // Inline post failed — leave the outbox row Pending so FeedbackCommentRelayService delivers it.
                _logger.Information(
                    "Job {JobId} feedback comment was not posted inline — outbox entry {OutboxEntryId} stays pending for FeedbackCommentRelayService",
                    jobId.Value, outboxEntryId);
            }
            else if (outboxEntryId != Guid.Empty)
            {
                // Inline fast-path succeeded — mark the outbox row Completed so the relay skips it.
                // Best-effort: a transient DB failure here does not undo the committed label swap and
                // comment post. The outbox row stays Pending; FeedbackCommentRelayService will redeliver.
                try
                {
                    await _outbox.MarkCompletedAsync(outboxEntryId, CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.Warning(ex,
                        "Failed to mark outbox entry {OutboxEntryId} completed — row will be redelivered",
                        outboxEntryId);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Graceful shutdown or connection abort — bookkeeping aborted cleanly.
            // OrphanedLabelRecoveryService will correct any stuck agent:in-progress label
            // on its next sweep (default interval: ~30 min).
            // FeedbackCommentRelayService will deliver the feedback comment once the row is older than
            // its fast-path reservation — the outbox row was enqueued with CancellationToken.None
            // before cts was created.
            _logger.Information( // NOSONAR S6667 — expected cancellation; the message says so
                "PostCompletionBookkeepingAsync cancelled for job {JobId} — OrphanedLabelRecoveryService will handle label cleanup, FeedbackCommentRelayService will deliver the feedback comment",
                jobId.Value);
        }
    }

    private static FeedbackCommentOutboxEntry BuildOutboxEntry(PipelineRun run) =>
        new()
        {
            Id = Guid.NewGuid(),
            RunId = run.RunId,
            IssueProviderConfigId = run.IssueProviderConfigId,
            IssueIdentifier = run.IssueIdentifier,
            RepoProviderConfigId = run.RepoProviderConfigId,
            PullRequestNumber = run.PullRequestNumber,
            FeedbackJson = System.Text.Json.JsonSerializer.Serialize(
                run.Feedback!.Issue,
                PipelineJsonOptions.Default)
        };

    /// <inheritdoc />
    public void HandleStepTransition(JobId jobId, PipelineStep step, DateTimeOffset timestamp, Dictionary<string, string>? metadata)
    {
        // Store the branch in the DB as soon as the agent reports it, so housekeeping's
        // active-branch guard skips it while the run is active (issue #3109). Done before the
        // in-memory lookup: the replica holding the agent's connection may not hold the run.
        if (metadata is not null && metadata.TryGetValue("BranchName", out var branchName)
            && !string.IsNullOrEmpty(branchName))
            _ = _facade.RecordBranchNameAsync(jobId, branchName, CancellationToken.None);

        // An agent reports Cancelled on SIGTERM too, while Kubernetes retries the pod and the work item stays
        // Running. A real cancel arrives as a status (RunLifecycleManager.CancelRunAsync sets the step).
        if (step == PipelineStep.Cancelled)
            return;

        var run = _facade.GetRun(jobId);
        if (run is not null)
        {
            var previousStep = run.CurrentStep;

            // Capture sub-issue counts unconditionally before metadata is applied — see comment
            // on EmitSubIssueCountersOnce for why this must not be inside the metadata guard.
            int previousSubIssuesAttempted = run.DecompositionSubIssuesAttempted;

            // ApplyStepMutation returns previousStepChangedAt (the old LastStepChangeAt).
            // Ordering is enforced by data flow: RecordStepDurationTelemetry cannot be called
            // without first receiving this value from ApplyStepMutation.
            var previousStepChangedAt = ApplyStepMutation(run, jobId, step, timestamp);

            if (metadata is { Count: > 0 })
                StepMetadataApplier.Apply(run, metadata);

            // Persist mutated run back to the store (no-op for in-memory; required for Redis).
            // Must be after both ApplyStepMutation and StepMetadataApplier.Apply.
            _facade.ReplaceRun(run);

            RecordStepDurationTelemetry(run, previousStep, step, previousStepChangedAt);
            EmitSubIssueCountersOnce(run, previousSubIssuesAttempted);

            _logger.Information("Job {JobId} step transition {Previous} → {Step}",
                jobId.Value, previousStep, step);
            _changeNotifier.NotifyChange();
        }
    }

    /// <summary>
    /// Applies the step mutation to the run: sets <see cref="PipelineRun.CurrentStep"/>,
    /// clamps and records <see cref="PipelineRun.LastStepChangeAt"/>, fires the throttled
    /// progress-persistence side-effect, and advances <see cref="PipelineRun.HighWaterMark"/>.
    /// </summary>
    /// <returns>
    /// The value of <see cref="PipelineRun.LastStepChangeAt"/> captured <em>before</em> the
    /// mutation — i.e. the timestamp at which the previous step started. Returning it here
    /// enforces ordering by data flow: <see cref="RecordStepDurationTelemetry"/> cannot be
    /// invoked without first calling this method.
    /// </returns>
    private DateTimeOffset ApplyStepMutation(PipelineRun run, JobId jobId, PipelineStep step, DateTimeOffset timestamp)
    {
        run.CurrentStep = step;

        // Capture the previous step's start time BEFORE overwriting LastStepChangeAt.
        // Returning this value (rather than reading it after the write) makes the ordering
        // invariant compiler-enforceable: callers receive it from this method and cannot
        // accidentally read the post-mutation value.
        var previousStepChangedAt = run.LastStepChangeAt;

        var clampedTimestamp = timestamp <= DateTimeOffset.UtcNow
            ? timestamp
            : DateTimeOffset.UtcNow;
        run.LastStepChangeAt = clampedTimestamp;

        // Persist progress to DB for cross-replica timeout enforcement (throttled).
        _ = _facade.TouchLastProgressAsync(jobId, clampedTimestamp, CancellationToken.None);

        // Update HighWaterMark — only advance, never go backward.
        // Uses StepOrder.GetOrder (logical execution order) — NOT enum ordinals.
        // Terminal states (Failed, Cancelled) return -1 and are excluded.
        if (step is not (PipelineStep.Failed or PipelineStep.Cancelled)
            && StepOrder.GetOrder(step) > StepOrder.GetOrder(run.HighWaterMark))
            run.HighWaterMark = step;

        return previousStepChangedAt;
    }

    /// <summary>
    /// Records a step-duration histogram sample for the step that just completed
    /// (<paramref name="previousStep"/>). No-ops when the step did not change or when
    /// the computed delta is negative (clock skew guard).
    /// </summary>
    /// <remarks>
    /// Reads <see cref="PipelineRun.LastStepChangeAt"/> as the clamped end-timestamp; this is
    /// safe because <see cref="ApplyStepMutation"/> has already written the clamped value.
    /// </remarks>
    private static void RecordStepDurationTelemetry(
        PipelineRun run,
        PipelineStep previousStep,
        PipelineStep currentStep,
        DateTimeOffset previousStepChangedAt)
    {
        // Guard: only when the step actually changed (prevents double-recording on no-op transitions).
        // Re-visits (e.g. GeneratingCode appearing twice in a retry loop) each produce their own sample.
        // Note: previousStep is always set (PipelineStep is a non-nullable enum); the first transition
        // from the initial state (Created=0) still records a sample — by design.
        if (currentStep == previousStep)
            return;

        // NOTE: [WARNING] run.LastStepChangeAt is read here from shared mutable state rather than
        // consuming the clamped value that ApplyStepMutation already computed. In the current
        // single-threaded call chain the two values are always equal, but a concurrent heartbeat
        // on the same job (AgentHub sets run.LastStepChangeAt when CurrentStep matches) can
        // overwrite the field between ApplyStepMutation and this call, producing a sample that
        // reflects the heartbeat's timestamp instead of the transition's clamped value.
        // Fix: have ApplyStepMutation return both timestamps (e.g. a (previousStepChangedAt,
        // clampedTimestamp) tuple) and compute delta from the two returned locals so no shared-state
        // read is needed here. This closes the residual coupling and makes RecordStepDurationTelemetry
        // a pure function of its parameters. (Correctness L584, DotnetSpecialist L580)
        var delta = run.LastStepChangeAt - previousStepChangedAt;
        if (delta.TotalSeconds >= 0)
        {
            PipelineTelemetry.RunStepDuration.Record(
                delta.TotalSeconds,
                new KeyValuePair<string, object?>("run_type", run.RunType.ToString().ToLowerInvariant()),
                new KeyValuePair<string, object?>("step", previousStep.ToString()));
        }
    }

    /// <summary>
    /// Emits sub-issue telemetry counters exactly once per run: fires only when
    /// <see cref="PipelineRun.DecompositionSubIssuesAttempted"/> transitions from 0 to non-zero,
    /// preventing re-emission on metadata retransmission.
    /// </summary>
    /// <param name="run">The pipeline run after metadata has been applied.</param>
    /// <param name="previousSubIssuesAttempted">
    /// The value of <see cref="PipelineRun.DecompositionSubIssuesAttempted"/> captured
    /// <em>before</em> metadata was applied — and captured unconditionally (not inside the
    /// metadata guard), so that a subsequent null-metadata call does not reset this to 0 and
    /// cause the guard to fire a second time.
    /// </param>
    private static void EmitSubIssueCountersOnce(PipelineRun run, int previousSubIssuesAttempted)
    {
        if (run.DecompositionSubIssuesAttempted > 0 && previousSubIssuesAttempted == 0)
        {
            var failed = run.DecompositionSubIssuesAttempted - run.DecompositionSubIssuesCreated;
            if (run.DecompositionSubIssuesCreated > 0)
                PipelineTelemetry.RunSubIssues.Add(run.DecompositionSubIssuesCreated,
                    new KeyValuePair<string, object?>(ResultTag, "created"));
            if (failed > 0)
                PipelineTelemetry.RunSubIssues.Add(failed,
                    new KeyValuePair<string, object?>(ResultTag, "failed"));
        }
    }
}
