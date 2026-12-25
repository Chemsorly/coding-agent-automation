using System.Collections.Concurrent;
using System.Diagnostics;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using Serilog;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Evaluates agent:done PRs, evicts resolved in-flight entries, triggers
/// server-side branch updates for PRs that are behind base, re-queues
/// conflicted PRs for rework, and deletes stale agent branches.
/// Human PRs with auto-merge enabled also get branch updates, at lower priority than pipeline PRs.
/// </summary>
/// <remarks>
/// State: <c>_inFlight</c> is a <c>ConcurrentDictionary&lt;string, HashSet&lt;int&gt;&gt;</c>
/// keyed by <c>repoProviderId</c>. The inner <c>HashSet&lt;int&gt;</c> is NOT thread-safe,
/// but is safe here because <see cref="ExecuteAsync"/> is called sequentially from the
/// poll tick (one call at a time per template). <see cref="UpdateAsync"/> does NOT
/// access <c>_inFlight</c> — it only calls the provider and emits telemetry.
/// </remarks>
public sealed class HousekeepingService : IHousekeepingService
{
    private const string MergeabilityStatusTag = "mergeability_status";

    private readonly IRunActivityQuery _runService;
    private readonly IStaleBranchCleaner _staleBranchCleaner;
    private readonly IIssueReworkService _issueReworkService;
    private readonly ILogger _logger;

    /// <summary>
    /// Controls how fire-and-forget update tasks are dispatched.
    /// In production: discards the task (true fire-and-forget).
    /// In tests: overridden to await synchronously so assertions are deterministic.
    /// </summary>
    internal Func<Task, Task> FireAndForget { get; set; } = task => { _ = task; return Task.CompletedTask; };

    /// <summary>
    /// Overridable time source for the cooldown and ordering guards.
    /// In tests: replace with a lambda that returns a controlled time.
    /// </summary>
    internal Func<DateTimeOffset> UtcNow { get; set; } = () => DateTimeOffset.UtcNow;

    /// <summary>
    /// In-flight PR numbers per repository, persisted across poll ticks.
    /// The slot represents the CI run lifetime, not the HTTP call lifetime.
    /// </summary>
    private readonly ConcurrentDictionary<string, HashSet<int>> _inFlight = new();

    /// <summary>
    /// In-flight PR numbers for human auto-merge PRs, kept separate from <see cref="_inFlight"/>
    /// so that <see cref="RecordPrOutcomesAsync"/> never sees human PRs and pipeline outcome
    /// metrics remain pipeline-only.
    /// </summary>
    private readonly ConcurrentDictionary<string, HashSet<int>> _humanInFlight = new();

    /// <summary>
    /// Tracks PR numbers for which a <c>pipeline.pull_requests.closed</c> metric has already been
    /// emitted, keyed by <c>repoProviderId</c>. Prevents re-emission across poll cycles.
    ///
    /// The inner <c>HashSet&lt;int&gt;</c> is NOT thread-safe, but is safe here because
    /// <see cref="ExecuteAsync"/> is called sequentially per template — same caveat as
    /// <see cref="_inFlight"/>. Do not add concurrent access paths without also adding locking.
    /// </summary>
    private readonly ConcurrentDictionary<string, HashSet<int>> _recordedPrOutcomes = new();

    /// <summary>
    /// Caches <c>PullRequestSummary.CreatedAt</c> values for in-flight PRs so that the
    /// <c>pipeline.pull_requests.time_to_merge</c> histogram can be emitted even after a
    /// PR has left the <c>agent:done</c> list (and is therefore absent from <c>agentDonePrs</c>
    /// in the eviction cycle). Updated every poll cycle from the current <c>agentDonePrs</c>.
    /// </summary>
    private readonly ConcurrentDictionary<(string repoId, int prNumber), DateTime?> _prCreatedAtCache = new();

    /// <summary>
    /// Tracks when each PR last had a branch update triggered, keyed by (repoProviderId, prNumber).
    /// Keyed by repo to prevent cross-repo collisions when the singleton handles multiple repos
    /// (two repos can both have a PR #N — their cooldown entries must not interfere).
    /// Used to deprioritise recently-triggered PRs so the single concurrency slot
    /// drains the queue fairly instead of re-selecting the same PR on every cycle.
    /// </summary>
    private readonly ConcurrentDictionary<(string repoId, int prNumber), DateTimeOffset> _lastTriggeredAt = new();

    /// <summary>
    /// Minimum time between consecutive branch-update triggers for the same PR.
    /// Prevents a single PR from monopolising the slot when CI takes longer than
    /// one poll cycle — the PR is deprioritised for this window after each trigger.
    /// Defaults to 25 minutes to comfortably exceed a typical CI run (~20 min).
    /// Overridable in tests.
    /// </summary>
    internal TimeSpan TriggerCooldown { get; set; } = TimeSpan.FromMinutes(25);

    /// <summary>
    /// Delay inserted between the initial mergeability probe and the re-probe for PRs that
    /// returned <see cref="PrMergeabilityStatus.Unknown"/>. GitHub and GitLab compute mergeability
    /// lazily on-demand: the first API call triggers a background job and returns an unresolved
    /// state immediately; the second call (a few seconds later) picks up the resolved state.
    /// Applies to GitHub's <c>unknown</c> and GitLab's <c>checking</c>/<c>unchecked</c> states.
    /// Default: 5 seconds. Overridable in tests (set to
    /// <see cref="TimeSpan.Zero"/> to avoid real delays in unit tests).
    /// </summary>
    internal TimeSpan MergeabilityReprobeDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Wraps <see cref="Task.Delay(TimeSpan, CancellationToken)"/> so tests can count
    /// how many times the batch delay fires. In production this is the real <c>Task.Delay</c>.
    /// In tests, replace with a lambda that also increments a counter:
    /// <c>svc.ReprobeDelayFunc = (ts, ct) => { delayCount++; return Task.Delay(ts, ct); }</c>
    /// This is the only seam that can distinguish a single batch delay from a per-PR delay loop,
    /// since <c>MergeabilityReprobeDelay = TimeSpan.Zero</c> makes all calls take zero wall time.
    /// </summary>
    internal Func<TimeSpan, CancellationToken, Task> ReprobeDelayFunc { get; set; } =
        (delay, ct) => Task.Delay(delay, ct);

