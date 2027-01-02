using System.Globalization;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using Polly.CircuitBreaker;
using Polly.Timeout;

namespace CodingAgent.Pipeline.Services;

public sealed partial class PipelineLoopService
{
    /// <summary>Time limit for putting <c>agent:rework</c> back on a pull request after its review was cancelled.</summary>
    private static readonly TimeSpan ReworkLabelRestoreTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// An item created after the cycle's poll, or shortly before it, is not judged by that poll, because its queue
    /// label may have come back after the poll. Two minutes also cover different clocks of API and Scheduler.
    /// </summary>
    internal static readonly TimeSpan QueueSweepMinimumAge = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Multi-template round-robin loop. Reads config snapshot at cycle start, reconciles
    /// provider cache, polls each enabled template, then dispatches issues fairly.
    /// </summary>
    private async Task RunMultiTemplateLoopAsync(CancellationToken stoppingToken)
    {
        // NOTE [WARNING]: _loopCts is read here without holding _lock. This is safe only because
        // CleanupAsync is the sole disposer of _loopCts and it always runs *after* this method returns.
        // If that ordering ever changes (e.g. a concurrent StopLoop path that disposes _loopCts while
        // this method is still running), CreateLinkedTokenSource will throw ObjectDisposedException.
        // Consider reading _loopCts?.Token under a short lock or snapshotting it in the caller.
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _loopCts?.Token ?? CancellationToken.None);
        var ct = linkedCts.Token;

