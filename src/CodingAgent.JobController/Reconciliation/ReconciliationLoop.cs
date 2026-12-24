using CodingAgent.Api.Client;
using CodingAgent.JobController.Dispatch;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using k8s.Models;
using Serilog;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;

namespace CodingAgent.JobController.Reconciliation;

// ─── Discriminated result type for execution-age classification ──────────────

/// <summary>
/// Result of <see cref="ReconciliationLoop.ResolveExecutionAge"/>.
/// Each case maps to a distinct outcome for the timeout-enforcement loop.
/// </summary>
internal abstract record ExecutionAgeResult; // NOSONAR S2094 — base of a closed record hierarchy; derived records carry the data

/// <summary>
/// The work item's DispatchedAt is null and CreatedAt is still within the
/// grace window — timeout enforcement is deferred silently.
/// </summary>
internal sealed record WithinGrace : ExecutionAgeResult;

/// <summary>
/// The computed execution age is suspiciously low (INV-001 canary trigger).
/// Enforcement is skipped for this cycle. The canary counter and log warning
/// have already been emitted by <see cref="ReconciliationLoop.ResolveExecutionAge"/>.
/// </summary>
internal sealed record CanaryViolation : ExecutionAgeResult;

/// <summary>
/// The execution age has cleared all guard conditions and the item should be
/// evaluated for timeout enforcement.
/// </summary>
internal sealed record Enforceable(double AgeSeconds) : ExecutionAgeResult;

// ─── Pure timeout-action classifier ──────────────────────────────────────────

/// <summary>
/// Pure decision returned by <see cref="ReconciliationLoop.ResolveTimeoutAction"/>.
/// </summary>
internal enum TimeoutAction
{
    /// <summary>
    /// Skip this item — it is not yet eligible for timeout enforcement.
    /// Reasons include: non-Running status, non-positive TimeoutSeconds,
    /// within grace window, canary violation, or execution age below threshold.
    /// </summary>
    Skip,

    /// <summary>
    /// The item has exceeded its configured timeout — mark it Failed.
    /// </summary>
    Enforce
}

// ─── ReconciliationLoop ───────────────────────────────────────────────────────

/// <summary>
/// Core reconciliation logic for the Job Controller.
/// Called periodically by <see cref="ReconciliationService"/> to keep K8s Job state and
/// WorkItem state in sync. Methods are public so they can be tested independently.
/// </summary>
public sealed class ReconciliationLoop
{
    private readonly Serilog.ILogger _log;

    // Kubernetes Job condition type strings (Complete, Failed) and condition status (True) are
    // defined in KubernetesJobConditions in CodingAgent.Kubernetes — the natural owner of K8s API
    // vocabulary. The internal phase strings below are distinct: JobPhaseSucceeded is what this
    // loop uses internally to represent a successfully completed job (mapped from the "Complete"
    // condition type), and JobReasonDeadlineExceeded is a failure reason, not a condition type.
    private const string JobPhaseSucceeded = "Succeeded";
    private const string JobReasonDeadlineExceeded = "DeadlineExceeded"; // Failed condition reason when activeDeadlineSeconds fires
    private const string WorkItemIdTag = "work_item_id";
    private const string AgentSelectorTag = "agent_selector";

    /// <summary>
    /// Age after which a Dispatched work item with no live Kubernetes Job is failed as orphaned. Fixed: the
    /// API creates the Job before it marks the item Dispatched, so a live item always has a Job well within it.
    /// Independent of the chat pod connect timeout.
    /// </summary>
    public const int DispatchedWithoutJobTimeoutSeconds = 120;

    /// <summary>
    /// Minimum execution age (seconds) before timeout is enforced.
    /// Values below this threshold indicate a possible timestamp anchor bug (INV-001).
    /// Canary increments signal that <c>CreatedAt</c> or another wrong anchor is being used
    /// instead of <c>DispatchedAt</c>.
    /// </summary>
    private const int TimeoutCanaryMinAgeSeconds = PipelineConstants.TimeoutCanaryMinAgeSeconds;

    /// <summary>
    /// How long the pod of a run that has ended may keep running before the orphan cleanup deletes its Job. The agent
    /// reports the end of its run first and exits seconds later (telemetry flush, host shutdown).
    /// </summary>
    internal static readonly TimeSpan PodExitGrace = TimeSpan.FromMinutes(2);

    private readonly IPipelineApiWorkItemClient _workItemClient;
    private readonly IKubernetesJobClient _k8sClient;
    private readonly DispatchServiceOptions _options;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Names of the Jobs whose pod still ran at the last orphan cleanup although their work item had ended, with the
    /// time of the first cleanup that saw them so. Only <see cref="CleanupOrphansAsync"/> uses it, once per poll cycle.
    /// </summary>
    private Dictionary<string, DateTimeOffset> _podExitWaits = new(StringComparer.Ordinal);

    /// <summary>
    /// Tracks WorkItem IDs that have been successfully transitioned to a terminal state in the
    /// current leadership term. Prevents <see cref="HandleJobCompletedAsync"/> from re-posting
    /// status for jobs still present within the K8s retention window (default 600s).
    /// Cleared on leadership acquisition via <see cref="OnLeadershipAcquired"/>.
    /// </summary>
    // NOTE: _reconciledTerminalIds is a plain HashSet<Guid> with no thread-safety guarantees.
    // This is safe under the confirmed single-threaded invariant: ReconcileOnceAsync (the only
    // method that calls Contains and Add on this set) is invoked exactly once per OnPollCycleAsync
    // cycle — never in parallel with itself. OnLeadershipAcquired (which calls Clear) is invoked
    // only between leadership terms from RunLeadershipTermAsync, never concurrently with an
    // in-flight ReconcileOnceAsync. The other three tasks in the Task.WhenAll
    // (EnforceTimeoutsAsync, EnforceDispatchedTimeoutAsync, CleanupOrphansAsync) do not access
    // this field at all. If either OnLeadershipAcquired or ReconcileOnceAsync is ever called
    // from a different thread while the other is in flight, replace HashSet with
    // ConcurrentDictionary<Guid, byte> or guard all accesses with a lock.
    private readonly HashSet<Guid> _reconciledTerminalIds = new();
    private readonly Histogram<double> _timeoutExecutionAge;
    private readonly Counter<long> _timeoutCanaryViolations;
    private readonly Counter<long> _agentTimeouts;
    private readonly Counter<long> _agentPodFailures;