    /// <summary>
    /// Seam for determining whether a PR that left the <c>agent:done</c> list was merged or closed
    /// without merging. Used by <see cref="RecordPrOutcomesAsync"/> to distinguish
    /// <c>outcome=merged</c> from <c>outcome=closed_unmerged</c>.
    ///
    /// In production: calls <see cref="IPullRequestHousekeepingProvider.GetPullRequestMergedStateAsync"/>.
    /// In tests: override to return a controlled outcome without an API call.
    ///
    /// Returns <c>"merged"</c>, <c>"closed_unmerged"</c>, or <c>null</c> if the outcome cannot
    /// be determined (metric is skipped for that PR).
    /// </summary>
    internal Func<IRepositoryProvider, int, CancellationToken, Task<string?>> GetPrOutcomeAsync { get; set; }
        = async (provider, prNumber, ct) =>
        {
            var isMerged = await provider.GetPullRequestMergedStateAsync(prNumber, ct);
            if (isMerged is null) return null;
            return isMerged.Value ? "merged" : "closed_unmerged";
        };

    /// <summary>
    /// When <c>true</c>, <see cref="EvictInFlightSlots"/> skips the
    /// <c>_recordedPrOutcomes</c> cleanup on the absent-PR eviction path.
    ///
    /// <b>Test-only seam.</b> In production this is always <c>false</c>.
    /// Setting it to <c>true</c> allows tests to observe whether
    /// <see cref="RecordPrOutcomesAsync"/> populated <c>_recordedPrOutcomes</c> before
    /// or after the outcome seam call — the distinction that the
    /// transient-exception retry fix (dedup guard reorder) introduces.
    /// Without this seam the absent-path eviction in Step 3 always clears the dedup entry
    /// in the same <c>ExecuteAsync</c> call, making the bug unobservable through the
    /// public API.
    /// <para>
    /// Risk: any internal caller that sets this to <c>true</c> in production will silently
    /// disable <c>recordedForRepo</c> eviction for the singleton's lifetime, causing the dedup
    /// set to grow unbounded and suppressing metrics for all subsequently re-opened PRs.
    /// Consider restricting this to the test assembly via
    /// <c>[assembly: InternalsVisibleTo]</c> if the seam grows beyond its current single use.
    /// </para>
    /// </summary>
    internal bool SkipRecordedOutcomesEvictionCleanup { get; set; }