        while (!_stopRequested && !ct.IsCancellationRequested)
        {
            var snapshot = await SnapshotCycleConfigAsync(ct);
            if (snapshot is null)
            {
                PipelineTelemetry.LoopPolls.Add(1, new KeyValuePair<string, object?>("result", "failure"));
                await DelayOrStop(TestWaitOverride ?? TimeSpan.FromSeconds(5), ct);
                continue;
            }

            // Detect DB-level stop: another pod (or a restart) persisted ClosedLoopAutoStart=false.
            // Calling StopLoop() ensures CleanupAsync fires, IsLoopActive becomes false, and
            // NotifyChange() propagates the stopped state — identical to a direct stop request.
            if (!snapshot.Config.ClosedLoopAutoStart)
            {
                _logger.Information("Pipeline loop stopping — ClosedLoopAutoStart=false read from config");
                StopLoop();
                break;
            }

            try
            {
                if (!await ExecuteCycleAsync(snapshot, stoppingToken, ct))
                    break;
                // CycleCount is incremented inside ExecuteCycleAsync (before DelayOrStop) so
                // that tests waiting on CycleCount >= N observe the increment as soon as dispatch
                // work is done, without waiting for the full poll interval to elapse.
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Host stopping or leadership lost — propagate so the outer catch chain handles it cleanly.
                break;
            }
            catch (Exception ex) when (IsTransientApiFailure(ex))
            {
                // A transient API/connectivity failure escaped ExecuteCycleAsync (e.g. a
                // BrokenCircuitException from an unguarded call inside DispatchFairRoundRobinAsync,
                // or a TimeoutRejectedException from housekeeping's IsPullRequestBehindBaseAsync
                // before the per-PR guard was introduced). Retry in place after a short backoff so
                // the loop stays alive. The explicit delay is REQUIRED: BrokenCircuitException
                // throws instantly (no I/O) and without it we would hot-loop at 100% CPU.
                // Non-transient exceptions (InvalidOperationException, NullReferenceException, etc.)
                // are intentionally NOT caught here — they bubble to ExecuteAsync's fail-fast catch,
                // preserving the deliberate fail-fast design for genuine bugs.
                // TODO: retrying the entire cycle from the top means dispatch (DispatchFairRoundRobinAsync,
                //   which increments ProcessedCount) runs again ~5s after a failure that occurred in
                //   a later phase (e.g. housekeeping). If an issue was dispatched in the partial cycle
                //   (a run created, ProcessedCount+1) before the exception, the retry re-polls and
                //   may attempt to dispatch the same issue again. Double-dispatch is mitigated by two
                //   dedup layers re-evaluated on retry: IsIssueBeingProcessed (live orchestration state)
                //   and a freshly-reloaded ActiveIssueIdentifiers snapshot. The residual risk is a
                //   narrow window between run creation and that run becoming visible to those checks,
                //   and inflated ProcessedCount/FailedCount for the abandoned partial cycle regardless.
                //   Confirm the dedup window is fully closed before removing this note.
                _logger.Warning(ex, "Pipeline loop: transient API failure mid-cycle — backing off and retrying");
                await DelayOrStop(TestWaitOverride ?? TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    /// <summary>
    /// Classifies an exception as a transient API/connectivity failure that should trigger a retry
    /// (return null → the caller waits and re-polls) rather than permanently stopping the loop.
    /// Covers the full failure surface of the <c>AddStandardResilienceHandler</c> pipeline the
    /// Scheduler's API clients are registered with:
    /// <list type="bullet">
    ///   <item><see cref="HttpRequestException"/> — connection refused / DNS / socket errors and non-success status.</item>
    ///   <item><see cref="TimeoutRejectedException"/> — Polly attempt / total-request timeout.</item>
    ///   <item><see cref="BrokenCircuitException"/> — Polly circuit breaker open, raised under a sustained
    ///         outage (e.g. a rolling restart long enough to trip the breaker) — the exact scenario this
    ///         guard exists for, and one that does NOT surface as <see cref="HttpRequestException"/>.</item>
    ///   <item><see cref="TaskCanceledException"/> wrapping a <see cref="TimeoutRejectedException"/>
    ///         — a Polly-mediated timeout surfaced as cancellation. Only matches when
    ///         <see cref="Exception.InnerException"/> is a <see cref="TimeoutRejectedException"/>;
    ///         bare <see cref="TaskCanceledException"/> (e.g. from a provider's own private timeout
    ///         <see cref="System.Threading.CancellationTokenSource"/>) is intentionally excluded so
    ///         genuine provider-internal timeouts propagate and stop the loop rather than being
    ///         silently retried as transient noise. Genuine loop cancellation is peeled off earlier
    ///         by the <c>when (ct.IsCancellationRequested)</c> filter and does not reach this predicate.</item>
    /// </list>
    /// Non-transient exceptions (e.g. <see cref="InvalidOperationException"/>) are intentionally excluded so
    /// genuine bugs still surface as an Error and stop the loop rather than being retried forever.
    /// </summary>
    internal static bool IsTransientApiFailure(Exception ex) => ex is
        HttpRequestException or
        TimeoutRejectedException or
        BrokenCircuitException or
        TaskCanceledException { InnerException: TimeoutRejectedException };

    /// <summary>
    /// Executes a single pipeline loop cycle: poll → circuit-breaker → dispatch → wait.
    /// Returns false if the loop should stop immediately (cancellation or stop requested).
    /// </summary>
    private async Task<bool> ExecuteCycleAsync(CycleSnapshot snapshot, CancellationToken stoppingToken, CancellationToken ct)
    {
        var failuresBefore = BuildTemplateFailureBaseline(snapshot.PollableTemplates);

        var pollStartedAt = DateTimeOffset.UtcNow;
        var (issueQueues, prQueues, decompositionQueues, agentDonePrQueues, agentDonePrTruncated, triageQueues) = await _poller.PollTemplateQueuesAsync(
            snapshot.PollableTemplates, snapshot.Config.ClosedLoopMaxPagesToFetch, _templateStatuses,
            i => CurrentCycleTemplateIndex = i,
            msg => { lock (_lock) { StatusMessage = msg; } },
            NotifyChange,
            ct);

        if (ShouldStop(ct)) return false;

        // Project epics join their executor template's decomposition queue (one round-robin for all epics)
        await _poller.AddProjectEpicsAsync(
            snapshot.Projects, snapshot.TemplateLookup, snapshot.Config.ClosedLoopMaxPagesToFetch, decompositionQueues, ct);

        // Triage issues in a project's epic tracker join the triage queue of the project's triage executor
        await _poller.AddProjectTriagesAsync(
            snapshot.Projects, snapshot.TemplateLookup, snapshot.Config.ClosedLoopMaxPagesToFetch, triageQueues, ct);

        // Pull requests labelled agent:rework, for every template that implements
        var reworkQueues = await _poller.PollReworkQueuesAsync(
            snapshot.PollableTemplates, snapshot.Config.ClosedLoopMaxPagesToFetch, ct);

        if (ShouldStop(ct)) return false;

        EmitCyclePollMetrics(snapshot, failuresBefore, issueQueues, prQueues, decompositionQueues, reworkQueues);

        // Build eligibility maps from already-polled data for use by the queue sweep later.
        // failuresBefore is passed so BuildEligibilityMap / BuildPrEligibilityMap can detect
        // templates that failed (or were rate-limited) *during* this cycle and skip them
        // (fail-open), preventing incorrect cancellation of WorkItems when poll data is stale
        // due to a same-cycle failure.
        var issueEligibleByProvider = BuildEligibilityMap(snapshot.PollableTemplates, issueQueues, failuresBefore, _templateStatuses);
        var prEligibleByProvider = BuildPrEligibilityMap(snapshot.PollableTemplates, prQueues, failuresBefore, _templateStatuses);
        var reworkEligibleByProvider = BuildPrEligibilityMap(snapshot.PollableTemplates, reworkQueues, failuresBefore, _templateStatuses);

        // The review poll leaves rework pull requests out. So a repository whose reworks were not polled keeps its
        // waiting reviews: cancelling one of them could lose both requests.
        foreach (var template in snapshot.PollableTemplates.Where(t =>
                     t.ImplementationEnabled && !reworkEligibleByProvider.ContainsKey(t.RepoProviderId)))
            prEligibleByProvider.Remove(template.RepoProviderId);

        if (await CheckCircuitBreakerAsync(snapshot.EnabledTemplates, snapshot.Config.ClosedLoopMaxConsecutivePollFailures, snapshot.Config.ClosedLoopCircuitBreakerCooldown, ct))
            return true;

        // _dispatcher is null when IDispatchOrchestrationService was not registered (e.g. test environments
        // that exercise the loop lifecycle but not dispatch). Return false so the loop cycle completes cleanly.
        if (_dispatcher is null)
            return false;

        var dispatchResult = await _dispatcher.DispatchFairRoundRobinAsync(
            new DispatchScheduler.DispatchRoundRobinRequest
            {
                PollableTemplates = snapshot.PollableTemplates,
                FlattenedTemplates = snapshot.FlattenedTemplates,
                Config = snapshot.Config,
                MaxRunsPerCycle = snapshot.Config.ClosedLoopMaxRunsPerCycle,
                ActiveIssueIdentifiers = snapshot.ActiveIssueIdentifiers,
                ActiveDecompositionCount = snapshot.ActiveDecompositionCount,
                IssueQueues = issueQueues,
                PrQueues = prQueues,
                DecompositionQueues = decompositionQueues,
                TriageQueues = triageQueues,
                ReworkQueues = reworkQueues,
                ReportStatus = msg => { lock (_lock) { StatusMessage = msg; } },
                ReportIssue = id => CurrentIssueIdentifier = id,
                NotifyChange = NotifyChange
            },
            stoppingToken, ct);

        ProcessedCount += dispatchResult.ProcessedCount;
        FailedCount += dispatchResult.FailedCount;
        CurrentIssueIdentifier = null;

        if (ShouldStop(ct)) return false;
        await RunHousekeepingAsync(snapshot, agentDonePrQueues, agentDonePrTruncated, ct);

        if (ShouldStop(ct)) return false;
        await _labelProvisioner.EnsureAsync(snapshot.PollableTemplates, snapshot.EnabledTemplates, snapshot.Projects, ct);

        if (ShouldStop(ct)) return false;
        if (snapshot.Config.QueueSweepEnabled)
            await SweepPendingWorkItemsAsync(issueEligibleByProvider, prEligibleByProvider, sweepEnabled: true, ct, reworkEligibleByProvider, pollStartedAt);

        if (ShouldStop(ct)) return false;

        lock (_lock) { StatusMessage = $"🔄 Cycle complete. Polling {snapshot.EnabledTemplates.Count} {(snapshot.EnabledTemplates.Count == 1 ? "template" : "templates")} every {(int)snapshot.Config.ClosedLoopPollInterval.TotalSeconds}s."; }
        // Increment CycleCount before NotifyChange and DelayOrStop: OnChange handlers that read it
        // see the completed cycle, and tests waiting on CycleCount >= N observe the increment as soon
        // as the dispatch work is done, without waiting for the full poll interval to elapse.
        // The caller (RunMultiTemplateLoopAsync) no longer increments CycleCount after return.
        Interlocked.Increment(ref _cycleCount);
        NotifyChange();
        await DelayOrStop(snapshot.Config.ClosedLoopPollInterval, ct);
        return true;
    }

    private bool ShouldStop(CancellationToken ct) => _stopRequested || ct.IsCancellationRequested;

    private Dictionary<string, int> BuildTemplateFailureBaseline(IReadOnlyList<PipelineJobTemplate> templates)
    {
        return templates.DistinctBy(t => t.Id).ToDictionary(
            t => t.Id,
            t => _templateStatuses.TryGetValue(t.Id, out var s) ? s.ConsecutiveFailures : 0);
    }

    /// <summary>
    /// Builds a provider-keyed eligibility map from the already-polled issue queues.
    /// The map is used by <see cref="SweepPendingWorkItemsAsync"/> to decide which Pending
    /// WorkItems to cancel.
    /// <para>
    /// Fail-open cases — a template is omitted from the map (its provider will be absent,
    /// causing the sweep to skip WorkItems for that provider) when:
    /// <list type="bullet">
    ///   <item>Its ID is not in <paramref name="issueQueues"/> (template was not polled).</item>
    ///   <item>Its <c>ConsecutiveFailures</c> increased versus <paramref name="failuresBefore"/>
    ///         (it failed during this cycle — poll data is unreliable).</item>
    ///   <item>Its current status has <c>RateLimitResetAt</c> set (rate-limited during this cycle
    ///         OR excluded from <paramref name="pollableTemplates"/> upstream because it was already
    ///         rate-limited at cycle start).</item>
    /// </list>
    /// </para>
    /// </summary>
    // NOTE [WARNING] Test code (via InternalsVisibleTo) can now call Add/Remove on the outer map; the previous IReadOnlyDictionary<> compile-time guard against mutation of the returned container is gone.
    internal static Dictionary<string, HashSet<string>> BuildEligibilityMap(
        IReadOnlyList<PipelineJobTemplate> pollableTemplates,
        Dictionary<string, List<IssueSummary>> issueQueues,
        IReadOnlyDictionary<string, int>? failuresBefore = null,
        IReadOnlyDictionary<string, ConfigStatusSnapshot>? templateStatuses = null)
        => BuildEligibilityMapCore(pollableTemplates, issueQueues, i => i.Identifier, t => t.IssueProviderId, failuresBefore, templateStatuses);

    /// <summary>
    /// Builds a repository-keyed PR eligibility map (keyed by <c>RepoProviderId</c>, the key a review work item carries since #3178) from the already-polled PR queues.
    /// Used by <see cref="SweepPendingWorkItemsAsync"/> to decide which Pending
    /// <see cref="WorkItemTaskType.Review"/> WorkItems to cancel, and, built from the rework queues,
    /// which Pending <see cref="WorkItemTaskType.Rework"/> WorkItems.
    /// <para>
    /// Fail-open cases — a template is omitted from the map (its provider will be absent,
    /// causing the sweep to skip WorkItems for that provider) when:
    /// <list type="bullet">
    ///   <item>Its ID is not in <paramref name="prQueues"/> (template was not polled:
    ///         ReviewEnabled = false for reviews, ImplementationEnabled = false for reworks, repo provider
    ///         not found, or the PR poll threw an exception).
    ///         <c>PollPrQueueAsync</c> and <c>PollReworkQueuesAsync</c> intentionally omit the entry on failure
    ///         so this guard reliably detects both "not polled" and "poll failed".</item>
    ///   <item>Its <c>ConsecutiveFailures</c> increased versus <paramref name="failuresBefore"/>
    ///         (issue polling failed this cycle — poll data may be unreliable).</item>
    ///   <item>Its current status has <c>RateLimitResetAt</c> set (rate-limited during this cycle).</item>
    /// </list>
    /// </para>
    /// <para>
    /// A present-but-empty entry in <paramref name="prQueues"/> means the poll succeeded and
    /// found zero eligible PRs (e.g. all PRs merged/closed since the last cycle). This is treated
    /// as a genuine empty set, not missing data.
    /// </para>
    /// </summary>
    // NOTE [WARNING] Same as BuildEligibilityMap: test code can now Add/Remove on the returned outer map; the IReadOnlyDictionary<> compile-time guard against mutation is gone.
    internal static Dictionary<string, HashSet<string>> BuildPrEligibilityMap(
        IReadOnlyList<PipelineJobTemplate> pollableTemplates,
        Dictionary<string, List<PullRequestSummary>> prQueues,
        IReadOnlyDictionary<string, int>? failuresBefore = null,
        IReadOnlyDictionary<string, ConfigStatusSnapshot>? templateStatuses = null)
        => BuildEligibilityMapCore(pollableTemplates, prQueues, pr => pr.Identifier, t => t.RepoProviderId, failuresBefore, templateStatuses);

    /// <summary>
    /// Shared loop body for <see cref="BuildEligibilityMap"/> and <see cref="BuildPrEligibilityMap"/>.
    /// Builds a provider-keyed eligibility map from an already-polled queue dictionary.
    /// <para>
    /// <paramref name="getIdentifier"/> extracts the eligible-item identifier from each queue element
    /// (e.g. <c>i =&gt; i.Identifier</c> for <see cref="IssueSummary"/>,
    /// <c>pr =&gt; pr.Identifier</c> for <see cref="PullRequestSummary"/>).
    /// </para>
    /// <para>
    /// NOTE [WARNING]: When <paramref name="templateStatuses"/> contains an entry for a template but
    /// <paramref name="failuresBefore"/> does not (or vice versa), the ConsecutiveFailures check inside
    /// <see cref="IsSameEligibilityShouldSkip"/> is skipped and the template is included in the
    /// eligibility map with whatever the queue holds. If a template fails during this cycle
    /// (ConsecutiveFailures incremented) but its ID was never recorded in <paramref name="failuresBefore"/>,
    /// the stale/empty list is treated as a genuine "zero eligible items" set, potentially cancelling
    /// WorkItems for a provider whose poll data is unreliable. In practice <paramref name="failuresBefore"/>
    /// is always built from the same <c>_templateStatuses</c> snapshot before polling, so the two
    /// dictionaries are always in sync — but this is not enforced by the type system.
    /// </para>
    /// <para>
    /// NOTE [WARNING] (PR-specific): The ConsecutiveFailures guard checks the issue-polling failure
    /// counter. A PR-only polling failure (thrown inside <c>PollPrQueueAsync</c>) does NOT increment
    /// ConsecutiveFailures — it just omits the queue entry. When called for PR queues, the absent-key
    /// guard in <see cref="BuildPrEligibilityMap"/> (the <c>TryGetValue</c> check before this method
    /// is invoked) already handles that case correctly. If issue polling also fails in the same cycle,
    /// ConsecutiveFailures increases and <see cref="IsSameEligibilityShouldSkip"/> fires too —
    /// redundant but harmless.
    /// </para>
    /// </summary>
    private static Dictionary<string, HashSet<string>> BuildEligibilityMapCore<T>(
        IReadOnlyList<PipelineJobTemplate> pollableTemplates,
        Dictionary<string, List<T>> queues,
        Func<T, string> getIdentifier,
        Func<PipelineJobTemplate, string> getProviderId,
        IReadOnlyDictionary<string, int>? failuresBefore,
        IReadOnlyDictionary<string, ConfigStatusSnapshot>? templateStatuses)
    {
        var result = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var template in pollableTemplates)
        {
            if (!queues.TryGetValue(template.Id, out var items))
                continue;

            if (IsSameEligibilityShouldSkip(template.Id, failuresBefore, templateStatuses))
                continue;

            AddToEligibilityMap(result, getProviderId(template), items.Select(getIdentifier));
        }
        return result;
    }

    /// <summary>
    /// Returns <c>true</c> when a template should be skipped from eligibility maps because
    /// it was rate-limited or failed during the current cycle (poll data is unreliable).
    /// Called from <see cref="BuildEligibilityMapCore{T}"/>. See the TODO in
    /// <c>BuildEligibilityMapCore&lt;T&gt;</c> for the <c>failuresBefore</c>/<c>templateStatuses</c>
    /// sync caveat.
    /// </summary>
    private static bool IsSameEligibilityShouldSkip(
        string templateId,
        IReadOnlyDictionary<string, int>? failuresBefore,
        IReadOnlyDictionary<string, ConfigStatusSnapshot>? templateStatuses)
    {
        if (templateStatuses is null || !templateStatuses.TryGetValue(templateId, out var status))
            return false;

        if (status.RateLimitResetAt.HasValue)
            return true; // rate-limited during (or before) this cycle — fail open

        if (failuresBefore is not null &&
            failuresBefore.TryGetValue(templateId, out var before) &&
            status.ConsecutiveFailures > before)
            return true; // poll failed during this cycle — fail open

        return false;
    }

    /// <summary>
    /// Unions <paramref name="identifiers"/> into the provider-keyed set for <paramref name="providerId"/>.
    /// Creates the set if it does not yet exist. Shared by build-eligibility-map methods.
    /// </summary>
    private static void AddToEligibilityMap(
        Dictionary<string, HashSet<string>> result,
        string providerId,
        IEnumerable<string> identifiers)
    {
        if (!result.TryGetValue(providerId, out var set))
        {
            set = new HashSet<string>(StringComparer.Ordinal);
            result[providerId] = set;
        }
        foreach (var id in identifiers)
            set.Add(id);
    }

    /// <summary>
    /// Fetches all Pending WorkItems and cancels any whose issue or PR is no longer in the
    /// current cycle's eligibility set.
    /// <list type="bullet">
    ///   <item><see cref="WorkItemTaskType.Implementation"/> — checked against <paramref name="issueEligibleByProvider"/>.</item>
    ///   <item><see cref="WorkItemTaskType.Review"/> — checked against <paramref name="prEligibleByProvider"/>.</item>
    ///   <item><see cref="WorkItemTaskType.Rework"/> — checked against <paramref name="reworkEligibleByProvider"/>; skipped when it is null.</item>
    ///   <item><see cref="WorkItemTaskType.Decomposition"/> and <see cref="WorkItemTaskType.Consolidation"/> — skipped (fail-open).</item>
    ///   <item>Items with <c>InitiatedBy</c> = <see cref="InitiatedByConstants.Manual"/> — skipped (fail-open): manual dispatch bypasses the agent:next gate.</item>
    ///   <item>Young items created after, or within <see cref="QueueSweepMinimumAge"/> before, <paramref name="pollStartedAt"/> — skipped so the next cycle's fresh poll judges them.</item>
    /// </list>
    /// Aborts the entire sweep (without cancelling anything) if <c>GetPendingAsync</c> throws.
    /// Per-item <c>PostStatusAsync</c> failures are handled individually: expected HTTP races
    /// (400/404/409) are logged at Debug level; unexpected failures are logged at Warning and
    /// counted in <see cref="PipelineTelemetry.QueueSweepFailed"/>.
    /// </summary>
    /// <param name="issueEligibleByProvider">Provider-keyed eligibility map for Implementation items from <see cref="BuildEligibilityMap"/>.</param>
    /// <param name="prEligibleByProvider">Repository-keyed eligibility map (keyed by repository provider ID) for Review items from <see cref="BuildPrEligibilityMap"/>.</param>
    /// <param name="sweepEnabled">
    /// Must be <c>true</c> for the sweep to run. Pass <see cref="PipelineConfiguration.QueueSweepEnabled"/>
    /// here; the parameter is explicit (rather than reading config inside the method) so the
    /// <c>QueueSweepEnabled = false</c> guard can be unit-tested without wiring a full cycle.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="reworkEligibleByProvider">Repository-keyed eligibility map for Rework items, built by <see cref="BuildPrEligibilityMap"/> from the rework queues.</param>
    /// <param name="pollStartedAt">When this cycle's poll started; items younger than <see cref="QueueSweepMinimumAge"/> relative to it are not judged.</param>
    internal async Task SweepPendingWorkItemsAsync(
        IReadOnlyDictionary<string, HashSet<string>> issueEligibleByProvider,
        IReadOnlyDictionary<string, HashSet<string>> prEligibleByProvider,
        bool sweepEnabled,
        CancellationToken ct,
        IReadOnlyDictionary<string, HashSet<string>>? reworkEligibleByProvider = null,
        DateTimeOffset? pollStartedAt = null)
    {
        if (!sweepEnabled) return;
        if (_workItemClient is null) return;

        var pending = await FetchPendingBatchAsync(ct);
        if (pending is null) return; // fetch failed — logged inside FetchPendingBatchAsync, abort sweep

        foreach (var item in pending)
        {
            // Manual dispatch (drawers, Work backlog, re-dispatch) bypasses the loop's agent:next gate on purpose, so the
            // agent:next poll cannot judge it. A held manual item must keep waiting (spec 056 DD12); the operator removes
            // it on the Work page.
            if (IsOutsideThePoll(item, pollStartedAt))
            {
                _queueSweepSkipped.Add(1);
                continue;
            }

            // Determine which eligibility map to use based on TaskType.
            // Consolidation and Decomposition are skipped (fail-open): their complete eligibility
            // source is not built this cycle, so cancelling them would be incorrect.
            IReadOnlyDictionary<string, HashSet<string>> map;
            string itemKind;
            switch (item.TaskType)
            {
                case WorkItemTaskType.Implementation:
                    map = issueEligibleByProvider;
                    itemKind = "issue";
                    break;
                case WorkItemTaskType.Review:
                    map = prEligibleByProvider;
                    itemKind = "PR";
                    break;
                case WorkItemTaskType.Rework when reworkEligibleByProvider is not null:
                    map = reworkEligibleByProvider;
                    itemKind = "PR";
                    break;
                default:
                    // Consolidation: dispatched synchronously via KubernetesWorkDistributor — no eligibility map.
                    // Decomposition: eligibility source (decompositionQueues) not yet folded into
                    //   a sweep map — skip to avoid incorrect cancellations.
                    _queueSweepSkipped.Add(1);
                    continue;
            }

            if (!map.TryGetValue(item.IssueProviderConfigId, out var eligible))
            {
                // Provider was not polled this cycle (e.g. rate-limited template excluded from
                // pollableTemplates, or PR poll failed/threw) — fail open, do not cancel
                _queueSweepSkipped.Add(1);
                continue;
            }

            if (eligible.Contains(item.IssueIdentifier))
            {
                // Issue/PR is still eligible for dispatch — do not cancel
                continue;
            }

            // Read before the cancel: it takes the label off the pull request.
            var keepRework = await IsReworkStillRequestedAsync(item, reworkEligibleByProvider, ct);
            if (keepRework is null)
            {
                _queueSweepSkipped.Add(1);
                continue;
            }

            _logger.Information(
                "QueueSweep: cancelling WorkItem {WorkItemId} ({TaskType}) for {ItemKind} {IssueIdentifier} " +
                "(provider {IssueProviderConfigId}) — {ItemKind2} no longer eligible",
                item.Id, item.TaskType, itemKind, item.IssueIdentifier, item.IssueProviderConfigId, itemKind);

            if (await DispatchPendingItemAsync(item, ct) && keepRework.Value)
                await PutReworkLabelBackAsync(item);
        }
    }

    /// <summary>
    /// Whether the poll of this cycle cannot judge the item: a manual dispatch bypasses the agent:next gate on purpose, and a
    /// young item may have got its queue label back only after the poll.
    /// </summary>
    private static bool IsOutsideThePoll(PendingWorkItemDto item, DateTimeOffset? pollStartedAt) =>
        string.Equals(item.InitiatedBy, InitiatedByConstants.Manual, StringComparison.Ordinal)
        || (pollStartedAt is { } polledAt && item.CreatedAt > polledAt - QueueSweepMinimumAge);

    // NOTE [WARNING] Only the review-to-rework direction keeps the user's other request: if a loop rework waits and
    // the user removes `agent:rework` and adds `agent:next` (review instead), the review is skipped as already
    // active, the sweep cancels the rework, and the cancel swaps every agent label including `agent:next` for
    // `agent:state:cancelled`, so the requested review never runs; `IsReworkStillRequestedAsync` returns false for
    // `TaskType != Review` and has no counterpart.
    /// <summary>
    /// Whether cancelling this item has to put <c>agent:rework</c> back on its pull request. That is so for a review
    /// whose pull request waits for a rework: cancelling a work item swaps every queue label off its pull request,
    /// so the request for the rework, which took the review's place, would be lost. The pull request is read again,
    /// because the user may have removed the label since the poll. Null when it cannot be read; the review then
    /// waits for the next cycle.
    /// </summary>
    private async Task<bool?> IsReworkStillRequestedAsync(
        PendingWorkItemDto item,
        IReadOnlyDictionary<string, HashSet<string>>? reworkEligibleByProvider,
        CancellationToken ct)
    {
        if (item.TaskType != WorkItemTaskType.Review
            || reworkEligibleByProvider is null
            || !reworkEligibleByProvider.TryGetValue(item.IssueProviderConfigId, out var reworks)
            || !reworks.Contains(item.IssueIdentifier))
        {
            return false;
        }

        try
        {
            var repository = _cacheManager.RepoProviders[item.IssueProviderConfigId];
            var prNumber = int.Parse(item.IssueIdentifier, CultureInfo.InvariantCulture);
            var pullRequest = await repository.GetOpenPullRequestAsync(prNumber, ct);
            return pullRequest is not null && pullRequest.Labels.Contains(AgentLabels.Rework, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.Warning(ex,
                "QueueSweep: could not read PR {PrIdentifier} of repository {RepoProviderId} — its waiting review is not cancelled this cycle",
                item.IssueIdentifier, item.IssueProviderConfigId);
            return null;
        }
    }

    /// <summary>
    /// Puts <c>agent:rework</c> back on the pull request of a cancelled review. Best effort: a failure is logged.
    /// The write does not use the loop's token: the cancel has already removed the label, so a loop that stops now
    /// must still put it back.
    /// </summary>
    private async Task PutReworkLabelBackAsync(PendingWorkItemDto item)
    {
        using var timeout = new CancellationTokenSource(ReworkLabelRestoreTimeout);
        try
        {
            var repository = _cacheManager.RepoProviders[item.IssueProviderConfigId];
            var prNumber = int.Parse(item.IssueIdentifier, CultureInfo.InvariantCulture);
            await repository.AddPrLabelAsync(prNumber, AgentLabels.Rework, timeout.Token);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex,
                "QueueSweep: could not put {Label} back on PR {PrIdentifier} of repository {RepoProviderId} — add it again to start the rework",
                AgentLabels.Rework, item.IssueIdentifier, item.IssueProviderConfigId);
        }
    }

    /// <summary>
    /// Fetches the current batch of Pending WorkItems from the API.
    /// Returns <c>null</c> when the fetch fails (non-cancellation error) — the caller should
    /// abort the sweep cycle. Re-throws <see cref="OperationCanceledException"/> so shutdown
    /// propagates correctly.
    /// </summary>
    private async Task<IReadOnlyList<PendingWorkItemDto>?> FetchPendingBatchAsync(CancellationToken ct)
    {
        try
        {
            var pending = await _workItemClient!.GetPendingAsync(maxResults: 500, ct);
            if (pending.Count == 500)
                _logger.Warning("QueueSweep: GetPendingAsync returned the maximum 500 items — some Pending WorkItems may have been skipped this cycle");
            return pending;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "QueueSweep: failed to fetch pending items, skipping this cycle");
            return null;
        }
    }

    /// <summary>
    /// Attempts to cancel a single Pending WorkItem via <c>PostStatusAsync</c> and handles
    /// the three possible exception outcomes via <see cref="ClassifyDispatchException"/>:
    /// <list type="bullet">
    ///   <item><see cref="DispatchExceptionKind.ExpectedRace"/> — HTTP 400/404/409: item already transitioned; logged at Debug.</item>
    ///   <item><see cref="DispatchExceptionKind.Cancellation"/> — <see cref="OperationCanceledException"/>: re-thrown to propagate shutdown.</item>
    ///   <item><see cref="DispatchExceptionKind.UnexpectedFailure"/> — any other exception: logged at Warning and counted in <see cref="PipelineTelemetry.QueueSweepFailed"/>.</item>
    /// </list>
    /// Increments <see cref="PipelineTelemetry.QueueSweepCancelled"/> only when the API really cancelled the item,
    /// and returns <c>true</c> only then.
    /// </summary>
    private async Task<bool> DispatchPendingItemAsync(PendingWorkItemDto item, CancellationToken ct)
    {
        try
        {
            var cancelled = await _workItemClient!.PostStatusAsync(item.Id,
                new WorkItemStatusUpdate
                {
                    Status = "Cancelled",
                    ErrorMessage = $"{(item.TaskType.IsPullRequestWork() ? "PR" : "Issue")} no longer eligible for dispatch (queue sweep)"
                }, ct);
            // False: the item had already ended, so nothing was cancelled.
            if (cancelled)
                _queueSweepCancelled.Add(1);
            return cancelled;
        }
        catch (Exception ex)
        {
            switch (ClassifyDispatchException(ex))
            {
                case DispatchExceptionKind.ExpectedRace:
                    // Expected race: item was claimed/transitioned by the DispatchLoop between our
                    // GetPendingAsync scan and this PostStatusAsync call. Treat as non-error.
                    _logger.Debug(
                        "QueueSweep: WorkItem {WorkItemId} already transitioned (HTTP {StatusCode}) — skipping",
                        item.Id, (int?)((ex as HttpRequestException)?.StatusCode));
                    break;
                case DispatchExceptionKind.Cancellation:
                    // NOTE: [WARNING] `throw;` (bare) inside a switch inside a catch block
                    // correctly re-throws the active exception in C# without losing the stack
                    // trace — this is well-defined language semantics, not an accident. A reader
                    // unfamiliar with this nuance might assume it loses the stack or doesn't
                    // compile. The behaviour is intentional and correct.
                    throw;
                default: // DispatchExceptionKind.UnexpectedFailure
                    // Unexpected failure (network error, timeout, 5xx). Count and log at Warning.
                    _queueSweepFailed.Add(1);
                    _logger.Warning(ex,
                        "QueueSweep: PostStatusAsync failed unexpectedly for WorkItem {WorkItemId} — will retry next cycle",
                        item.Id);
                    break;
            }
            return false;
        }
    }

    /// <summary>
    /// Classifies a <c>PostStatusAsync</c> exception into one of three outcomes so
    /// <see cref="DispatchPendingItemAsync"/> can handle each case without a multi-arm catch block.
    /// Mirrors the pattern of <see cref="IsTransientApiFailure"/>.
    /// </summary>
    internal static DispatchExceptionKind ClassifyDispatchException(Exception ex) => ex switch
    {
        HttpRequestException httpEx when httpEx.StatusCode is
            System.Net.HttpStatusCode.BadRequest or
            System.Net.HttpStatusCode.NotFound or
            System.Net.HttpStatusCode.Conflict => DispatchExceptionKind.ExpectedRace,
        OperationCanceledException => DispatchExceptionKind.Cancellation,
        _ => DispatchExceptionKind.UnexpectedFailure
    };

    /// <summary>
    /// Housekeeping step: trigger server-side branch updates on eligible agent:state:done PRs.
    /// Called even when <paramref name="agentDonePrQueues"/> is empty — eviction pass must run to free slots.
    /// <paramref name="agentDonePrQueues"/> is not counted in <see cref="EmitCyclePollMetrics"/> — not dispatched work items.
    /// Deduplicated by <c>RepoProviderId</c>: if multiple templates share the same repo, only the
    /// first (lowest index in <c>PollableTemplates</c>) processes that repo this cycle.
    /// </summary>
    // TODO: agentDonePrQueues should be IReadOnlyDictionary<string, IReadOnlyList<PullRequestSummary>>
    // since this method only reads from it (.TryGetValue). The mutable concrete type widens the
    // apparent contract unnecessarily. Carried forward from the pre-refactor inline block.
    internal async Task RunHousekeepingAsync(
        CycleSnapshot snapshot,
        Dictionary<string, List<PullRequestSummary>> agentDonePrQueues,
        Dictionary<string, bool> agentDonePrTruncated,
        CancellationToken ct)
    {
        if (_housekeepingService is not { } housekeepingService) return;

        var processedRepos = new HashSet<string>(StringComparer.Ordinal);
        foreach (var template in snapshot.PollableTemplates)
        {
            if (!template.HousekeepingEnabled) continue;
            if (!processedRepos.Add(template.RepoProviderId)) continue; // already processed this repo this cycle
            if (!_cacheManager.RepoProviders.TryGetValue(template.RepoProviderId, out var repoProvider)) continue;
            if (!repoProvider.SupportsServerSideBranchUpdate) continue;
            if (!_cacheManager.IssueProviders.TryGetValue(template.IssueProviderId, out var issueProvider)) continue;

            var donePrs = agentDonePrQueues.TryGetValue(template.Id, out var d) ? d : [];
            // No entry: the poll loop ended before this template (a request timeout), so its open PRs are unknown.
            var wasTruncated = !agentDonePrTruncated.TryGetValue(template.Id, out var t) || t;
            var limit = Math.Max(1,
                template.HousekeepingConcurrencyLimit ?? snapshot.Config.HousekeepingConcurrencyLimit);

            var agentDonePrs = donePrs.Where(pr => pr.BranchName.StartsWith(PipelineConstants.BranchPrefix, StringComparison.Ordinal)).ToList();
            var humanAutoMergePrs = donePrs.Where(pr => !pr.BranchName.StartsWith(PipelineConstants.BranchPrefix, StringComparison.Ordinal)).ToList();

            await housekeepingService.ExecuteAsync(
                new HousekeepingRequest
                {
                    RepoProvider = repoProvider,
                    RepoProviderId = template.RepoProviderId,
                    IssueProvider = issueProvider,
                    IssueProviderId = template.IssueProviderId,
                    AgentDonePrs = agentDonePrs,
                    HumanAutoMergePrs = humanAutoMergePrs,
                    WasInputTruncated = wasTruncated,
                    EffectiveConcurrencyLimit = limit,
                    BranchCleanupEnabled = template.HousekeepingBranchCleanupEnabled,
                    CleanupIntervalMinutes = snapshot.Config.HousekeepingBranchCleanupIntervalMinutes,
                    TriggerCooldownMinutes = snapshot.Config.HousekeepingTriggerCooldownMinutes
                },
                ct);
        }
    }

    /// <summary>
    /// Emits cycle-level poll telemetry: overall poll result and total items found.
    /// </summary>
    private void EmitCyclePollMetrics(
        CycleSnapshot snapshot,
        Dictionary<string, int> failuresBefore,
        Dictionary<string, List<IssueSummary>> issueQueues,
        Dictionary<string, List<PullRequestSummary>> prQueues,
        Dictionary<string, List<EpicCandidate>> decompositionQueues,
        Dictionary<string, List<PullRequestSummary>> reworkQueues)
    {
        var totalItemsFound = issueQueues.Values.Sum(q => q.Count)
            + prQueues.Values.Sum(q => q.Count)
            + decompositionQueues.Values.Sum(q => q.Count)
            + reworkQueues.Values.Sum(q => q.Count);

        var templatePollFailures = snapshot.PollableTemplates.Count(t =>
        {
            var before = failuresBefore[t.Id];
            var after = _templateStatuses.TryGetValue(t.Id, out var s) ? s.ConsecutiveFailures : 0;
            return after > before;
        });

        string pollResult;
        if (templatePollFailures == 0)
            pollResult = "success";
        else if (snapshot.PollableTemplates.Count > 0 && templatePollFailures >= snapshot.PollableTemplates.Count)
            pollResult = "failure";
        else
            pollResult = "partial_failure";

        PipelineTelemetry.LoopPolls.Add(1, new KeyValuePair<string, object?>("result", pollResult));
        if (totalItemsFound > 0)
            PipelineTelemetry.LoopIssuesFound.Add(totalItemsFound);
    }

    /// <summary>
    /// Snapshot record bundling all cycle-immutable state.
    /// Config-derived values (PollInterval, MaxRunsPerCycle, MaxConsecutiveFailures, MaxPagesToFetch)
    /// are accessed via <see cref="Config"/> rather than copied as separate fields.
    /// </summary>
    internal sealed record CycleSnapshot(
        PipelineConfiguration Config,
        IReadOnlyList<PipelineProject> Projects,
        IReadOnlyList<(PipelineJobTemplate Template, PipelineProject Project)> FlattenedTemplates,
        IReadOnlyList<PipelineJobTemplate> EnabledTemplates,
        IReadOnlyList<PipelineJobTemplate> PollableTemplates,
        IReadOnlyDictionary<string, PipelineJobTemplate> TemplateLookup,
        HashSet<(IssueIdentifier IssueIdentifier, ProviderConfigId IssueProviderConfigId)> ActiveIssueIdentifiers,
        int ActiveDecompositionCount = 0);

    /// <summary>
    /// Loads config and templates, reconciles provider caches, then loads active issue identifiers.
    /// Operations execute in the same order as the original SnapshotAndReconcileAsync:
    /// LoadConfig → LoadTemplates → ReconcileIssueCache → ReconcileRepoCache
    ///   → LoadActiveIssueIdentifiers → ReconcileStuckWorkItems.
    /// Returns <see langword="null"/> on transient connectivity failures (e.g. API pod not yet ready
    /// during a rolling restart) so the caller can retry after a short delay rather than killing
    /// the loop permanently. Non-transient exceptions still propagate to the caller.
    /// </summary>
    private async Task<CycleSnapshot?> SnapshotCycleConfigAsync(CancellationToken ct)
    {
        try
        {
            // Step 1: Load config and templates (pure query)
            var config = await _pipelineConfigStore.LoadPipelineConfigAsync(ct);

            var (projects, flattenedTemplates, enabledTemplates, pollableTemplates, templateLookup) =
                await LoadAndFlattenTemplatesAsync(ct);

            CurrentCycleTemplateCount = enabledTemplates.Count;

            // Step 2: Reconcile provider caches (side effects — order preserved from original)
            await ReconcileCachesAsync(enabledTemplates, projects, ct);

            // Step 2b: Load active issue identifiers (after cache reconciliation, per original order)
            var activeIssueIdentifiers = await LoadActiveIssueIdentifiersAsync(ct);

            // Step 2c: Load active decomposition count for cross-cycle MaxConcurrentDecompositions enforcement.
            // Runs in parallel with nothing here — placed after cache reconciliation to match
            // the original load ordering. On failure, defaults to 0 (fail-open: slightly more
            // permissive decomposition concurrency but no cycle abort).
            var activeDecompositionCount = await LoadActiveDecompositionCountAsync(ct);

            // Step 2d: Reconcile stuck work items (after active issue identifier load, per original order)
            await ReconcileStuckWorkItemsAsync(ct);

            return new CycleSnapshot(
                config, projects, flattenedTemplates, enabledTemplates.AsReadOnly(), pollableTemplates.AsReadOnly(),
                templateLookup.AsReadOnly(),
                activeIssueIdentifiers,
                activeDecompositionCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Cancellation is intentional — re-throw so the loop exits cleanly.
            throw;
        }
        catch (Exception ex) when (IsTransientApiFailure(ex))
        {
            // Transient connectivity failure (connection refused / timeout / open circuit) during a
            // rolling restart when the API pod is briefly unavailable. Return null so
            // RunMultiTemplateLoopAsync retries after a short delay instead of letting the exception
            // escape to ExecuteAsync where it would permanently stop the loop via CleanupAsync(rearm=false).
            _logger.Warning(ex,
                "Pipeline loop: transient API failure in SnapshotCycleConfigAsync — will retry");
            return null;
        }
    }

    /// <summary>
    /// Reconciles provider caches for the current cycle (issue + repo).
    /// Note: <see cref="ReconcileIssueProviderCacheAsync"/> exceptions propagate (no try/catch);
    /// <see cref="ReconcileRepoProviderCacheAsync"/> swallows non-cancellation exceptions and logs a warning.
    /// <see cref="ReconcileStuckWorkItemsAsync"/> is called separately after
    /// <see cref="LoadActiveIssueIdentifiersAsync"/> to preserve the original execution order.
    /// </summary>
    private async Task ReconcileCachesAsync(
        IReadOnlyList<PipelineJobTemplate> enabledTemplates,
        IReadOnlyList<PipelineProject> projects,
        CancellationToken ct)
    {
        await ReconcileIssueProviderCacheAsync(enabledTemplates, projects, ct);
        await ReconcileRepoProviderCacheAsync(enabledTemplates, ct);
    }

    /// <summary>Loads projects and templates, deduplicates, flattens, and filters rate-limited templates.</summary>
    private async Task<(
        IReadOnlyList<PipelineProject> Projects,
        IReadOnlyList<(PipelineJobTemplate Template, PipelineProject Project)> FlattenedTemplates,
        List<PipelineJobTemplate> EnabledTemplates,
        List<PipelineJobTemplate> PollableTemplates,
        Dictionary<string, PipelineJobTemplate> TemplateLookup)>
        LoadAndFlattenTemplatesAsync(CancellationToken ct)
    {
        var projects = await _projectStore.LoadProjectsAsync(ct) ?? (IReadOnlyList<PipelineProject>)[];
        var allTemplates = await _projectStore.LoadAllTemplatesAsync(ct);
        var deduplicatedTemplates = allTemplates.DistinctBy(t => t.Id).ToList();
        if (deduplicatedTemplates.Count != allTemplates.Count)
            _logger.Warning("Duplicate template IDs detected in store ({Total} loaded, {Unique} unique) — using first occurrence",
                allTemplates.Count, deduplicatedTemplates.Count);

        var flattenedTemplates = FlattenTemplates(projects, deduplicatedTemplates);
        var enabledTemplates = flattenedTemplates.Select(ft => ft.Template).ToList();
        var templateLookup = deduplicatedTemplates.ToDictionary(t => t.Id);

        var now = DateTimeOffset.UtcNow;
        var pollableTemplates = flattenedTemplates.Where(ft =>
        {
            if (_templateStatuses.TryGetValue(ft.Template.Id, out var status) && status.RateLimitResetAt.HasValue)
                return now >= status.RateLimitResetAt.Value;
            return true;
        }).Select(pe => pe.Template).ToList();

        return (projects, flattenedTemplates, enabledTemplates, pollableTemplates, templateLookup);
    }

    /// <summary>Reconciles the issue provider cache, including project-level epic providers and every other tracker a URL dependency can point at.</summary>
    private async Task ReconcileIssueProviderCacheAsync(
        IReadOnlyList<PipelineJobTemplate> enabledTemplates,
        IReadOnlyList<PipelineProject> projects,
        CancellationToken ct)
    {
        var neededIds = enabledTemplates.Select(t => t.IssueProviderId).ToHashSet();

        // Include project-level EpicIssueProviderId values so the cache contains epic providers for polling
        foreach (var project in projects.Where(p => p.Enabled && !string.IsNullOrEmpty(p.EpicIssueProviderId)))
            neededIds.Add(project.EpicIssueProviderId!);

        var issueProviderConfigs = await _providerConfigStore.LoadProviderConfigsAsync(ProviderKind.Issue, ct);

        // A URL dependency can point at any configured tracker, also one whose template is switched off. These are not polled.
        // A second connection to a tracker that is already polled is left out: its credentials may be outdated, and the first
        // matching prefix wins.
        // NOTE [WARNING] A second GitLab connection to a polled project is never left out (GitLab project IDs are numeric, so
        // `Resolve` returns null and `polledPrefixes` cannot exclude it, contrary to the comment above): with a template on
        // connection `old` in a running loop, add `new` for the same project, move the template to `new` and revoke `old`'s
        // token but keep the connection; `old` (evicted before this change, now kept and ahead of `new` in the cache), if it
        // already loaded its project path, still answers `OwnsIssueUrlAsync` true without an API call,
        // `DependencyChecker.FindOwningProviderAsync` picks it, `IsIssueClosedAsync` fails with 401 and the dependency stays
        // blocked until the loop restarts or `old` is edited or deleted, while the app (fresh providers per request) shows it
        // ready. A fix is to also leave out GitLab connections whose ApiUrl and ProjectId match a polled one; this departs
        // from the code the issue prescribes.
        var polledPrefixes = issueProviderConfigs
            .Where(c => neededIds.Contains(c.Id) && HasCompleteSettings(c))
            .Select(IssueProviderUrlPrefixResolver.Resolve)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        neededIds.UnionWith(issueProviderConfigs
            .Where(c => CanBeNamedByUrl(c)
                && (IssueProviderUrlPrefixResolver.Resolve(c) is not { } prefix || !polledPrefixes.Contains(prefix)))
            .Select(c => c.Id));

        await _cacheManager.ReconcileIssueProvidersAsync(neededIds, issueProviderConfigs, ct);
    }

    /// <summary>
    /// Whether a URL dependency can point at the tracker: it has an issue-URL prefix, or it is a GitLab tracker, whose
    /// numeric project ID gives no prefix. A config without complete settings is skipped.
    /// </summary>
    private static bool CanBeNamedByUrl(ProviderConfig config) =>
        HasCompleteSettings(config)
        && (IssueProviderUrlPrefixResolver.Resolve(config) is not null
            || string.Equals(config.ProviderType, ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the config has settings and none of them is null, which the save endpoint does not check. Resolving the
    /// URL prefix of any other config can throw, and an exception during the reconcile stops the loop.
    /// </summary>
    private static bool HasCompleteSettings(ProviderConfig config) =>
        config.Settings?.Values.All(value => value is not null) == true;

    /// <summary>Reconciles the repo provider cache for templates with ImplementationEnabled, ReviewEnabled, DecompositionEnabled, TriageEnabled or HousekeepingEnabled.</summary>
    private async Task ReconcileRepoProviderCacheAsync(IReadOnlyList<PipelineJobTemplate> enabledTemplates, CancellationToken ct)
    {
        var neededRepoIds = enabledTemplates
            .Where(t => t.ImplementationEnabled || t.ReviewEnabled || t.DecompositionEnabled || t.TriageEnabled || t.HousekeepingEnabled)
            .Select(t => t.RepoProviderId)
            .ToHashSet();
        if (neededRepoIds.Count == 0) return;

        try
        {
            var repoProviderConfigs = await _providerConfigStore.LoadProviderConfigsAsync(ProviderKind.Repository, ct);
            await _cacheManager.ReconcileRepoProvidersAsync(neededRepoIds, repoProviderConfigs, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to reconcile repo provider cache, PR polling will be skipped this cycle");
        }
    }

    /// <summary>
    /// Batch-loads active issue identifiers for O(1) dedup checks per issue.
    /// Returns empty set if distributor unavailable or on error.
    /// </summary>
    private async Task<HashSet<(IssueIdentifier IssueIdentifier, ProviderConfigId IssueProviderConfigId)>> LoadActiveIssueIdentifiersAsync(CancellationToken ct)
    {
        if (_workDistributor is null)
            return new HashSet<(IssueIdentifier, ProviderConfigId)>();

        try
        {
            return await _workDistributor.GetActiveIssueIdentifiersAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to load active issue identifiers — proceeding with empty dedup set (may cause duplicate dispatch attempts)");
            return new HashSet<(IssueIdentifier, ProviderConfigId)>();
        }
    }

    /// <summary>
    /// Loads the count of active (Pending/Dispatched/Running) decomposition WorkItems at cycle start.
    /// Used to enforce <see cref="PipelineConfiguration.MaxConcurrentDecompositions"/> across cycles.
    /// On failure, returns 0 (fail-open: does not abort the cycle, but see TODO below).
    /// </summary>
    // NOTE [WARNING]: On API failure this returns 0, which is passed directly into
    // DispatchRoundRobinRequest.ActiveDecompositionCount. Because the concurrency check is
    // (activeDecompositionCount + additionalDecompDispatches >= MaxConcurrentDecompositions),
    // a transient API blip allows up to MaxConcurrentDecompositions *new* dispatches even when
    // the real count is already at or above the limit. For MaxConcurrentDecompositions=N, a
    // single failing cycle can over-dispatch by up to N items — not just "one extra" as the
    // previous comment implied. This is a deliberate availability trade-off; ensure it is
    // acceptable for the configured MaxConcurrentDecompositions value.
    private async Task<int> LoadActiveDecompositionCountAsync(CancellationToken ct)
    {
        if (_workDistributor is null)
            return 0;

        try
        {
            return await _workDistributor.GetActiveDecompositionCountAsync(ct);
        }
        catch (OperationCanceledException) { throw; }
        // NOTE [WARNING]: HttpClient raises TaskCanceledException (a subclass of OperationCanceledException)
        // on a request timeout even when the passed CancellationToken has NOT been signalled. The guard
        // above only re-throws when ct.IsCancellationRequested — it does not inspect the exception's
        // inner CancellationToken. A timed-out HTTP call therefore falls into the catch (Exception ex)
        // branch below and returns 0 with a warning log, which is consistent with the stated fail-open
        // intent. However, a systematic connectivity problem (API endpoint unreachable) will silently
        // disable cross-cycle decomposition enforcement every cycle rather than surfacing via a health
        // check or alert. Consider tracking consecutive failures and emitting a higher-severity event
        // (e.g. metric or Error log) after a threshold is exceeded.
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to load active decomposition count — proceeding with 0 (cross-cycle decomposition cap may not be enforced this cycle)");
            return 0;
        }
    }

    /// <summary>No-op: stuck item detection is owned by the Job Controller's ReconciliationService.</summary>
    private async Task ReconcileStuckWorkItemsAsync(CancellationToken ct)
    {
        if (_workDistributor is null) return;

        try
        {
            var stuckCount = await _workDistributor.ReconcileStuckItemsAsync(ct);
            if (stuckCount > 0)
                _logger.Information("Reconciled {StuckCount} stuck work items at cycle start", stuckCount);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to reconcile stuck work items at cycle start");
        }
    }

    /// <summary>
    /// Step 4: Circuit breaker — trips only when ALL enabled templates are failing.
    /// Returns true if the circuit breaker tripped (caller should continue to next cycle).
    /// </summary>
    private async Task<bool> CheckCircuitBreakerAsync(
        IReadOnlyList<PipelineJobTemplate> enabledTemplates,
        int maxConsecutiveFailures,
        TimeSpan cooldown,
        CancellationToken ct)
    {
        // Build failure counts from _templateStatuses for the circuit breaker to evaluate.
        // Note: This allocates a dictionary per poll cycle, but given poll intervals are typically
        // seconds (default 30s), the allocation cost is negligible vs. the I/O in each cycle.
        var failureCounts = new Dictionary<string, int>(enabledTemplates.Count);
        foreach (var templateId in enabledTemplates.Select(t => t.Id))
        {
            var failures = _templateStatuses.TryGetValue(templateId, out var s) ? s.ConsecutiveFailures : 0;
            failureCounts[templateId] = failures;
        }

        // Delegate decision to circuit breaker (pure query — no state mutation)
        if (!_circuitBreaker.Evaluate(failureCounts, maxConsecutiveFailures))
            return false;

        // TRIP — execution logic stays in PipelineLoopService
        Task resumeTask;
        lock (_lock)
        {
            // TODO: Pass a descriptive error message to Trip() so that LastPollError surfaces useful info to the UI
            _circuitBreaker.Trip();
            StatusMessage = $"⚠️ Loop paused — all {enabledTemplates.Count} templates failing. Auto-resume in {cooldown.TotalMinutes:0.#} min.";
            _resumeSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            resumeTask = _resumeSignal.Task;
        }
        PipelineTelemetry.LoopCircuitBreakerTrips.Add(1);
        NotifyChange();
        _logger.Warning("Circuit breaker tripped: all {Count} enabled templates have {Threshold}+ consecutive failures. Auto-resume in {Cooldown}",
            enabledTemplates.Count, maxConsecutiveFailures, cooldown);

        // WAIT for manual resume or cooldown
        try { await Task.WhenAny(resumeTask, Task.Delay(cooldown, ct)); }
        catch (OperationCanceledException) { return true; }

        if (_stopRequested) return true;

        // AUTO-RESUME (if ResumeLoop() hasn't already reset it)
        lock (_lock)
        {
            if (!_circuitBreaker.IsTripped) return true; // ResumeLoop() already handled
            _circuitBreaker.Reset();
            StatusMessage = "🔄 Circuit breaker auto-resumed, retrying poll.";
        }

        // Reset per-template failure counters
        foreach (var templateId in enabledTemplates.Select(t => t.Id))
        {
            if (_templateStatuses.TryGetValue(templateId, out var status) && status.ConsecutiveFailures > 0)
                _templateStatuses[templateId] = status with { ConsecutiveFailures = 0, LastError = null };
        }

        NotifyChange();
        return true;
    }

    private static async Task DelayOrStop(TimeSpan interval, CancellationToken ct)
    {
        try
        {
            await Task.Delay(interval, ct);
        }
        catch (OperationCanceledException) { /* Expected on cancellation. */ }
    }

    /// <summary>
    /// Flattens all enabled projects' templates into a single ordered list.
    /// Order: projects alphabetical by Name, templates by name within each project (TemplateOrder).
    /// Templates are loaded from IProjectStore.LoadAllTemplatesAsync.
    /// Skips disabled projects entirely. Skips missing template IDs with a warning.
    /// Only includes templates that are individually enabled.
    /// </summary>
    // NOTE [WARNING] Test code (via InternalsVisibleTo) can now append dummy tuples or truncate the returned list; the IReadOnlyList<> compile-time guard against mutation is gone.
    internal List<(PipelineJobTemplate Template, PipelineProject Project)> FlattenTemplates(
        IReadOnlyList<PipelineProject> projects,
        IReadOnlyList<PipelineJobTemplate> templates)
    {
        var result = new List<(PipelineJobTemplate, PipelineProject)>();
        // Build lookup for O(1) template resolution
        var templateLookup = templates.ToDictionary(t => t.Id);

        // Order: alphabetical by project name (StringComparer.Ordinal), matching the documented
        // cross-project ordering in docs/projects.md ("Cross-project ordering: Projects are sorted
        // alphabetically by name, then templates within each project by name").
        // The E2E test EnabledTemplates_PolledInProjectNameOrder verifies this ordering.
        foreach (var project in projects.Where(p => p.Enabled).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            foreach (var templateId in project.TemplateIds)
            {
                if (!templateLookup.TryGetValue(templateId, out var template))
                {
                    _logger.Warning("Project '{ProjectName}' references template '{TemplateId}' which does not exist, skipping",
                        project.Name, templateId);
                    continue;
                }
                if (template.Enabled)
                    result.Add((template, project));
            }
        }

        return result;
    }
}

/// <summary>
/// Classifies the outcome of a <c>PostStatusAsync</c> call in the queue sweep, used by
/// <see cref="PipelineLoopService.ClassifyDispatchException"/> and
/// <see cref="PipelineLoopService.DispatchPendingItemAsync"/>.
/// </summary>
internal enum DispatchExceptionKind
{
    /// <summary>HTTP 400/404/409 — the item was already transitioned by the dispatch loop (expected race).</summary>
    ExpectedRace,
    /// <summary><see cref="OperationCanceledException"/> — caller must re-throw to propagate shutdown.</summary>
    Cancellation,
    /// <summary>Any other exception — unexpected failure; log at Warning and increment the failed counter.</summary>
    UnexpectedFailure
}