    /// <summary>Upper bound for <see cref="_recordedFailedPods"/>; the set is emptied when it is reached.</summary>
    private const int MaxRecordedFailedPods = 1000;

    /// <summary>
    /// Names of failed agent pods already logged and counted, so each is recorded once per process.
    /// Same single-threaded invariant as <see cref="_reconciledTerminalIds"/>: only <see cref="HandleJobAsync"/> uses it.
    /// Not cleared on leadership change: a new leader may record a pod once more, which is acceptable.
    /// </summary>
    private readonly HashSet<string> _recordedFailedPods = new(StringComparer.Ordinal);

    /// <summary>
    /// Called by <see cref="ReconciliationService"/> when this instance becomes the leader.
    /// Clears the in-process deduplication cache so that any completed K8s Jobs still present
    /// in the retention window are reconciled at least once by the new leadership term, and
    /// restarts <see cref="PodExitGrace"/>: another leader may have seen the Jobs in between.
    /// </summary>
    public void OnLeadershipAcquired()
    {
        _reconciledTerminalIds.Clear();
        _podExitWaits.Clear();
    }

    public ReconciliationLoop(
        IPipelineApiWorkItemClient workItemClient,
        IKubernetesJobClient k8sClient,
        DispatchServiceOptions options,
        IMeterFactory? pipelineMeterFactory = null,
        IMeterFactory? workDistMeterFactory = null,
        Serilog.ILogger? logger = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(workItemClient);
        ArgumentNullException.ThrowIfNull(k8sClient);
        ArgumentNullException.ThrowIfNull(options);
        _workItemClient = workItemClient;
        _k8sClient = k8sClient;
        _options = options;
        _log = (logger ?? Serilog.Log.Logger).ForContext<ReconciliationLoop>();
        _timeProvider = timeProvider ?? TimeProvider.System;

        if (workDistMeterFactory is not null)
        {
            var meter = workDistMeterFactory.Create(new MeterOptions(WorkDistributionTelemetry.MeterName));
            _timeoutExecutionAge = meter.CreateHistogram<double>("workdistribution.timeout_execution_age_seconds", "s",
                "Execution age at timeout enforcement — canary for anchor correctness",
                advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [30, 60, 120, 300, 600, 900, 1200, 1800, 2700, 3600, 5400, 7200, 10800, 14400, 18000, 21600] });
            _timeoutCanaryViolations = meter.CreateCounter<long>("workdistribution.timeout_canary_violations", "{violation}",
                "Timeout enforcement blocked by canary invariant — indicates timestamp bug");
            _agentTimeouts = meter.CreateCounter<long>("workdistribution.agent_timeouts", "{job}",
                "Agent jobs killed by session timeout enforcer");
            _agentPodFailures = meter.CreateCounter<long>("workdistribution.agent_pod_failures", "{pod}",
                "Agent pods that failed while their Job retried");
        }
        else
        {
            _timeoutExecutionAge = WorkDistributionTelemetry.TimeoutExecutionAge;
            _timeoutCanaryViolations = WorkDistributionTelemetry.TimeoutCanaryViolations;
            _agentTimeouts = WorkDistributionTelemetry.AgentTimeouts;
            _agentPodFailures = WorkDistributionTelemetry.AgentPodFailures;
        }
    }

    /// <summary>
    /// Fetches the list of all K8s Jobs managed by this orchestrator.
    /// Called once per poll cycle by <see cref="ReconciliationService"/> before passing
    /// the shared snapshot to <see cref="ReconcileOnceAsync"/>,
    /// <see cref="EnforceDispatchedTimeoutAsync"/>, and <see cref="CleanupOrphansAsync"/>.
    /// </summary>
    public Task<V1JobList> FetchManagedJobsAsync(CancellationToken ct) =>
        _k8sClient.ListJobsAsync(_options.Namespace, "app.kubernetes.io/managed-by=caa-orchestrator", ct);

    /// <summary>
    /// Full reconciliation cycle:
    /// 1. For each completed/failed job in the pre-fetched <paramref name="jobs"/> snapshot:
    ///    post status update and release PVC.
    /// The job list is fetched once per poll cycle by <see cref="ReconciliationService"/> and
    /// shared across this method, <see cref="EnforceDispatchedTimeoutAsync"/>, and
    /// <see cref="CleanupOrphansAsync"/> to avoid redundant Kubernetes API calls.
    /// </summary>
    public async Task ReconcileOnceAsync(V1JobList jobs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        foreach (var job in jobs.Items ?? [])
        {
            if (ct.IsCancellationRequested) break;
            await HandleJobAsync(job, ct);
        }
    }

    /// <summary>
    /// Enforces the session timeout: marks Running items that have exceeded their per-item
    /// <see cref="ActiveWorkItemDto.TimeoutSeconds"/> as Failed.
    /// Rows written post-migration #2405 and post-insertion-guard (issue #2745) have a positive
    /// <see cref="ActiveWorkItemDto.TimeoutSeconds"/> value. Items with TimeoutSeconds ≤ 0
    /// (pre-migration rows or rows written before the insert-path guard was deployed) are
    /// silently skipped rather than force-failed.
    /// </summary>
    public async Task EnforceTimeoutsAsync(CancellationToken ct)
    {
        // Use the canary minimum as the query threshold so that items with short per-project
        // timeouts (potentially less than the global default) are still evaluated.
        // Per-item timeout enforcement happens in the loop body below.
        // TODO: PipelineConfiguration.AgentTimeout has no minimum-value enforcement at the DB layer.
        // A project configured with AgentTimeout < TimeoutCanaryMinAgeSeconds (60s) will never be
        // enforced: every cycle the canary guard fires, emitting a TimeoutCanaryViolations metric
        // but skipping the item. Consider adding a lower-bound clamp on AgentTimeout at the
        // configuration-save endpoint (similar to DispatchServiceOptions.ValidateAndClamp).
        IReadOnlyList<ActiveWorkItemDto> timedOut;
        try
        {
            timedOut = await _workItemClient.GetActiveAsync(TimeoutCanaryMinAgeSeconds, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Failed to query active work items for timeout enforcement");
            return;
        }

        foreach (var item in timedOut)
        {
            if (ct.IsCancellationRequested) break;

            if (!IsTimedOut(item)) continue;

            _log.Warning("WorkItem {Id} timed out (status={Status}, job={K8sJobName}, issue={IssueIdentifier}) after {Seconds}s — marking Failed",
                item.Id, item.Status, item.K8sJobName ?? "none", item.IssueIdentifier ?? "unknown", item.TimeoutSeconds);

            await FailTimedOutItemAsync(item, ct);
        }
    }

    /// <summary>
    /// Short-circuit sweep: marks Dispatched items older than
    /// <see cref="DispatchedWithoutJobTimeoutSeconds"/> as Failed
    /// when no K8s Job exists for them. This recovers items that the dispatch moved to Dispatched
    /// but whose Job was never created.
    /// The job list is fetched once per poll cycle by <see cref="ReconciliationService"/> and
    /// shared across this method, <see cref="ReconcileOnceAsync"/>, and
    /// <see cref="CleanupOrphansAsync"/> to avoid redundant Kubernetes API calls.
    /// </summary>
    public async Task EnforceDispatchedTimeoutAsync(V1JobList jobs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        IReadOnlyList<ActiveWorkItemDto> items;
        try
        {
            items = await _workItemClient.GetActiveAsync(DispatchedWithoutJobTimeoutSeconds, ct: ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Failed to query active work items for dispatched timeout enforcement");
            return;
        }

        // Filter client-side: only Dispatched items (no K8s Job yet)
        var dispatched = items.Where(i => i.Status == WorkItemStatus.Dispatched).ToList();
        if (dispatched.Count == 0) return;

        // Build lookup structures from the pre-fetched job list (shared snapshot from
        // ReconciliationService.OnPollCycleAsync via FetchManagedJobsAsync).
        // V1JobList.Items can be null when the K8s API omits the "items" field for an
        // empty result set — guard with (jobs.Items ?? []) throughout.
        var liveJobNames = (jobs.Items ?? []).Select(j => j.Metadata?.Name ?? "").ToHashSet(StringComparer.Ordinal);

        foreach (var item in dispatched)
        {
            if (ct.IsCancellationRequested) break;

            // Determine whether a live K8s Job exists for this WorkItem.
            //
            // When K8sJobName is stored, use it for a direct name lookup in liveJobNames —
            // the API's DispatchLifecycleService uses "caa-{first8hex}" (ForBrain) while the old
            // job-controller path used "caa-agent-{first11hex}" (ForWorkItem, removed in #2322).
            //
            // When K8sJobName is null (legacy WorkItems created before the field was persisted),
            // resolve via caa/work-item-id label from the pre-fetched jobs list — no extra
            // API call. JobNameFactory.ForWorkItem would produce the wrong name for API-path items
            // and was the root cause of false DispatchTimeout transitions (Issue #2474).
            bool isLive;
            if (item.K8sJobName is not null)
            {
                isLive = liveJobNames.Contains(item.K8sJobName);
            }
            else
            {
                // Apply the same null-guard (jobs.Items ?? []) for consistency:
                // covers the case where Items is null on a successful K8s API call
                // (Items null → empty → no match → isLive=false).
                var resolvedJob = (jobs.Items ?? []).FirstOrDefault(j =>
                {
                    var labels = j.Metadata?.Labels;
                    return labels is not null
                        && labels.TryGetValue(AgentJobSnapshot.WorkItemIdLabel, out var idStr)
                        && idStr == item.Id.ToString();
                });
                isLive = resolvedJob is not null;
            }

            if (isLive) continue; // job exists — item is not orphaned

            _log.Warning("WorkItem {Id} stuck in Dispatched for >{Seconds}s with no K8s Job (issue={IssueIdentifier}) — marking Failed",
                item.Id, DispatchedWithoutJobTimeoutSeconds, item.IssueIdentifier ?? "unknown");

            try
            {
                // Emit a Reconcile.DispatchedTimeout span for each Dispatched item with no live Job.
                // Distinct from Reconcile.Timeout (Running items) to avoid ambiguity in Tempo queries.
                // Spans only fire when actual work happens — idle cycles return early above.
                using var dispatchedTimeoutActivity = PipelineTelemetry.ActivitySource.StartActivity("Reconcile.DispatchedTimeout");
                dispatchedTimeoutActivity?.SetTag(WorkItemIdTag, item.Id);
                dispatchedTimeoutActivity?.SetTag(AgentSelectorTag, item.AgentSelector ?? "");

                await _workItemClient.PostStatusAsync(item.Id, new WorkItemStatusUpdate
                {
                    Status = nameof(WorkItemStatus.Failed),
                    ErrorMessage = $"No live K8s Job found {DispatchedWithoutJobTimeoutSeconds}s after dispatch",
                    FailureReason = nameof(FailureReason.Timeout)
                }, ct);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Failed to post Failed status for orphaned Dispatched WorkItem {Id}", item.Id);
            }
        }
    }

    /// <summary>
    /// Orphan cleanup: deletes K8s Jobs that have no matching active WorkItem.
    /// This handles stale terminal jobs and any other orphaned jobs.
    /// Does NOT post a status update (work item is already in terminal state or never existed).
    /// A Job whose pod still runs after its run ended is kept for <see cref="PodExitGrace"/>, so the pod can exit by
    /// itself: deleting the Job frees the run's slot at once, while its pod still occupies the node.
    /// The job list is fetched once per poll cycle by <see cref="ReconciliationService"/> and
    /// shared across this method, <see cref="ReconcileOnceAsync"/>, and
    /// <see cref="EnforceDispatchedTimeoutAsync"/> to avoid redundant Kubernetes API calls.
    /// </summary>
    public async Task CleanupOrphansAsync(V1JobList jobs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(jobs);
        IReadOnlyList<ActiveWorkItemDto> activeItems;

        try
        {
            // Pass olderThanSeconds=0 to get ALL active (Dispatched+Running) work items regardless of age.
            // This builds the "active" set used to exclude Jobs from orphan deletion — we never want to
            // delete a Job that has a corresponding active WorkItem, even a brand-new one.
            activeItems = await _workItemClient.GetActiveAsync(0, ct: ct);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to fetch data for orphan cleanup; skipping");
            return;
        }

        var activeIds = activeItems.Select(i => i.Id).ToHashSet();
        var podExitWaits = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);

        foreach (var job in jobs.Items ?? [])
        {
            if (ct.IsCancellationRequested) break;

            // Chat jobs are managed by ChatJobDispatcher, not by work items.
            // They carry caa/chat-session-id and must never be deleted by orphan cleanup.
            if (job.Metadata?.Labels?.ContainsKey(AgentJobSnapshot.ChatSessionIdLabel) == true)
                continue;

            var workItemId = ParseWorkItemId(job);
            if (workItemId.HasValue && activeIds.Contains(workItemId.Value))
                continue; // job has a live work item — skip

            var jobName = job.Metadata?.Name;
            if (string.IsNullOrEmpty(jobName)) continue;

            if (IsWaitingForPodExit(job, jobName, workItemId, podExitWaits) || IsWithinOrphanRetentionWindow(job, jobName)) continue;

            await DeleteOrphanJobAsync(jobName, workItemId, ct);
        }

        _podExitWaits = podExitWaits;
    }

    // ─── Private helpers ──────────────────────────────────────────────────────

    private bool IsTimedOut(ActiveWorkItemDto item)
    {
        // Only time out Running items here; Dispatched items are handled by EnforceDispatchedTimeoutAsync
        if (item.Status != WorkItemStatus.Running) return false;

        // Guard: skip items with a zero or negative TimeoutSeconds.
        // Post-migration #2405 and post-insert-guard (issue #2745) all rows have a positive value.
        // Items with TimeoutSeconds <= 0 are pre-migration rows or rows written before the guard
        // was deployed. With effectiveTimeoutSeconds=0, any Running item older than
        // TimeoutCanaryMinAgeSeconds (60s) would be immediately force-failed (executionAge >= 0
        // is always true). Skip instead — these items rely on orphan cleanup and
        // EnforceDispatchedTimeoutAsync for recovery.
        if (item.TimeoutSeconds <= 0) return false;

        var ageResult = ResolveExecutionAge(item);

        // ResolveTimeoutAction is a pure function: it decides Skip vs Enforce from the
        // already-computed execution age and the per-item threshold. No I/O or dispatch.
        return ResolveTimeoutAction(ageResult, item.TimeoutSeconds) != TimeoutAction.Skip;
    }

    private async Task FailTimedOutItemAsync(ActiveWorkItemDto item, CancellationToken ct)
    {
        try
        {
            // Emit a Reconcile.Timeout span for each item that is actually timed out.
            // Spans only fire when enforcement happens — idle cycles with no timed-out items
            // never reach this path (all items are skipped by the guards in IsTimedOut).
            using var timeoutActivity = PipelineTelemetry.ActivitySource.StartActivity("Reconcile.Timeout");
            timeoutActivity?.SetTag(WorkItemIdTag, item.Id);
            timeoutActivity?.SetTag(AgentSelectorTag, item.AgentSelector ?? "");
            timeoutActivity?.SetTag("timeout_seconds", item.TimeoutSeconds);

            await _workItemClient.PostStatusAsync(item.Id, new WorkItemStatusUpdate
            {
                Status = nameof(WorkItemStatus.Failed),
                ErrorMessage = $"Agent timeout after {item.TimeoutSeconds}s",
                FailureReason = "Timeout"
            }, ct);

            var jobName = await ResolveJobNameAsync(item, ct);

            _agentTimeouts.Add(1,
                new KeyValuePair<string, object?>(AgentSelectorTag, item.AgentSelector ?? ""));

            if (jobName is not null)
                await KubernetesJobDeleteHelper.TryDeleteJobAsync(
                    _k8sClient, jobName, _options.Namespace, _log,
                    "ReconciliationLoop: timeout cleanup", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "Failed to process timeout for WorkItem {Id}", item.Id);
        }
    }

    /// <summary>
    /// Whether the Job of a run (<paramref name="workItemId"/> is set) that is not active any more still has a pod within
    /// <see cref="PodExitGrace"/>. Records the wait in <paramref name="podExitWaits"/>, also once it is over, so a
    /// failed delete is retried at the next cycle.
    /// </summary>
    private bool IsWaitingForPodExit(V1Job job, string jobName, Guid? workItemId, Dictionary<string, DateTimeOffset> podExitWaits)
    {
        if (workItemId is null || job.Status?.Active is not > 0) return false;

        var now = _timeProvider.GetUtcNow();
        var since = _podExitWaits.GetValueOrDefault(jobName, now);
        podExitWaits[jobName] = since;

        var waited = now - since;
        if (waited >= PodExitGrace) return false;

        _log.Debug("Keeping K8s Job {JobName} without an active work item: its pod still runs (waited {Waited}s of {Grace}s)",
            jobName, (int)waited.TotalSeconds, (int)PodExitGrace.TotalSeconds);
        return true;
    }

    private bool IsWithinOrphanRetentionWindow(V1Job job, string jobName)
    {
        // Respect a minimum retention window before deleting orphaned/stale jobs.
        // This lets kubectl logs remain readable after a job completes/fails
        // and prevents the orphan sweep from racing with the K8s TTL controller.
        // A job with no StartTime yet is brand-new (the K8s job controller has not had its
        // first sync), NOT "never started properly" — its WorkItem may still be committing
        // Pending → Dispatched. CreationTimestamp covers this window: it is set by the API
        // server at object-creation time (1s resolution), providing the same 600s protection
        // as StartTime. Jobs with no timestamps at all (hand-built objects) have no anchor
        // and are deleted immediately.
        var completionTime = job.Status?.CompletionTime
            ?? job.Status?.StartTime              // fallback: use start time if no completion recorded
            ?? job.Metadata?.CreationTimestamp;   // fallback: brand-new job whose startTime not yet set
        const int LogRetentionSeconds = 600; // 10 minutes
        if (completionTime.HasValue &&
            (DateTimeOffset.UtcNow - new DateTimeOffset(completionTime.Value, TimeSpan.Zero)).TotalSeconds < LogRetentionSeconds)
        {
            _log.Debug("Skipping orphan/stale K8s Job {JobName} — completed/created {Age}s ago, within {Retention}s retention window",
                jobName,
                (int)(DateTimeOffset.UtcNow - new DateTimeOffset(completionTime.Value, TimeSpan.Zero)).TotalSeconds,
                LogRetentionSeconds);
            return true;
        }

        return false;
    }

    private async Task DeleteOrphanJobAsync(string jobName, Guid? workItemId, CancellationToken ct)
    {
        // Determine orphan reason for the log so debugging doesn't require re-running
        var orphanReason = !workItemId.HasValue
            ? "no caa/work-item-id label"
            : $"workItem {workItemId.Value} not in active set (terminal or missing)";

        _log.Information("Deleting orphan/stale K8s Job {JobName} (reason={OrphanReason})", jobName, orphanReason);
        // Emit Reconcile.OrphanCleanup per job actually deleted (not per idle cycle iteration).
        using var orphanActivity = PipelineTelemetry.ActivitySource.StartActivity("Reconcile.OrphanCleanup");
        orphanActivity?.SetTag("job_name", jobName);
        orphanActivity?.SetTag("orphan_reason", orphanReason);
        if (workItemId.HasValue)
            orphanActivity?.SetTag(WorkItemIdTag, workItemId.Value);
        await KubernetesJobDeleteHelper.TryDeleteJobAsync(
            _k8sClient, jobName, _options.Namespace, _log,
            "ReconciliationLoop: orphan cleanup", ct);
    }

    /// <summary>
    /// Computes the execution age for <paramref name="item"/> and classifies it as
    /// <see cref="WithinGrace"/>, <see cref="CanaryViolation"/>, or <see cref="Enforceable"/>.
    /// <para>
    /// <b>Side effects (intentional):</b> this method records
    /// <c>_timeoutExecutionAge</c> (histogram) and, on a canary violation,
    /// <c>_timeoutCanaryViolations</c> (counter). These side effects are deliberately
    /// placed here — not at the call site — to preserve the invariant that the
    /// grace-window skip path records <em>no</em> metrics (an item silently deferred
    /// within the grace window must not pollute the INV-001 canary signal).
    /// Do NOT move the metric calls to the caller.
    /// </para>
    /// </summary>
    private ExecutionAgeResult ResolveExecutionAge(ActiveWorkItemDto item)
    {
        double executionAgeSeconds;

        if (item.DispatchedAt.HasValue)
        {
            executionAgeSeconds = (DateTimeOffset.UtcNow - item.DispatchedAt.Value).TotalSeconds;
        }
        else
        {
            // DispatchedAt is null (e.g. a write failure on the claim path).
            // Use CreatedAt as a fallback timeout anchor after a configurable grace window.
            // Items within the grace window are silently skipped (return WithinGrace) WITHOUT
            // recording metrics or incrementing the canary counter — the canary metric signals
            // INV-001 (wrong timestamp anchor bugs), not expected grace-window deferrals. Firing
            // it here would pollute the signal and mask real bugs.
            // Items beyond the grace window are escalated: CreatedAt becomes the age anchor
            // and a Warning is emitted so operators can identify stuck items.
            var createdAgeSeconds = item.CreatedAt.HasValue
                ? (DateTimeOffset.UtcNow - item.CreatedAt.Value).TotalSeconds
                // NOTE (issue #3243): null CreatedAt silently defers enforcement indefinitely — same
                // class of bug as the original null DispatchedAt issue. The 0.0 fallback causes
                // the grace-window check below to always fire and the item is permanently skipped
                // with no log or metric. In production, CreatedAt should always be non-null
                // (WorkItemEntity.CreatedAt is a non-null column), but if a backfill is missed or
                // the DTO is constructed without the field the item becomes permanently stuck.
                // At minimum emit a Log.Warning here so operators can detect the condition.
                // (Correctness review finding)
                : 0.0; // null CreatedAt (pre-dates this field in test code) → treat as just created

            // NOTE (issue #3243): strict less-than (<) means an item with createdAgeSeconds exactly
            // equal to NullDispatchedAtGraceWindowSeconds is skipped for another full cycle.
            // The requirement states "older than the grace window is force-failed", so the
            // boundary condition (age == graceWindow) should proceed to enforcement. Because
            // createdAgeSeconds is a double, exact equality is extremely rare in practice, but
            // semantically the condition should be <= to match the stated requirement boundary.
            // (Correctness review finding)
            if (createdAgeSeconds < _options.NullDispatchedAtGraceWindowSeconds)
            {
                // Within grace window — skip without recording any metrics.
                return new WithinGrace();
            }

            // Grace window expired — use CreatedAt as fallback timeout anchor.
            _log.Warning(
                "WorkItem {Id} has null DispatchedAt and CreatedAt is {Age:F0}s old (>{Grace}s grace window) — using CreatedAt as timeout anchor",
                item.Id, createdAgeSeconds, _options.NullDispatchedAtGraceWindowSeconds);
            executionAgeSeconds = createdAgeSeconds;
        }

        _timeoutExecutionAge.Record(executionAgeSeconds,
            new KeyValuePair<string, object?>(AgentSelectorTag, item.AgentSelector ?? ""));

        // Canary guard: if age is suspiciously low the timeout anchor is wrong (INV-001).
        // Skip enforcement for this sweep — the item will be re-evaluated next cycle.
        if (executionAgeSeconds < TimeoutCanaryMinAgeSeconds)
        {
            _log.Warning("WorkItem {Id} timeout canary violation: execution age {AgeSeconds:F1}s < {MinAge}s — skipping enforcement",
                item.Id, executionAgeSeconds, TimeoutCanaryMinAgeSeconds);
            _timeoutCanaryViolations.Add(1,
                new KeyValuePair<string, object?>(AgentSelectorTag, item.AgentSelector ?? ""));
            return new CanaryViolation();
        }

        return new Enforceable(executionAgeSeconds);
    }

    /// <summary>
    /// Pure, side-effect-free function that decides whether to enforce a timeout for a work item,
    /// given an already-computed <see cref="ExecutionAgeResult"/> and the item's per-item timeout.
    /// </summary>
    /// <param name="ageResult">
    /// The execution-age classification returned by <see cref="ResolveExecutionAge"/>.
    /// <see cref="WithinGrace"/> and <see cref="CanaryViolation"/> both map to <see cref="TimeoutAction.Skip"/>.
    /// </param>
    /// <param name="timeoutSeconds">
    /// The per-item timeout in seconds (<see cref="ActiveWorkItemDto.TimeoutSeconds"/>).
    /// Callers must already have validated that this is positive before calling this method.
    /// </param>
    /// <returns>
    /// <see cref="TimeoutAction.Enforce"/> when <paramref name="ageResult"/> is
    /// <see cref="Enforceable"/> and its age has reached or exceeded <paramref name="timeoutSeconds"/>;
    /// <see cref="TimeoutAction.Skip"/> in all other cases.
    /// </returns>
    /// <remarks>
    /// <para>
    /// Boundary semantics: the condition is <c>ageSeconds &gt;= timeoutSeconds</c>, so an item at
    /// exactly the threshold is considered timed out.  This is consistent with the strict-less-than
    /// guard previously inlined in <c>EnforceTimeoutsAsync</c>:
    /// <c>if (enforceable.AgeSeconds &lt; item.TimeoutSeconds) continue;</c>
    /// means "skip when age is strictly less than threshold", i.e. enforce at equality.
    /// </para>
    /// <para>
    /// NOTE (issue #3243): at <c>TimeoutSeconds == 60</c> (the canary minimum), the canary guard
    /// (<c>executionAgeSeconds &lt; 60</c>) and this boundary (<c>ageSeconds &gt;= 60</c>) share the
    /// same threshold. An item with an age of exactly 60s was not blocked by the canary guard
    /// (which returns <see cref="Enforceable"/>) and will immediately be enforced. This is a known
    /// gap in the canary design when short per-project timeouts equal the canary minimum.
    /// </para>
    /// </remarks>
    internal static TimeoutAction ResolveTimeoutAction(ExecutionAgeResult ageResult, int timeoutSeconds)
    {
        if (ageResult is not Enforceable enforceable)
            return TimeoutAction.Skip;

        // Enforce when age has reached or exceeded the configured threshold.
        // Strict-less-than means equality (age == timeoutSeconds) triggers enforcement.
        return enforceable.AgeSeconds >= timeoutSeconds
            ? TimeoutAction.Enforce
            : TimeoutAction.Skip;
    }

    /// <summary>
    /// Resolves the K8s Job name for a work item that is being timed out.
    /// <para>
    /// When <see cref="ActiveWorkItemDto.K8sJobName"/> is stored, it is returned directly.
    /// When it is <c>null</c> (legacy work items created before the field was persisted),
    /// the Job is resolved by querying the label selector <c>caa/work-item-id={item.Id}</c>.
    /// If no Job is found, returns <c>null</c> — the caller must skip deletion.
    /// </para>
    /// </summary>
    private async Task<string?> ResolveJobNameAsync(ActiveWorkItemDto item, CancellationToken ct)
    {
        // Fast path: stored name is known — use it directly.
        // The API's DispatchLifecycleService uses "caa-{first8hex}" (ForBrain) while the old
        // job-controller path used "caa-agent-{first11hex}" (ForWorkItem, removed in #2322).
        // Using the stored name avoids recomputing the wrong format.
        if (item.K8sJobName is not null)
            return item.K8sJobName;

        // Legacy path: K8sJobName was not persisted at dispatch time.
        // Resolve the actual running Job via label selector — the same approach CleanupOrphansAsync
        // uses. If no Job is found (already cleaned up or never started), return null to skip deletion.
        V1JobList labelJobs;
        try
        {
            labelJobs = await _k8sClient.ListJobsAsync(
                _options.Namespace,
                $"{AgentJobSnapshot.WorkItemIdLabel}={item.Id}",
                ct);
        }
        catch (Exception labelEx)
        {
            _log.Warning(labelEx, "Failed to resolve K8s Job name via label selector for WorkItem {Id} — skipping deletion", item.Id);
            labelJobs = new V1JobList { Items = [] };
        }

        // V1JobList.Items can be null when the K8s API returns an empty result
        // without the "items" field in the JSON body (the KubernetesClient deserialiser
        // leaves Items null rather than an empty list in that case). Use
        // (labelJobs.Items ?? []).FirstOrDefault() here to avoid a NullReferenceException
        // on a successful call that returns null Items. The catch above only guards the
        // exception path; a null Items on a successful response bypasses it entirely.
        var resolved = (labelJobs.Items ?? []).FirstOrDefault();
        if (resolved?.Metadata?.Name is null)
        {
            _log.Warning("WorkItem {Id} timed out but no K8s Job found via label selector caa/work-item-id={WorkItemId} — job already deleted or never started",
                item.Id, item.Id);
            return null;
        }

        return resolved.Metadata.Name;
    }

    private async Task HandleJobAsync(V1Job job, CancellationToken ct)
    {
        var workItemId = ParseWorkItemId(job);
        if (!workItemId.HasValue) return;

        // Skip WorkItems already reconciled in this leadership term to avoid redundant
        // PostStatusAsync calls and misleading log lines during the K8s job retention window.
        if (_reconciledTerminalIds.Contains(workItemId.Value)) return;

        var phase = GetJobPhase(job);

        // A pod that failed while the Job retries (or before it succeeded) is recorded nowhere else.
        // A Job that ended Failed is skipped: ClassifyJobFailureAsync already reports its last pod.
        if ((job.Status?.Failed ?? 0) > 0 && phase != KubernetesJobConditions.JobPhaseFailed)
            await RecordFailedAgentPodsAsync(job, workItemId.Value, ct);

        switch (phase)
        {
            case JobPhaseSucceeded:
                if (await HandleJobCompletedAsync(workItemId.Value, job, JobPhaseSucceeded, null, null, null, ct))
                    _reconciledTerminalIds.Add(workItemId.Value);
                break;
            case KubernetesJobConditions.JobPhaseFailed:
                {
                    var (failureReason, errorMsg, podLogTail) = await ClassifyJobFailureAsync(workItemId.Value, job, ct);
                    // Emit Reconcile.JobFailed ONLY for the failed path (not for Succeeded).
                    // Placed here in case KubernetesJobConditions.JobPhaseFailed: rather than inside HandleJobCompletedAsync
                    // because HandleJobCompletedAsync is called for both Succeeded and Failed phases.
                    using var jobFailedActivity = PipelineTelemetry.ActivitySource.StartActivity("Reconcile.JobFailed");
                    jobFailedActivity?.SetTag(WorkItemIdTag, workItemId.Value);
                    jobFailedActivity?.SetTag("failure_reason", failureReason);
                    if (await HandleJobCompletedAsync(workItemId.Value, job, KubernetesJobConditions.JobPhaseFailed, failureReason, errorMsg, podLogTail, ct))
                        _reconciledTerminalIds.Add(workItemId.Value);
                    break;
                }
                // Active/Unknown/Pending — no action needed
        }
    }

    /// <summary>
    /// Maps a Job that Kubernetes marked Failed to the work item's failure reason and message.
    /// The agent records every run outcome itself, so a failed Job only means its pods gave out:
    /// <list type="bullet">
    ///   <item>WorkItem still <c>Dispatched</c>: no agent ever claimed it — <c>InfrastructureFailure</c> (issue #2956).</item>
    ///   <item>Job condition reason <c>DeadlineExceeded</c>: <c>activeDeadlineSeconds</c> fired — <c>Timeout</c>.</item>
    ///   <item>Otherwise every counted pod failed (crash or OOM; drains and evictions are not counted,
    ///     see <see cref="JobSpecBuilder"/>) — <c>ExitCodeFailure</c>, with the last pod's termination
    ///     in the message so the operator can tell an OOM from a crash.</item>
    /// </list>
    /// </summary>
    private async Task<(string FailureReason, string? ErrorMessage, IReadOnlyList<string>? PodLogTail)> ClassifyJobFailureAsync(
        Guid workItemId, V1Job job, CancellationToken ct)
    {
        var condition = job.Status?.Conditions?.FirstOrDefault(c => c.Type == KubernetesJobConditions.JobPhaseFailed && c.Status == KubernetesJobConditions.ConditionTrue);

        try
        {
            if (await _workItemClient.GetStatusAsync(workItemId, ct) == WorkItemStatus.Dispatched)
                return (nameof(FailureReason.InfrastructureFailure), condition?.Message, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "ClassifyJobFailureAsync: failed to query status for WorkItem {WorkItemId}, classifying from the Job alone", workItemId);
        }

        if (condition?.Reason == JobReasonDeadlineExceeded)
            return (nameof(FailureReason.Timeout), condition.Message, null);

        var (lastPodDescription, lastPodName) = await DescribeLastFailedPodAsync(job, ct);
        var message = string.Join(" ", new[] { condition?.Message, lastPodDescription }.Where(s => !string.IsNullOrEmpty(s)));

        IReadOnlyList<string>? podLogTail = null;
        if (lastPodName is not null)
        {
            try
            {
                var raw = await _k8sClient.ReadPodLogTailAsync(lastPodName, _options.Namespace, JobSpecBuilder.AgentContainerName, 100, ct);
                // NOTE: [WARNING] The raw pod log is transmitted to the API unsanitized. Sanitization
                // (SanitizePodLogTail) only runs server-side after full receipt. If the Job Controller
                // communicates with the API over plain HTTP (Kubernetes cluster default without a service
                // mesh), or if request-body logging middleware is enabled on the API, any secrets present
                // in the pod log (e.g. GITHUB_TOKEN, AWS_ACCESS_KEY_ID) would be visible in plaintext in
                // the HTTP request body before masking applies. Mitigations: (a) enforce TLS between the
                // Job Controller and the API (service mesh or explicit cert), or (b) move sanitization to
                // the Job Controller side before PostStatusAsync. See security review finding [WARNING] #1.
                var lines = raw.Split('\n')
                    .Select(l => l.TrimEnd('\r'))
                    .ToList();
                // Drop empty trailing lines
                while (lines.Count > 0 && string.IsNullOrEmpty(lines[^1]))
                    lines.RemoveAt(lines.Count - 1);
                if (lines.Count > 0)
                    podLogTail = lines;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warning(ex, "Failed to read the log of pod {PodName}; the failure has no pod log", lastPodName);
            }
        }

        return (nameof(FailureReason.ExitCodeFailure), message.Length > 0 ? message : null, podLogTail);
    }

    /// <summary>
    /// Describes how the Job's most recent failed agent container ended, e.g.
    /// "Last pod caa-1234abcd-x7k2p: OOMKilled (exit code 137).". Best effort: returns null when the
    /// pods cannot be listed or none has a failed agent container.
    /// Also returns the pod name so the caller can read its logs without listing pods again.
    /// </summary>
    private async Task<(string? Description, string? PodName)> DescribeLastFailedPodAsync(V1Job job, CancellationToken ct)
    {
        var jobName = job.Metadata?.Name;
        if (string.IsNullOrEmpty(jobName)) return (null, null);

        try
        {
            var pods = await _k8sClient.ListPodsAsync(_options.Namespace, $"batch.kubernetes.io/job-name={jobName}", ct);
            var lastFailed = (pods?.Items ?? [])
                .Where(p => AgentTermination(p) is { ExitCode: not 0 })
                .MaxBy(p => AgentTermination(p)!.FinishedAt);
            if (lastFailed is null) return (null, null);

            var terminated = AgentTermination(lastFailed)!;
            var podName = lastFailed.Metadata?.Name;
            var description = $"Last pod {podName}: {terminated.Reason ?? "Error"} (exit code {terminated.ExitCode}).";
            return (description, podName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Failed to list the pods of K8s Job {JobName}; the failure message has no pod detail", jobName);
            return (null, null);
        }
    }

    /// <summary>
    /// Logs and counts each failed agent container of a Job that has not failed as a whole, once per pod, so the
    /// reason a pod was replaced (e.g. OOMKilled) survives the pod. Best effort: a listing error is logged and the
    /// next cycle tries again.
    /// </summary>
    private async Task RecordFailedAgentPodsAsync(V1Job job, Guid workItemId, CancellationToken ct)
    {
        var jobName = job.Metadata?.Name;
        if (string.IsNullOrEmpty(jobName)) return;

        V1PodList? pods;
        try
        {
            pods = await _k8sClient.ListPodsAsync(_options.Namespace, $"batch.kubernetes.io/job-name={jobName}", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Failed to list the pods of K8s Job {JobName}; its failed pods are not recorded this cycle", jobName);
            return;
        }

        foreach (var pod in pods?.Items ?? [])
        {
            var podName = pod.Metadata?.Name;
            var terminated = AgentTermination(pod);
            if (string.IsNullOrEmpty(podName) || terminated is null || terminated.ExitCode == 0)
                continue;

            if (_recordedFailedPods.Count >= MaxRecordedFailedPods)
                _recordedFailedPods.Clear();
            if (!_recordedFailedPods.Add(podName))
                continue;

            var reason = terminated.Reason ?? "Error";
            _log.Warning(
                "Agent pod {PodName} of K8s Job {JobName} (WorkItem {WorkItemId}) failed: {PodFailureReason} (exit code {ExitCode})",
                podName, jobName, workItemId, reason, terminated.ExitCode);
            _agentPodFailures.Add(1, new KeyValuePair<string, object?>("reason", reason));
        }
    }

    private static V1ContainerStateTerminated? AgentTermination(V1Pod pod) =>
        pod.Status?.ContainerStatuses?.FirstOrDefault(s => s.Name == JobSpecBuilder.AgentContainerName)?.State?.Terminated;

    /// <summary>
    /// Posts a terminal status update for a completed K8s Job and records telemetry.
    /// Returns <c>true</c> if <see cref="IPipelineApiWorkItemClient.PostStatusAsync"/>
    /// succeeded (the caller should then cache the WorkItem ID to suppress duplicate posts on
    /// subsequent reconciliation cycles), or <c>false</c> if it threw.
    /// <para>
    /// NOTE: a <c>false</c> return does NOT always mean the caller must retry. If PostStatusAsync
    /// returned 400 (rejected transition), this method conditionally caches the WorkItem ID in
    /// <c>_reconciledTerminalIds</c> before returning <c>false</c>:
    /// <list type="bullet">
    ///   <item>If the WorkItem is already terminal (Succeeded/Failed/Cancelled) or not found (null),
    ///     the ID is cached so the caller does NOT retry — the transition was definitively rejected.</item>
    ///   <item>If the WorkItem is in a non-terminal state (Pending/Dispatched/Running), the ID is
    ///     NOT cached so the next reconciliation cycle retries — the 400 was a race condition (e.g.
    ///     K8s job completed before the dispatch path committed the Dispatched status write).</item>
    ///   <item>If the follow-up <see cref="IPipelineApiWorkItemClient.GetStatusAsync"/> call itself
    ///     throws, the ID is NOT cached (conservative — retry next cycle).</item>
    /// </list>
    /// The caller must NOT double-cache (add to <c>_reconciledTerminalIds</c>) when this method
    /// returns <c>false</c> — that is handled inside this method for the caching branch.
    /// Only non-400 exceptions leave the ID fully uncached (caller's retry on next cycle is correct).
    /// </para>
    /// </summary>
    private async Task<bool> HandleJobCompletedAsync(
        Guid workItemId,
        V1Job job,
        string status,
        string? failureReason,
        string? errorMessage,
        IReadOnlyList<string>? podLogTail,
        CancellationToken ct)
    {
        var succeeded = false;
        try
        {
            var transitioned = await _workItemClient.PostStatusAsync(workItemId, new WorkItemStatusUpdate
            {
                Status = status,
                FailureReason = failureReason,
                ErrorMessage = errorMessage,
                PodLogTail = podLogTail
            }, ct);

            // A real transition (200) and an idempotent no-op on an already-terminal item (204) both
            // mean "handled, don't retry". The agent records its own outcome before its pod ends, so
            // the no-op is the normal case and only a real transition is logged as marking the item.
            // Metrics are recorded by the API's WorkItemStatusTransitionService (issues #2802, #2967).
            if (transitioned)
                _log.Information("WorkItem {Id} marked {Status} from K8s Job {Job}", workItemId, status, job.Metadata?.Name);
            else
                _log.Debug("WorkItem {Id} already terminal; K8s Job {Job} ended {Status}", workItemId, job.Metadata?.Name, status);
            succeeded = true;
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.BadRequest)
        {
            // A 400 response means the API rejected this transition. Whether to cache the WorkItem
            // ID (suppress future retries) depends on the WorkItem's current state:
            //
            //   • Non-terminal (Pending/Dispatched/Running): do NOT cache — this is a race condition
            //     where the K8s job completed before the dispatch path committed the Dispatched
            //     status write. The next reconciliation cycle should retry (issue #3041).
            //   • Terminal (Succeeded/Failed/Cancelled) or not found (null): cache as before —
            //     the rejection is definitive and retrying would always produce the same result.
            //   • GetStatusAsync throws: do NOT cache (conservative) — retry next cycle.
            WorkItemStatus? currentStatus = null;
            try
            {
                currentStatus = await _workItemClient.GetStatusAsync(workItemId, ct);
            }
            catch (Exception statusEx) when (statusEx is not OperationCanceledException)
            {
                _log.Warning(statusEx,
                    "HandleJobCompletedAsync: completion POST for WorkItem {WorkItemId} rejected (400) " +
                    "and follow-up GetStatusAsync also failed — not caching, will retry next cycle.",
                    workItemId);
                return false;
            }

            // NOTE: [WARNING] `Running` is included in the non-terminal (no-cache) set alongside
            // Pending and Dispatched, but the issue requirements explicitly enumerate only
            // Pending and Dispatched as the pre-Running states that must not be cached.
            // Running→Succeeded and Running→Failed are valid transitions; a 400 for a Running
            // WorkItem may indicate a concurrent completion rather than the pre-dispatch race
            // described in the issue. Including Running here is "defensive" but is outside the
            // stated scope and could cause an infinite retry if the API consistently rejects a
            // terminal POST for a Running item. Consider restricting to Pending/Dispatched only.
            var isNonTerminal = currentStatus is WorkItemStatus.Pending
                or WorkItemStatus.Dispatched
                or WorkItemStatus.Running;

            if (isNonTerminal)
            {
                _log.Warning( // NOSONAR S6667 — expected 400, retried next cycle; the message says so
                    "HandleJobCompletedAsync: completion POST for WorkItem {WorkItemId} rejected (400) — " +
                    "WorkItem is in pre-Running state {CurrentStatus}, not caching. Will retry next cycle.",
                    workItemId, currentStatus);
                return false;
            }

            // Terminal or null (item cleaned up) — cache to prevent redundant retries.
            _log.Warning(
                "HandleJobCompletedAsync: completion POST for WorkItem {WorkItemId} rejected (400) — " +
                "WorkItem status is {CurrentStatus} (terminal or not found). Caching to prevent retry.",
                workItemId, currentStatus);
            _reconciledTerminalIds.Add(workItemId);
            return false;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error(ex, "Failed to post status {Status} for WorkItem {Id}", status, workItemId);
        }

        return succeeded;
    }

    private static Guid? ParseWorkItemId(V1Job job)
    {
        var labels = job.Metadata?.Labels;
        if (labels is null || !labels.TryGetValue(AgentJobSnapshot.WorkItemIdLabel, out var idStr))
            return null;

        return Guid.TryParse(idStr, out var id) ? id : null;
    }

    /// <summary>
    /// Only the Job's own terminal conditions are final. Pod counters are not: between a failed
    /// pod and its replacement the Job shows Failed &gt; 0 and Active == 0 for the whole backoff
    /// delay, and treating that as final failed the work item and deleted the Job before its
    /// retry pod started.
    /// </summary>
    private static string GetJobPhase(V1Job job)
    {
        var conditions = job.Status?.Conditions ?? [];
        if (conditions.Any(c => c.Type == KubernetesJobConditions.JobPhaseComplete && c.Status == KubernetesJobConditions.ConditionTrue))
            return JobPhaseSucceeded;
        if (conditions.Any(c => c.Type == KubernetesJobConditions.JobPhaseFailed && c.Status == KubernetesJobConditions.ConditionTrue))
            return KubernetesJobConditions.JobPhaseFailed;
        return "Active";
    }
}