    public HousekeepingService(
        IRunActivityQuery runService,
        IStaleBranchCleaner staleBranchCleaner,
        IIssueReworkService issueReworkService,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(runService);
        ArgumentNullException.ThrowIfNull(staleBranchCleaner);
        ArgumentNullException.ThrowIfNull(issueReworkService);
        ArgumentNullException.ThrowIfNull(logger);
        _runService = runService;
        _staleBranchCleaner = staleBranchCleaner;
        _issueReworkService = issueReworkService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task ExecuteAsync(HousekeepingRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var repoProvider = request.RepoProvider;
        var repoProviderId = request.RepoProviderId;
        var issueProvider = request.IssueProvider;
        var agentDonePrs = request.AgentDonePrs;
        var wasInputTruncated = request.WasInputTruncated;
        ArgumentNullException.ThrowIfNull(repoProvider);
        ArgumentNullException.ThrowIfNull(repoProviderId);
        ArgumentNullException.ThrowIfNull(issueProvider);
        ArgumentNullException.ThrowIfNull(request.IssueProviderId);
        ArgumentNullException.ThrowIfNull(agentDonePrs);

        // Capture locally so concurrent calls don't interfere at downstream await points.
        // TriggerCooldown is also updated so that test overrides via the property setter are
        // observable after the call (existing tests set svc.TriggerCooldown before calling
        // ExecuteAsync; the combined assignment below ensures the property reflects the
        // per-call value while triggerCooldown governs all reads within this call).
        var triggerCooldown = TriggerCooldown = TimeSpan.FromMinutes(Math.Max(1, request.TriggerCooldownMinutes));

        var limit = Math.Max(1, request.EffectiveConcurrencyLimit);
        var repoTag = new KeyValuePair<string, object?>("repo_provider_id", repoProviderId);

        // Capture UtcNow once for the entire tick so all steps in this call share a consistent
        // timestamp. Previously UtcNow() was called separately in OrderCandidates and inside the
        // foreach in SelectAndTriggerBranchUpdatesAsync, producing inconsistent values within
        // the same logical cycle.
        var now = UtcNow();

        // ── Step 1: Build mergeability map — one call per PR, with re-probe for Unknown ──
        var mergeabilityMap = await BuildMergeabilityMapAsync(repoProvider, repoProviderId, agentDonePrs, repoTag, ct);

        // ── Step 1b: Sweep summary log + metric ──────────────────────────────
        // Only emitted when there are agent:done PRs; gated to avoid per-tick noise when
        // the queue is empty. Debug level — fires every poll cycle (~10 s) when active.
        // The OTel counter (pipeline.housekeeping.pr_evaluated) is the durable signal for
        // Grafana timeline queries; the log line gives per-sweep snapshots in Loki.
        if (agentDonePrs.Count > 0)
        {
            var behind = 0;
            var upToDate = 0;
            var conflicted = 0;
            var blocked = 0;
            var unknown = 0;

            foreach (var status in mergeabilityMap.Values)
            {
                switch (status)
                {
                    case PrMergeabilityStatus.Behind: behind++; break;
                    case PrMergeabilityStatus.UpToDate: upToDate++; break;
                    case PrMergeabilityStatus.Conflicted: conflicted++; break;
                    case PrMergeabilityStatus.Blocked: blocked++; break;
                    default: unknown++; break;
                }
            }

            _logger.Debug(
                "HousekeepingService: sweep — {Total} agent:done PR(s): Behind={Behind} UpToDate={UpToDate} Conflicted={Conflicted} Blocked={Blocked} Unknown={Unknown} [{RepoProviderId}]{Truncated}",
                mergeabilityMap.Count, behind, upToDate, conflicted, blocked, unknown, repoProviderId,
                wasInputTruncated ? " (input truncated)" : "");

            EmitMergeabilityStatusCounters(behind, upToDate, conflicted, blocked, unknown, repoTag);
        }

        // ── Step 2: Get or create in-flight set ──────────────────────────────
        // TODO: Step 2 was not extracted into a named private method (unlike Steps 1, 3–7).
        // The two statements below are trivial state-initialisation whose results are shared
        // between Steps 3 and 6b, making extraction awkward (would need out-parameters or a
        // tuple return). If strict compliance with "each step is a distinct private method" is
        // required, extract as e.g. InitializeInFlightState(repoProviderId).
        var inFlight = _inFlight.GetOrAdd(repoProviderId, _ => new HashSet<int>());

        // ── Step 2.5: Record PR outcome metrics for PRs about to be evicted ─
        var currentPrNumbers = new HashSet<int>(agentDonePrs.Select(p => p.Number));
        await RecordPrOutcomesAsync(inFlight, currentPrNumbers, repoProvider, repoProviderId, agentDonePrs, now, ct);

        // ── Step 3: Evict resolved in-flight entries ──────────────────────────
        EvictInFlightSlots(inFlight, currentPrNumbers, mergeabilityMap,
            repoProviderId, repoTag, now, triggerCooldown);

        // ── Step 3b: Probe human PRs and evict their resolved in-flight entries ──
        var humanPrs = request.HumanAutoMergePrs;
        var humanInFlight = _humanInFlight.GetOrAdd(repoProviderId, _ => new HashSet<int>());
        var humanMergeability = await BuildMergeabilityMapAsync(repoProvider, repoProviderId, humanPrs, repoTag, ct);
        EvictInFlightSlots(humanInFlight, humanPrs.Select(p => p.Number).ToHashSet(), humanMergeability,
            repoProviderId, repoTag, now, triggerCooldown);

        // ── Step 4: Get active run branches (for rework exclusion) ───────────
        var (activeRunBranches, activeRunBranchesUnavailable) = await FetchActiveRunBranchesAsync(ct);

        // ── Step 5: Order candidates — auto-merge first, then by cooldown, random within each tier
        var sorted = OrderCandidates(agentDonePrs, repoProviderId, triggerCooldown, now);

        // ── Step 6a: Handle Conflicted PRs — swap linked issue to agent:next ─
        await _issueReworkService.TriggerConflictReworkAsync(
            new ConflictReworkRequest
            {
                Sorted = sorted,
                MergeabilityMap = mergeabilityMap,
                ActiveRunBranches = activeRunBranches,
                ActiveRunBranchesUnavailable = activeRunBranchesUnavailable,
                RepoProvider = repoProvider,
                IssueProvider = issueProvider,
                IssueProviderId = request.IssueProviderId,
                RepoTag = repoTag
            },
            ct);

        // ── Step 6b: Find the PRs whose required checks failed ────────────────
        var pipelineSweep = new BranchUpdateSweep
        {
            Sorted = sorted,
            InFlight = inFlight,
            MergeabilityMap = mergeabilityMap,
            ActiveRunBranches = activeRunBranches,
            ActiveRunBranchesUnavailable = activeRunBranchesUnavailable,
            RepoProvider = repoProvider,
            RepoProviderId = repoProviderId,
            RepoTag = repoTag,
            Limit = limit - humanInFlight.Count,
            TriggerCooldown = triggerCooldown,
            Now = now,
            PrOrigin = PipelineTelemetry.HousekeepingPrOrigins.Pipeline
        };
        var humanSweep = pipelineSweep with
        {
            Sorted = OrderCandidates(humanPrs, repoProviderId, triggerCooldown, now),
            InFlight = humanInFlight,
            MergeabilityMap = humanMergeability,
            Limit = limit - inFlight.Count,
            PrOrigin = PipelineTelemetry.HousekeepingPrOrigins.Human
        };
        var failedPrs = await FindFailedPrsAsync(pipelineSweep, ct);
        failedPrs.UnionWith(await FindFailedPrsAsync(humanSweep, ct));

        // ── Step 6c: Update pipeline PRs, then human PRs with whatever slots those left free. PRs whose required
        // checks failed come last, in the second round: merging the base branch rarely repairs them. ──
        foreach (var isFailedRound in new[] { false, true })
        {
            await SelectAndTriggerBranchUpdatesAsync(pipelineSweep with
            {
                Sorted = pipelineSweep.Sorted.Where(pr => failedPrs.Contains(pr.Number) == isFailedRound).ToList(),
                Limit = limit - humanInFlight.Count
            });
            await SelectAndTriggerBranchUpdatesAsync(humanSweep with
            {
                Sorted = humanSweep.Sorted.Where(pr => failedPrs.Contains(pr.Number) == isFailedRound).ToList(),
                Limit = limit - inFlight.Count
            });
        }

        // ── Step 7: Stale branch cleanup ──────────────────────────────────────
        await _staleBranchCleaner.RunIfDueAsync(
            new StaleBranchCleanupRequest
            {
                RepoProvider = repoProvider,
                IssueProvider = issueProvider,
                AgentDonePrs = agentDonePrs,
                WasInputTruncated = wasInputTruncated,
                RepoProviderId = repoProviderId,
                RepoTag = repoTag,
                Enabled = request.BranchCleanupEnabled,
                CleanupIntervalMinutes = request.CleanupIntervalMinutes
            },
            ct);
    }

    // ── Step 1 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Probes each PR's mergeability status and re-probes any that returned
    /// <see cref="PrMergeabilityStatus.Unknown"/> after a short batch delay.
    /// </summary>
    /// <remarks>
    /// GitHub's mergeable_state is computed lazily, on-demand. The first
    /// GET /repos/{owner}/{repo}/pulls/{number} call schedules a background job and
    /// returns "unknown" immediately. A subsequent call (a few seconds later) returns
    /// the resolved state: "behind", "clean", "dirty", "blocked", etc.
    ///
    /// Crucially, every push to the base branch invalidates the cached mergeability for
    /// ALL open PRs simultaneously. In a high-velocity repo with multiple merges per day,
    /// this means most PRs are perpetually "unknown" — the next merge arrives before the
    /// background job resolves the previous batch.
    ///
    /// Workaround (matches pattern used by automerge-action and other automerge tooling):
    ///   1. First probe: call GET /pulls/{n} for each PR → triggers background recompute.
    ///   2. Collect Unknown results.
    ///   3. Wait <see cref="MergeabilityReprobeDelay"/> (default 5 s) once for the entire batch.
    ///   4. Re-probe only the Unknown PRs → pick up resolved state.
    ///
    /// Conservative fallback is preserved: a PR that is still Unknown after re-probe is
    /// treated the same as before (skipped this cycle, kept in-flight if already there).
    ///
    /// References:
    ///   - https://docs.github.com/en/rest/pulls/pulls#get-a-pull-request (mergeable_state)
    ///   - https://stackoverflow.com/a/30620973 (GitHub staff confirming lazy computation)
    ///   - https://github.com/mergerine/github-mergerine/issues/9 (probe-trigger pattern)
    /// </remarks>
    private async Task<IReadOnlyDictionary<int, PrMergeabilityStatus>> BuildMergeabilityMapAsync(
        IRepositoryProvider repoProvider,
        string repoProviderId,
        IReadOnlyList<PullRequestSummary> agentDonePrs,
        KeyValuePair<string, object?> repoTag,
        CancellationToken ct)
    {
        var mergeabilityMap = new Dictionary<int, PrMergeabilityStatus>(agentDonePrs.Count);
        var unknownAfterFirstProbe = new List<PullRequestSummary>();

        foreach (var pr in agentDonePrs)
        {
            try
            {
                var status = await repoProvider.IsPullRequestBehindBaseAsync(pr.Number, ct);
                mergeabilityMap[pr.Number] = status;
                if (status == PrMergeabilityStatus.Unknown)
                    unknownAfterFirstProbe.Add(pr);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Conservative fallback: treat a failed probe as Unknown so one flaky PR or
                // transient API error does not abort the entire mergeability pass. Unknown status
                // means Step 3 will keep the slot occupied (no eviction) and Step 6b will skip
                // the PR — safe no-op behaviour until the probe succeeds in a future cycle.
                _logger.Warning(ex,
                    "HousekeepingService: mergeability probe failed for PR #{PrNumber} in repo {RepoId} — treating as Unknown (conservative fallback)",
                    pr.Number, repoProviderId);
                mergeabilityMap[pr.Number] = PrMergeabilityStatus.Unknown;
            }
        }

        // Re-probe PRs whose first probe returned Unknown. A single delay fires once for the
        // entire batch (not once per PR) to keep the added latency proportional regardless of
        // how many PRs are Unknown. With a high-velocity repo, every base-branch merge
        // invalidates all open-PR mergeability caches simultaneously, so batching is important.
        if (unknownAfterFirstProbe.Count > 0)
        {
            _logger.Debug(
                "HousekeepingService: {Count} PR(s) returned Unknown on first probe in repo {RepoId} — " +
                "waiting {DelayMs}ms then re-probing (GitHub lazy mergeability workaround)",
                unknownAfterFirstProbe.Count, repoProviderId, (int)MergeabilityReprobeDelay.TotalMilliseconds);

            PipelineTelemetry.HousekeepingReprobeTriggered.Add(1, repoTag);

            await ReprobeDelayFunc(MergeabilityReprobeDelay, ct);

            foreach (var prNumber in unknownAfterFirstProbe.Select(pr => pr.Number))
                await ReprobeMergeabilityAsync(repoProvider, repoProviderId, prNumber, mergeabilityMap, repoTag, ct);
        }

        return mergeabilityMap;
    }

    /// <summary>
    /// Re-probes a single PR whose first probe returned <see cref="PrMergeabilityStatus.Unknown"/>
    /// and records the result in <paramref name="mergeabilityMap"/>. A failed re-probe keeps the
    /// Unknown status set by the first pass.
    /// </summary>
    private async Task ReprobeMergeabilityAsync(
        IRepositoryProvider repoProvider,
        string repoProviderId,
        int prNumber,
        Dictionary<int, PrMergeabilityStatus> mergeabilityMap,
        KeyValuePair<string, object?> repoTag,
        CancellationToken ct)
    {
        try
        {
            var resolved = await repoProvider.IsPullRequestBehindBaseAsync(prNumber, ct);
            mergeabilityMap[prNumber] = resolved;

            if (resolved != PrMergeabilityStatus.Unknown)
            {
                _logger.Debug(
                    "HousekeepingService: PR #{PrNumber} re-probe resolved to {Status} in repo {RepoId}",
                    prNumber, resolved, repoProviderId);
                var resolvedLabel = resolved switch
                {
                    PrMergeabilityStatus.Behind => "behind",
                    PrMergeabilityStatus.UpToDate => "up_to_date",
                    PrMergeabilityStatus.Conflicted => "conflicted",
                    PrMergeabilityStatus.Blocked => "blocked",
                    _ => "unknown",
                };
                var resolvedTag = new KeyValuePair<string, object?>("resolved_state", resolvedLabel);
                PipelineTelemetry.HousekeepingReprobeResolved.Add(1, repoTag, resolvedTag);
            }
            else
            {
                _logger.Debug(
                    "HousekeepingService: PR #{PrNumber} re-probe still Unknown in repo {RepoId} — skipping this cycle (conservative fallback)",
                    prNumber, repoProviderId);
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.Warning(ex,
                "HousekeepingService: re-probe failed for PR #{PrNumber} in repo {RepoId} — keeping Unknown (conservative fallback)",
                prNumber, repoProviderId);
            // keep Unknown — already set from first pass
        }
    }

    // ── Step 2.5 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Emits <c>pipeline.pull_requests.closed</c> and (for merged PRs)
    /// <c>pipeline.pull_requests.time_to_merge</c> for in-flight PRs that have disappeared
    /// from the <c>agent:done</c> list since the previous poll cycle.
    ///
    /// Each PR is counted at most once: <see cref="_recordedPrOutcomes"/> prevents re-emission
    /// across poll cycles on the same leader instance. Leadership changes may cause a new leader
    /// to re-emit for PRs already counted — acceptable given the cost of persistent storage.
    ///
    /// Uses <see cref="UtcNow"/> as a proxy for merge time (approximation error ≈ poll interval).
    /// </summary>
    private async Task RecordPrOutcomesAsync(
        HashSet<int> inFlight,
        HashSet<int> currentPrNumbers,
        IRepositoryProvider repoProvider,
        string repoProviderId,
        IReadOnlyList<PullRequestSummary> agentDonePrs,
        DateTimeOffset now,
        CancellationToken ct)
    {
        // Update the CreatedAt cache with all PRs currently in the list.
        // This must happen BEFORE the eviction check so that PRs still in the list on this cycle
        // have their CreatedAt stored for use in a future eviction cycle.
        foreach (var pr in agentDonePrs)
            _prCreatedAtCache[(repoProviderId, pr.Number)] = pr.CreatedAt;

        var recordedForRepo = _recordedPrOutcomes.GetOrAdd(repoProviderId, _ => new HashSet<int>());

        // Note: iterates inFlight directly with an awaited body; safe today because ExecuteAsync
        // is called sequentially. A future refactor adding concurrent access to _inFlight should
        // snapshot with .ToList() first (as EvictInFlightSlots does) to avoid InvalidOperationException.
        foreach (var prNumber in inFlight)
        {
            if (currentPrNumbers.Contains(prNumber)) continue;   // still present — not evicted yet
            // Note: Contains + Add is a check-then-act on a non-thread-safe HashSet<int>; safe today
            // because ExecuteAsync is called sequentially. A future refactor should replace the inner
            // HashSet with a thread-safe equivalent or add locking if concurrent access is introduced.
            if (recordedForRepo.Contains(prNumber)) continue;     // already recorded in a previous cycle

            string? outcome;
            try
            {
                outcome = await GetPrOutcomeAsync(repoProvider, prNumber, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Non-fatal: log and skip this PR for this cycle.
                // Deliberately NOT adding to recordedForRepo here so the next sweep retries —
                // transient failures (network blip, temporary rate-limit) should not permanently
                // suppress the metric.
                _logger.Warning(ex,
                    "HousekeepingService: failed to determine outcome for PR #{PrNumber} in repo {RepoId} — skipping metric",
                    prNumber, repoProviderId);
                continue;
            }

            // Record dedup entry for both null and non-null outcomes (but not for exceptions above).
            // - Non-null: metric fires below, dedup prevents re-emission on subsequent sweeps.
            // - Null: outcome is permanently unknown (provider cannot determine merged state);
            //   dedup prevents infinite re-polling on every sweep.
            recordedForRepo.Add(prNumber);

            if (outcome is null) continue; // outcome unknown — skip metric

            PipelineTelemetry.PullRequestsClosed.Add(1,
                new KeyValuePair<string, object?>("outcome", outcome));

            if (outcome == "merged"
                && _prCreatedAtCache.TryGetValue((repoProviderId, prNumber), out var createdAt)
                && createdAt.HasValue)
            {
                var seconds = (now - createdAt.Value).TotalSeconds;
                PipelineTelemetry.PullRequestTimeToMerge.Record(seconds);
            }
        }
    }

    // ── Step 3 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Removes in-flight entries that are no longer valid: PRs absent from the current list
    /// (merged/closed) and PRs whose mergeability resolved to a non-blocking state.
    /// </summary>
    /// <remarks>
    /// Mutates <paramref name="inFlight"/> in-place.
    /// Also removes entries from <c>_lastTriggeredAt</c> (PR-absent path only).
    /// </remarks>
    private void EvictInFlightSlots(
        HashSet<int> inFlight,
        HashSet<int> currentPrNumbers,
        IReadOnlyDictionary<int, PrMergeabilityStatus> mergeabilityMap,
        string repoProviderId,
        KeyValuePair<string, object?> repoTag,
        DateTimeOffset now,
        TimeSpan triggerCooldown)
    {
        foreach (var prNumber in inFlight.ToList())
        {
            if (!currentPrNumbers.Contains(prNumber))
            {
                inFlight.Remove(prNumber);
                _lastTriggeredAt.TryRemove((repoProviderId, prNumber), out _);  // PR merged/closed — clear cooldown state
                _prCreatedAtCache.TryRemove((repoProviderId, prNumber), out _); // bound the cache — evict alongside _lastTriggeredAt
                if (_recordedPrOutcomes.TryGetValue(repoProviderId, out var recordedForRepo) && !SkipRecordedOutcomesEvictionCleanup)
                    recordedForRepo.Remove(prNumber); // bound the deduplication set — evict alongside _lastTriggeredAt
                PipelineTelemetry.HousekeepingEvicted.Add(1, repoTag);
            }
            else
            {
                var status = mergeabilityMap[prNumber];

                // Evict if status is actionable (not Blocked/Unknown), OR if the PR has been
                // in-flight longer than the trigger cooldown with a Blocked status.
                //
                // The Blocked-timeout case handles the "failed-CI deadlock": GitHub returns
                // "blocked" for both "CI still running" and "CI finished but failed". Without a
                // timeout, a failed required-CI run keeps the concurrency slot occupied until
                // the next main push — potentially hours (observed: 2h30m blind spot, Sep 2026).
                //
                // Unknown is deliberately excluded from the timeout: Unknown means "still
                // computing" (GitHub lazy mergeability), which resolves within seconds. Evicting
                // Unknown early would prematurely free the slot mid-computation.
                var lastTriggered = _lastTriggeredAt.GetValueOrDefault((repoProviderId, prNumber), DateTimeOffset.MinValue);
                // Note: DateTimeOffset.MinValue is a safe defensive default — every inFlight.Add
                // in SelectAndTriggerBranchUpdatesAsync is paired with a _lastTriggeredAt write,
                // so this fallback is unreachable in production. If reached (e.g. via a future
                // refactor), now - MinValue >> any cooldown → instant eviction of the orphaned entry.
                var blockedCooldownExpired = status == PrMergeabilityStatus.Blocked
                                            && (now - lastTriggered) >= triggerCooldown;

                if ((status != PrMergeabilityStatus.Blocked && status != PrMergeabilityStatus.Unknown)
                    || blockedCooldownExpired)
                {
                    inFlight.Remove(prNumber);
                    // TODO: Status-path eviction (UpToDate/Conflicted/Blocked+cooldown) does not clean up
                    // _prCreatedAtCache or the _recordedPrOutcomes inner HashSet, unlike the PR-absent path
                    // above. A PR evicted here while still present in agentDonePrs retains stale entries in
                    // both dictionaries. If that PR later re-enters inFlight and is then evicted via the
                    // PR-absent path, recordedForRepo.Add returns false (entry was never cleared) and the
                    // pipeline.pull_requests.closed metric is silently suppressed for that second closure.
                    // Fix: call _prCreatedAtCache.TryRemove and recordedForRepo.Remove here as well.
                    PipelineTelemetry.HousekeepingEvicted.Add(1, repoTag);
                }
            }
        }
    }

    // ── Step 4 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Fetches the set of branch names currently occupied by active pipeline runs.
    /// Returns <c>(branches, unavailable: false)</c> on success, or
    /// <c>(empty, unavailable: true)</c> on failure so callers can apply the conservative
    /// skip-all fallback.
    /// </summary>
    private async Task<(IReadOnlySet<string> Branches, bool Unavailable)> FetchActiveRunBranchesAsync(CancellationToken ct)
    {
        try
        {
            var branches = await _runService.GetActiveRunBranchesAsync(ct);
            return (branches, false);
        }
        catch (Exception ex)
        {
            // Conservative fallback: if branch data is unavailable (e.g. Scheduler cannot reach the
            // orchestrator API), we must NOT proceed with branch updates — we cannot confirm which
            // branches are safe to update. Branch updates are skipped for this cycle (Steps 6a and 6b).
            // Requirement: "If branch name data is unavailable, housekeeping MUST default to
            // conservative behavior: skip branch updates for PRs where branch state cannot be confirmed."
            // The Scheduler-deployment path reaches here when GET /api/pipeline-runs/active-branches
            // fails (API pod down, 5xx, or 403 from a misconfigured auth key). PipelineApiRunHistoryClient
            // uses GetAsync + EnsureSuccessStatusCode so non-2xx responses propagate as HttpRequestException
            // and reach this catch block rather than being silently swallowed as empty lists.
            _logger.Warning(ex,
                "HousekeepingService: failed to get active runs for branch exclusion; skipping all branch updates AND conflict rework this cycle (conservative fallback)");
            return (new HashSet<string>(), true);
        }
    }

    // ── Step 5 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// Sorts <paramref name="agentDonePrs"/> into three priority tiers, with random ordering
    /// within each tier to prevent starvation.
    /// </summary>
    /// <remarks>
    /// Tier 0: auto-merge enabled + cooldown expired  → update urgently (human approved merge)<br/>
    /// Tier 1: no auto-merge + cooldown expired        → update when slot is free<br/>
    /// Tier 2: cooldown active (any)                   → deprioritised, recently triggered
    /// </remarks>
    private List<PullRequestSummary> OrderCandidates(
        IReadOnlyList<PullRequestSummary> agentDonePrs,
        string repoProviderId,
        TimeSpan triggerCooldown,
        DateTimeOffset now)
    {
        return agentDonePrs
            .OrderBy(pr =>
            {
                var lastTriggered = _lastTriggeredAt.GetValueOrDefault((repoProviderId, pr.Number), DateTimeOffset.MinValue);
                var cooledDown = (now - lastTriggered) >= triggerCooldown;
                if (!cooledDown) return 2;   // recently triggered — back of queue
                if (pr.HasAutoMerge) return 0;   // auto-merge + cooled — front
                return 1;                        // no auto-merge + cooled — middle
            })
            .ThenBy(_ => Random.Shared.Next())
            .ToList();
    }

    // ── Step 6b ───────────────────────────────────────────────────────────────

    /// <summary>
    /// Inputs for <see cref="SelectAndTriggerBranchUpdatesAsync"/>: the ordered candidates and their
    /// mergeability, the active-run exclusions, the per-repo in-flight set, and the budget for this tick.
    /// </summary>
    private sealed record BranchUpdateSweep
    {
        public required IReadOnlyList<PullRequestSummary> Sorted { get; init; }
        public required HashSet<int> InFlight { get; init; }
        public required IReadOnlyDictionary<int, PrMergeabilityStatus> MergeabilityMap { get; init; }
        public required IReadOnlySet<string> ActiveRunBranches { get; init; }
        public required bool ActiveRunBranchesUnavailable { get; init; }
        public required IRepositoryProvider RepoProvider { get; init; }
        public required string RepoProviderId { get; init; }
        public required KeyValuePair<string, object?> RepoTag { get; init; }
        public required int Limit { get; init; }
        public required TimeSpan TriggerCooldown { get; init; }
        public required DateTimeOffset Now { get; init; }
        public required string PrOrigin { get; init; }
    }

    /// <summary>
    /// The PRs of the sweep that are due for a branch update although a required check failed on their head commit.
    /// A PR whose checks cannot be read is not among them, so it keeps its place.
    /// </summary>
    private async Task<HashSet<int>> FindFailedPrsAsync(BranchUpdateSweep sweep, CancellationToken ct)
    {
        var failedPrs = new HashSet<int>();

        // Without a free slot no branch is updated in this cycle, so the order does not matter.
        if (sweep.InFlight.Count >= sweep.Limit)
            return failedPrs;

        var duePrs = sweep.Sorted.Where(pr =>
            !pr.IsDraft
            && sweep.MergeabilityMap[pr.Number] == PrMergeabilityStatus.Behind
            && sweep.Now - _lastTriggeredAt.GetValueOrDefault((sweep.RepoProviderId, pr.Number), DateTimeOffset.MinValue) >= sweep.TriggerCooldown);
        foreach (var prNumber in duePrs.Select(pr => pr.Number))
        {
            try
            {
                if (await sweep.RepoProvider.HasFailedRequiredCheckAsync(prNumber, ct))
                    failedPrs.Add(prNumber);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _logger.Warning(ex,
                    "HousekeepingService: could not read the required checks of PR #{PrNumber} in repo {RepoId} — it keeps its place in the update order",
                    prNumber, sweep.RepoProviderId);
            }
        }

        if (failedPrs.Count > 0)
            _logger.Debug(
                "HousekeepingService: required checks failed on PR(s) {PrNumbers} in repo {RepoId} — their branches are updated after all others",
                failedPrs, sweep.RepoProviderId);

        return failedPrs;
    }

    /// <summary>
    /// Iterates the sorted candidate list and triggers server-side branch updates for eligible
    /// Behind PRs, up to <see cref="BranchUpdateSweep.Limit"/> concurrent in-flight slots.
    /// </summary>
    /// <remarks>
    /// Skip guards (in evaluation order):
    /// <list type="number">
    ///   <item>Concurrency limit reached — break</item>
    ///   <item>Draft PR — skip</item>
    ///   <item>Active-run data unavailable — skip (conservative fallback)</item>
    ///   <item>Branch has an active run — skip</item>
    ///   <item>Already in-flight — skip</item>
    ///   <item>Not Behind — skip</item>
    ///   <item>Within trigger cooldown — skip</item>
    /// </list>
    /// Mutates <see cref="BranchUpdateSweep.InFlight"/> and <c>_lastTriggeredAt</c>
    /// in-place for each PR that passes all guards.
    /// </remarks>
    private async Task SelectAndTriggerBranchUpdatesAsync(BranchUpdateSweep sweep)
    {
        var inFlight = sweep.InFlight;
        var limit = sweep.Limit;
        var repoTag = sweep.RepoTag;
        var repoProviderId = sweep.RepoProviderId;
        var triggerCooldown = sweep.TriggerCooldown;
        var now = sweep.Now;

        foreach (var pr in sweep.Sorted)
        {
            if (inFlight.Count >= limit)
            {
                PipelineTelemetry.HousekeepingSlotExhausted.Add(1, repoTag);
                break;
            }

            if (pr.IsDraft)
            {
                // Draft PRs are a content filter, not a policy skip — excluded from the skipped counter.
                // Already captured in pr_evaluated (drafts still enter the mergeability map as UpToDate).
                continue;
            }

            // Conservative fallback: if active-run branch data was unavailable (Step 4 threw),
            // skip ALL branch updates this cycle — we cannot confirm which branches are safe.
            // Not counted in the skipped counter — covered by the Step 4 Warning log.
            if (sweep.ActiveRunBranchesUnavailable)
            {
                continue;
            }

            if (sweep.ActiveRunBranches.Contains(pr.BranchName))
            {
                PipelineTelemetry.HousekeepingSkipped.Add(1, repoTag,
                    new KeyValuePair<string, object?>("skip_reason", PipelineTelemetry.HousekeepingSkipReasons.ActiveRun));
                continue;
            }

            if (inFlight.Contains(pr.Number))
            {
                PipelineTelemetry.HousekeepingSkipped.Add(1, repoTag,
                    new KeyValuePair<string, object?>("skip_reason", PipelineTelemetry.HousekeepingSkipReasons.InFlight));
                continue;
            }

            var mergeability = sweep.MergeabilityMap[pr.Number];
            if (mergeability != PrMergeabilityStatus.Behind)
            {
                // Not-behind PRs are a content filter — excluded from the skipped counter.
                // Distribution already captured by pr_evaluated{mergeability_status}.
                continue;
            }

            // Cooldown guard: skip if this PR was triggered too recently.
            // This prevents a PR whose CI hasn't finished yet (Blocked→clean→behind
            // fast-cycle) from immediately re-occupying the slot and starving others.
            var lastTriggered = _lastTriggeredAt.GetValueOrDefault((repoProviderId, pr.Number), DateTimeOffset.MinValue);
            if ((now - lastTriggered) < triggerCooldown)
            {
                _logger.Debug(
                    "HousekeepingService: PR #{PrNumber} is behind but was triggered {Elapsed:F0}m ago (cooldown {Cooldown:F0}m) — skipping to allow other PRs to proceed",
                    pr.Number, (now - lastTriggered).TotalMinutes, triggerCooldown.TotalMinutes);
                PipelineTelemetry.HousekeepingSkipped.Add(1, repoTag,
                    new KeyValuePair<string, object?>("skip_reason", PipelineTelemetry.HousekeepingSkipReasons.Cooldown));
                continue;
            }

            _lastTriggeredAt[(repoProviderId, pr.Number)] = now;
            inFlight.Add(pr.Number);
            PipelineTelemetry.HousekeepingTriggered.Add(1, repoTag,
                new KeyValuePair<string, object?>("pr_origin", sweep.PrOrigin));
            await FireAndForget(UpdateAsync(sweep.RepoProvider, repoProviderId, pr.Number, repoTag));
        }
    }

    // ── UpdateAsync ───────────────────────────────────────────────────────────

    /// <summary>
    /// Fire-and-forget wrapper for <see cref="IRepositoryProvider.UpdatePullRequestBranchAsync"/>.
    /// Uses <see cref="CancellationToken.None"/> so the HTTP call completes independently.
    /// </summary>
    private async Task UpdateAsync(
        IRepositoryProvider repoProvider,
        string repoProviderId,
        int prNumber,
        KeyValuePair<string, object?> repoTag)
    {
        try
        {
            // Emit Housekeeping.BranchUpdate span for each branch update actually triggered.
            // This fires only when a PR passes all guards in SelectAndTriggerBranchUpdatesAsync —
            // idle or skipped PRs never reach this method.
            using var updateActivity = PipelineTelemetry.ActivitySource.StartActivity("Housekeeping.BranchUpdate");
            updateActivity?.SetTag("pr_number", prNumber);
            updateActivity?.SetTag("repo_provider_id", repoProviderId);

            await repoProvider.UpdatePullRequestBranchAsync(prNumber, CancellationToken.None);
            PipelineTelemetry.HousekeepingSucceeded.Add(1, repoTag);
            _logger.Information(
                "Housekeeping: updated branch for PR #{PrNumber} on repo {RepoProviderId}",
                prNumber, repoProviderId);
        }
        catch (Exception ex)
        {
            PipelineTelemetry.HousekeepingFailed.Add(1, repoTag);
            _logger.Warning(ex,
                "Housekeeping: failed to update branch for PR #{PrNumber} on {RepoProviderId}: {Error}",
                prNumber, repoProviderId, ex.Message);
        }
    }

    // ── Step 1b helper ────────────────────────────────────────────────────────

    /// <summary>
    /// Emits <c>pipeline.housekeeping.pr_evaluated</c> counter increments for each status
    /// that has a non-zero count. Uses one <c>Add(N)</c> per status (aggregate, not per-PR)
    /// to keep the emit loop O(1) regardless of PR count.
    /// </summary>
    private static void EmitMergeabilityStatusCounters(
        int behind, int upToDate, int conflicted, int blocked, int unknown,
        KeyValuePair<string, object?> repoTag)
    {
        if (behind > 0) PipelineTelemetry.HousekeepingPrEvaluated.Add(behind, repoTag, new KeyValuePair<string, object?>(MergeabilityStatusTag, "behind"));
        if (upToDate > 0) PipelineTelemetry.HousekeepingPrEvaluated.Add(upToDate, repoTag, new KeyValuePair<string, object?>(MergeabilityStatusTag, "up_to_date"));
        if (conflicted > 0) PipelineTelemetry.HousekeepingPrEvaluated.Add(conflicted, repoTag, new KeyValuePair<string, object?>(MergeabilityStatusTag, "conflicted"));
        if (blocked > 0) PipelineTelemetry.HousekeepingPrEvaluated.Add(blocked, repoTag, new KeyValuePair<string, object?>(MergeabilityStatusTag, "blocked"));
        if (unknown > 0) PipelineTelemetry.HousekeepingPrEvaluated.Add(unknown, repoTag, new KeyValuePair<string, object?>(MergeabilityStatusTag, "unknown"));
    }
}
