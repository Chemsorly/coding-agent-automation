using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Priority-based dispatch logic across triage/PR/decomposition/issue queues.
/// Selects the highest-priority eligible queue type each iteration, in <see cref="PipelineConfiguration.DispatchOrder"/>
/// (default: Triage, PullRequests, Decomposition, Issues). Within each type, FIFO order is
/// preserved by the per-queue dequeue logic.
/// </summary>
/// <remarks>
/// Split into partial classes by work type for maintainability:
/// <list type="bullet">
///   <item><description><c>DispatchScheduler.cs</c> — shared state, constructor, orchestration loop, nested types</description></item>
///   <item><description><c>DispatchScheduler.Issues.cs</c> — issue dispatch round methods</description></item>
///   <item><description><c>DispatchScheduler.Reviews.cs</c> — PR review and PR rework dispatch round methods</description></item>
///   <item><description><c>DispatchScheduler.Decomposition.cs</c> — decomposition dispatch round methods</description></item>
///   <item><description><c>DispatchScheduler.Triage.cs</c> — triage dispatch round methods</description></item>
///   <item><description><c>DispatchScheduler.Helpers.cs</c> — shared dispatch helpers used by all round methods</description></item>
/// </list>
/// </remarks>
internal sealed partial class DispatchScheduler
{
    private const string UnknownProjectName = "Unknown";
    private readonly IDispatchRunCreator _orchestration;
    private readonly IDispatchOrchestrationService _dispatchOrchestration;
    private readonly IDependencyChecker? _dependencyChecker;
    private readonly ProviderCacheManager _cacheManager;
    private readonly Serilog.ILogger _logger;

    internal DispatchScheduler(
        IDispatchRunCreator orchestration,
        IDispatchOrchestrationService dispatchOrchestration,
        IDependencyChecker? dependencyChecker,
        ProviderCacheManager cacheManager,
        Serilog.ILogger logger)
    {
        _orchestration = orchestration;
        _dispatchOrchestration = dispatchOrchestration;
        _dependencyChecker = dependencyChecker;
        _cacheManager = cacheManager;
        _logger = logger;
    }

    /// <summary>
    /// Represents the queue type to process, in priority order (PullRequests &gt; Decomposition &gt; Triage &gt; Issues).
    /// </summary>
    internal enum DispatchTurn { Issues = 0, PullRequests = 1, Decomposition = 2, Triage = 3 }

    /// <summary>
    /// Outcome of a single dispatch attempt via <see cref="DispatchViaOrchestrationAsync"/>.
    /// Used to distinguish a genuine dispatch from a 409 duplicate-skip and a prepare failure.
    /// </summary>
    internal enum DispatchAttemptOutcome
    {
        /// <summary>The work item was successfully enqueued as Pending.</summary>
        Dispatched,
        /// <summary>A live WorkItem already exists for this issue (HTTP 409). Do not count as dispatched.</summary>
        AlreadyQueued,
        /// <summary>Prepare returned null (no eligible agent) or distribution failed.</summary>
        Failed
    }

    /// <summary>
    /// Result of a single-template dispatch attempt within <see cref="DispatchRoundAsync"/>.
    /// </summary>
    internal readonly record struct DispatchAttemptResult(bool Dispatched, bool Attempted = true, bool AbortRemaining = false)
    {
        /// <summary>No candidate found for this template — skip it.</summary>
        public static readonly DispatchAttemptResult Skip = new(false, Attempted: false);

        /// <summary>Abort remaining templates (e.g., concurrency limit reached).</summary>
        public static readonly DispatchAttemptResult Abort = new(false, Attempted: false, AbortRemaining: true);
    }

    /// <summary>
    /// Result of a full dispatch cycle returned to the caller.
    /// </summary>
    internal readonly record struct DispatchResult(int ProcessedCount, int FailedCount);

    /// <summary>
    /// Bundles all queue state and callbacks for a single fair round-robin dispatch cycle.
    /// Passed to <see cref="DispatchFairRoundRobinAsync"/> instead of individual parameters,
    /// eliminating the S107 excessive-parameter violation.
    /// </summary>
    internal sealed class DispatchRoundRobinRequest
    {
        /// <summary>Templates eligible to receive dispatch in this cycle.</summary>
        public required IReadOnlyList<PipelineJobTemplate> PollableTemplates { get; init; }

        /// <summary>Flattened template-project pairs for project context resolution.</summary>
        public required IReadOnlyList<(PipelineJobTemplate Template, PipelineProject Project)> FlattenedTemplates { get; init; }

        /// <summary>Pipeline configuration for this dispatch cycle.</summary>
        public required PipelineConfiguration Config { get; init; }

        /// <summary>Maximum number of runs to dispatch in this cycle. Zero = unlimited.</summary>
        public required int MaxRunsPerCycle { get; init; }

        /// <summary>Issue identifiers already processing in this cycle (dedup).</summary>
        public required HashSet<(IssueIdentifier IssueIdentifier, ProviderConfigId IssueProviderConfigId)> ActiveIssueIdentifiers { get; init; }

        /// <summary>Per-template queues of implementation issues to dispatch.</summary>
        public required Dictionary<string, List<IssueSummary>> IssueQueues { get; init; }

        /// <summary>Per-template queues of PR reviews to dispatch.</summary>
        public required Dictionary<string, List<PullRequestSummary>> PrQueues { get; init; }

        /// <summary>
        /// Per-template queues of decomposition epics to dispatch, each with the tracker the epic lives in.
        /// A project's executor template also holds the project epics.
        /// </summary>
        public required Dictionary<string, List<EpicCandidate>> DecompositionQueues { get; init; }

        /// <summary>
        /// Per-template queues of <c>agent:triage</c> issues to dispatch, each with the tracker the issue lives in.
        /// A project's triage executor also holds the triage issues of the project's epic tracker.
        /// </summary>
        public Dictionary<string, List<TriageCandidate>> TriageQueues { get; init; } = new(StringComparer.Ordinal);

        /// <summary>
        /// Per-template queues of PRs labelled <c>agent:rework</c> to dispatch. A rework is pull request work: it
        /// shares the PullRequests turn with the reviews and needs a template with ImplementationEnabled.
        /// </summary>
        public Dictionary<string, List<PullRequestSummary>> ReworkQueues { get; init; } = new(StringComparer.Ordinal);

        /// <summary>Callback to report current dispatch status string.</summary>
        public required Action<string> ReportStatus { get; init; }

        /// <summary>Callback to report the current issue identifier being dispatched.</summary>
        public required Action<string?> ReportIssue { get; init; }

        /// <summary>Callback to notify UI of a state change.</summary>
        public required Action NotifyChange { get; init; }

        /// <summary>
        /// Count of decomposition WorkItems currently active (Pending, Dispatched, or Running)
        /// across all poll cycles, loaded at cycle start via
        /// <see cref="IWorkDistributor.GetActiveDecompositionCountAsync"/>.
        /// Used to enforce <see cref="PipelineConfiguration.MaxConcurrentDecompositions"/>
        /// across cycles, not just within the current cycle.
        /// </summary>
        public int ActiveDecompositionCount { get; init; }
    }

    /// <summary>
    /// Bundles template, queue, and callback context shared by all private round-dispatch helpers.
    /// </summary>
    private sealed class RoundDispatchContext
    {
        public required IReadOnlyList<PipelineJobTemplate> PollableTemplates { get; init; }
        public required HashSet<(IssueIdentifier IssueIdentifier, ProviderConfigId IssueProviderConfigId)> ActiveIssueIdentifiers { get; init; }
        public required Dictionary<string, PipelineProject> TemplateProjectLookup { get; init; }
        public required Action<string?> TrackingReportIssue { get; init; }
        public required Action<string> ReportStatus { get; init; }
        public required Action NotifyChange { get; init; }
        public required int RemainingBudget { get; init; }
        public required Func<string?> GetCurrentIssueIdentifier { get; init; }
    }

    /// <summary>
    /// Fair dispatch — three-way interleaved round-robin (issues → PRs → decomposition).
    /// </summary>
    internal async Task<DispatchResult> DispatchFairRoundRobinAsync(
        DispatchRoundRobinRequest request,
        CancellationToken stoppingToken,
        CancellationToken ct)
    {
        var (totalBudget, issueFloor, floorEnabled, priorityBudget) = ComputeCycleBudget(request);

        int remaining = priorityBudget;
        int processedCount = 0;
        int failedCount = 0;

        // Use the API-backed count loaded at cycle start — GetAllActiveRuns() always returns []
        // in the Scheduler process (SchedulerRunQueryService stub), so the cross-cycle cap would
        // otherwise be ineffective. activeDecompositionCount is incremented below as new
        // decompositions are dispatched within this cycle.
        int activeDecompositionCount = request.ActiveDecompositionCount;

        var cycleStateCaches = new Dictionary<string, Dictionary<int, bool>>(StringComparer.Ordinal);
        var templateProjectLookup = request.FlattenedTemplates.ToDictionary(ft => ft.Template.Id, ft => ft.Project);

        string? lastReportedIssue = null;
        var trackingReportIssue = (string? id) => { lastReportedIssue = id; request.ReportIssue(id); };

        bool issueDispatchedThisCycle = false;
        bool reclaimApplied = false;

        while (remaining > 0 && !ct.IsCancellationRequested)
        {
            var (hasIssues, hasPrs, hasDecomp, hasTriage) = ComputeQueueAvailability(request, activeDecompositionCount);
            var (foundTurn, selectedTurn) = TrySelectHighestPriorityQueue(
                hasIssues, hasPrs, hasDecomp, hasTriage, request.Config.DispatchOrder);
            if (!foundTurn) break;

            var roundCtx = new RoundDispatchContext
            {
                PollableTemplates = request.PollableTemplates,
                ActiveIssueIdentifiers = request.ActiveIssueIdentifiers,
                TemplateProjectLookup = templateProjectLookup,
                TrackingReportIssue = trackingReportIssue,
                ReportStatus = request.ReportStatus,
                NotifyChange = request.NotifyChange,
                RemainingBudget = remaining,
                GetCurrentIssueIdentifier = () => lastReportedIssue
            };

            var turnResult = await ExecuteTurnAsync(
                selectedTurn, request, roundCtx, cycleStateCaches,
                new TurnEligibility(hasIssues, hasPrs, hasDecomp, hasTriage, activeDecompositionCount),
                stoppingToken, ct);

            remaining -= turnResult.Consumed;
            processedCount += turnResult.Processed;
            failedCount += turnResult.Failed;
            activeDecompositionCount += turnResult.AdditionalDecomp;

            if (turnResult.IssueMadeProgress && !issueDispatchedThisCycle)
            {
                issueDispatchedThisCycle = true;
                // The floor pass is guarded by issueDispatchedThisCycle, so it will be
                // skipped now that issues have been dispatched in the priority loop.
                // Reclaim the pre-reserved floor slots back into `remaining` so the loop
                // can continue up to MaxRunsPerCycle instead of silently abandoning them.
                // Math.Min caps the reclaim to actual available capacity, preventing
                // over-dispatch even when MinIssueSlots >= MaxRunsPerCycle.
                (remaining, reclaimApplied) = ReclaimFloorSlots(
                    floorEnabled, reclaimApplied, issueFloor, totalBudget, remaining, processedCount + failedCount);
            }

            if (ct.IsCancellationRequested || remaining <= 0) break;
            // NOTE [WARNING]: Treating a 409 as DispatchAttemptResult.Skip (Attempted=false) means
            // AnyProgress stays false when every template in a round returns Skip (AlreadyQueued).
            // For PR and decomposition queues (which have no floor pass), a single leading 409 in
            // the queue causes the outer while-loop to break here, stranding subsequent items in that
            // queue until the next poll cycle. Example: single template with [PR_A→409, PR_B, PR_C] —
            // PR_A returns Skip, AnyProgress=false, loop breaks; PR_B and PR_C are deferred one cycle.
            // Issues are shielded by RunFloorPassAsync. To fix, consider setting madeProgress=true on
            // AlreadyQueued while still not incrementing processed/consumed, or keep a separate
            // "hasSkipped" flag that prevents the AnyProgress break when only 409s were seen.
            if (!turnResult.AnyProgress) break;
        }

        // Floor pass: if Issues were present but never dispatched in the priority loop,
        // spend the reserved floor slots exclusively for Issues.
        var floorResult = await RunFloorPassAsync(
            request,
            new FloorPassBudget(floorEnabled, issueDispatchedThisCycle, issueFloor,
                totalBudget, processedCount, failedCount, activeDecompositionCount),
            templateProjectLookup, trackingReportIssue, cycleStateCaches,
            stoppingToken, ct);
        remaining -= floorResult.Consumed;
        processedCount += floorResult.Processed;
        failedCount += floorResult.Failed;

        // Compute total budget remaining for telemetry (accounts for both priority loop and floor pass).
        int totalRemaining = ComputeTotalRemaining(totalBudget, remaining, processedCount + failedCount);

        EmitSkippedMaxRunsTelemetry(request, totalRemaining);

        return new DispatchResult(processedCount, failedCount);
    }

    /// <summary>
    /// Computes the cycle budget and the issue floor reservation for <see cref="DispatchFairRoundRobinAsync"/>.
    /// </summary>
    private static (int TotalBudget, int IssueFloor, bool FloorEnabled, int PriorityBudget) ComputeCycleBudget(
        DispatchRoundRobinRequest request)
    {
        int totalBudget = request.MaxRunsPerCycle > 0 ? request.MaxRunsPerCycle : int.MaxValue;

        // Compute the floor reservation: reduce the priority-loop budget by MinIssueSlots
        // so the floor pass always has budget available. The reservation only applies when:
        //   - MinIssueSlots > 0 (floor enabled)
        //   - MaxRunsPerCycle == 0 (unlimited) or >= 2 (enough budget to reserve)
        //   - Issues are actually present in the queues (no point reserving if there are no issues)
        int issueFloor = request.Config.MinIssueSlots;
        bool issuesPresent = HasEligible(request.PollableTemplates, request.IssueQueues, t => t.ImplementationEnabled);
        bool floorEnabled = issueFloor > 0
            && (request.MaxRunsPerCycle == 0 || request.MaxRunsPerCycle >= 2)
            && issuesPresent;

        // Priority-loop budget is reduced by the floor reservation, but capped at totalBudget - 1
        // (minimum 1 so the loop can still run). For unlimited budgets, no reduction needed —
        // in unlimited mode, PRs can never truly exhaust the budget; the floor is still useful
        // if the PR queue is infinite, but we handle it via the floor-fires-always path below.
        // When Issues are dispatched inside the priority loop, the floor pass is skipped
        // (issueDispatchedThisCycle=true). In that case the reserved slots are reclaimed back
        // into `remaining` the first time an issue turn makes progress, allowing the loop to
        // continue up to MaxRunsPerCycle. See ReclaimFloorSlots.
        int priorityBudget = floorEnabled && totalBudget != int.MaxValue
            ? Math.Max(totalBudget - issueFloor, 1)
            : totalBudget;

        return (totalBudget, issueFloor, floorEnabled, priorityBudget);
    }

    /// <summary>
    /// Reclaims the pre-reserved issue floor slots back into the priority-loop budget, at most once
    /// per cycle and capped to the capacity left in <paramref name="totalBudget"/>.
    /// Returns the updated remaining budget and reclaim flag.
    /// </summary>
    private static (int Remaining, bool ReclaimApplied) ReclaimFloorSlots(
        bool floorEnabled, bool reclaimApplied, int issueFloor, int totalBudget, int remaining, int usedSlots)
    {
        if (!floorEnabled || reclaimApplied || totalBudget == int.MaxValue)
            return (remaining, reclaimApplied);

        int reclaimable = Math.Min(issueFloor, totalBudget - usedSlots);
        return reclaimable > 0
            ? (remaining + reclaimable, true)
            : (remaining, reclaimApplied);
    }

    /// <summary>
    /// Computes the total budget remaining after the priority loop and the floor pass.
    /// Math.Max(0, ...) guards against the theoretically impossible case where
    /// <paramref name="usedSlots"/> slightly exceeds <paramref name="totalBudget"/> due to future code changes,
    /// ensuring EmitSkippedMaxRunsTelemetry never silently suppresses due to a negative value.
    /// </summary>
    private static int ComputeTotalRemaining(int totalBudget, int remaining, int usedSlots)
    {
        return totalBudget == int.MaxValue
            ? remaining
            : Math.Max(0, totalBudget - usedSlots);
    }

    /// <summary>
    /// The cycle budget state handed from the priority loop to <see cref="RunFloorPassAsync"/>
    /// (groups its parameters for S107).
    /// </summary>
    private readonly record struct FloorPassBudget(
        bool FloorEnabled,
        bool IssueDispatchedThisCycle,
        int IssueFloor,
        int TotalBudget,
        int ProcessedCount,
        int FailedCount,
        int ActiveDecompositionCount);

    /// <summary>
    /// Runs the issue floor pass after the priority loop. If issues were present but never dispatched
    /// in the priority loop, dispatches up to <see cref="FloorPassBudget.IssueFloor"/> additional issue
    /// items to ensure the minimum allocation guarantee is met.
    /// </summary>
    private async Task<(int Consumed, int Processed, int Failed)> RunFloorPassAsync(
        DispatchRoundRobinRequest request,
        FloorPassBudget budget,
        Dictionary<string, PipelineProject> templateProjectLookup,
        Action<string?> trackingReportIssue,
        Dictionary<string, Dictionary<int, bool>> cycleStateCaches,
        CancellationToken stoppingToken,
        CancellationToken ct)
    {
        var (floorEnabled, issueDispatchedThisCycle, issueFloor, totalBudget,
            processedCount, failedCount, activeDecompositionCount) = budget;
        if (!floorEnabled || issueDispatchedThisCycle || ct.IsCancellationRequested)
            return (0, 0, 0);

        var (hasIssues, _, _, _) = ComputeQueueAvailability(request, activeDecompositionCount);
        if (!hasIssues) return (0, 0, 0);

        // Floor budget = reserved slots, capped to the actual remaining cycle budget.
        // For unlimited budgets: use issueFloor directly (no reservation was applied).
        // For finite budgets: cap at (totalBudget - slotsAlreadyUsed) so that the floor
        // pass can never cause total dispatches to exceed MaxRunsPerCycle. Using
        // `issueFloor + remaining` alone would overflow when MinIssueSlots >= MaxRunsPerCycle:
        // the Math.Max(..., 1) clamp forces priorityBudget=1, consuming 1 slot, leaving
        // remaining=0, then floorBudget=issueFloor+0=issueFloor resurrects slots that
        // were never legitimately available (e.g. MinIssueSlots=2, MaxRunsPerCycle=2
        // → priority dispatches 1, floor dispatches 2 → 3 total against a budget of 2).
        int floorBudget = totalBudget == int.MaxValue
            ? issueFloor
            : Math.Min(issueFloor, totalBudget - processedCount - failedCount);

        if (floorBudget <= 0) return (0, 0, 0);

        string? lastReportedIssue = null;
        var floorCtx = new RoundDispatchContext
        {
            PollableTemplates = request.PollableTemplates,
            ActiveIssueIdentifiers = request.ActiveIssueIdentifiers,
            TemplateProjectLookup = templateProjectLookup,
            TrackingReportIssue = id => { lastReportedIssue = id; trackingReportIssue(id); },
            ReportStatus = request.ReportStatus,
            NotifyChange = request.NotifyChange,
            RemainingBudget = floorBudget,
            GetCurrentIssueIdentifier = () => lastReportedIssue
        };
        var (_, count, p, f) = await DispatchIssueRoundAsync(
            floorCtx, request.IssueQueues, cycleStateCaches, stoppingToken, ct);
        // NOTE: [WARNING] In the unlimited-budget path, `remaining` in the caller is
        // `int.MaxValue - n` (still effectively int.MaxValue), so subtracting `count`
        // does not change the observable value. For telemetry, `totalRemaining` in the
        // unlimited-budget branch uses `remaining` directly, which is not meaningful
        // after the floor pass — it does not reflect floor-dispatched items. The
        // `remaining` variable is the wrong source of truth for unlimited-budget
        // telemetry; consider tracking floor-dispatched items separately.
        return (count, p, f);
    }

    private readonly record struct TurnResult(
        bool IssueMadeProgress, bool PrMadeProgress, bool DecompMadeProgress, bool TriageMadeProgress,
        int Consumed, int Processed, int Failed, int AdditionalDecomp)
    {
        public bool AnyProgress => IssueMadeProgress || PrMadeProgress || DecompMadeProgress || TriageMadeProgress;
    }

    /// <summary>
    /// Groups the queue eligibility flags for <see cref="ExecuteTurnAsync"/> to reduce its
    /// parameter count (S107).
    /// </summary>
    private readonly record struct TurnEligibility(
        bool HasIssues,
        bool HasPrs,
        bool HasDecomp,
        bool HasTriage,
        int ActiveDecompositionCount);

    /// <summary>
    /// Executes the dispatch logic for the selected turn (Issues, PullRequests, Decomposition or Triage).
    /// Decomposition covers both repo epics and project epics, which share their executor template's queue.
    /// </summary>
    private async Task<TurnResult> ExecuteTurnAsync(
        DispatchTurn currentTurn,
        DispatchRoundRobinRequest request,
        RoundDispatchContext roundCtx,
        Dictionary<string, Dictionary<int, bool>> cycleStateCaches,
        TurnEligibility eligibility,
        CancellationToken stoppingToken,
        CancellationToken ct)
    {
        bool issueMadeProgress = false, prMadeProgress = false, decompMadeProgress = false, triageMadeProgress = false;
        int consumed = 0, processed = 0, failed = 0, additionalDecomp = 0;

        if (currentTurn == DispatchTurn.Issues && eligibility.HasIssues)
        {
            var (progress, count, p, f) = await DispatchIssueRoundAsync(
                roundCtx, request.IssueQueues, cycleStateCaches, stoppingToken, ct);
            issueMadeProgress = progress; consumed += count; processed += p; failed += f;
        }

        if (currentTurn == DispatchTurn.PullRequests && eligibility.HasPrs)
        {
            var (progress, count, p, f) = await DispatchPrRoundAsync(
                roundCtx, request.PrQueues, request.ReworkQueues, stoppingToken, ct);
            prMadeProgress = progress; consumed += count; processed += p; failed += f;
        }

        if (currentTurn == DispatchTurn.Decomposition && eligibility.HasDecomp)
        {
            var (progress, count, p, f, addl) = await DispatchDecompositionRoundAsync(
                roundCtx, request.DecompositionQueues, request.Config, eligibility.ActiveDecompositionCount, stoppingToken, ct);
            decompMadeProgress = progress; consumed += count; processed += p; failed += f; additionalDecomp += addl;
        }

        if (currentTurn == DispatchTurn.Triage && eligibility.HasTriage)
        {
            var (progress, count, p, f) = await DispatchTriageRoundAsync(
                roundCtx, request.TriageQueues, stoppingToken, ct);
            triageMadeProgress = progress; consumed += count; processed += p; failed += f;
        }

        return new TurnResult(issueMadeProgress, prMadeProgress, decompMadeProgress, triageMadeProgress,
            consumed, processed, failed, additionalDecomp);
    }

    private static void EmitSkippedMaxRunsTelemetry(DispatchRoundRobinRequest request, int remaining)
    {
        if (remaining > 0) return;
        var remainingItems = request.IssueQueues.Values.Sum(q => q.Count)
            + request.PrQueues.Values.Sum(q => q.Count)
            + request.ReworkQueues.Values.Sum(q => q.Count)
            + request.DecompositionQueues.Values.Sum(q => q.Count)
            + request.TriageQueues.Values.Sum(q => q.Count);
        if (remainingItems > 0)
            PipelineTelemetry.LoopDispatchDecisions.Add(remainingItems,
                new KeyValuePair<string, object?>(ActivityTags.Decision, PipelineTelemetry.LoopDecisions.SkippedMaxRuns));
    }

    /// <summary>
    /// Computes whether each queue type has eligible work, respecting decomposition concurrency limits.
    /// Triage has no concurrency cap.
    /// </summary>
    private static (bool hasIssues, bool hasPrs, bool hasDecomp, bool hasTriage) ComputeQueueAvailability(
        DispatchRoundRobinRequest request, int activeDecompositionCount)
    {
        var hasIssues = HasEligible(request.PollableTemplates, request.IssueQueues, t => t.ImplementationEnabled);
        var hasPrs = HasEligible(request.PollableTemplates, request.PrQueues, t => t.ReviewEnabled)
            || HasEligible(request.PollableTemplates, request.ReworkQueues, t => t.ImplementationEnabled);
        var hasDecompItems = HasEligible(request.PollableTemplates, request.DecompositionQueues, t => t.DecompositionEnabled);
        var concurrencyResult = _eligibilityEvaluator.EvaluateConcurrencyLimit(
            activeCount: activeDecompositionCount,
            maxAllowed: request.Config.MaxConcurrentDecompositions);
        var hasDecomp = hasDecompItems && concurrencyResult.IsEligible;
        var hasTriage = HasEligible(request.PollableTemplates, request.TriageQueues, t => t.TriageEnabled);
        return (hasIssues, hasPrs, hasDecomp, hasTriage);
    }

    /// <summary>
    /// Selects the next eligible queue type in <paramref name="dispatchOrder"/> (<see cref="PipelineConfiguration.DispatchOrder"/>;
    /// null is the default: Triage, PullRequests, Decomposition, Issues). Review is the PullRequests turn and
    /// Implementation the Issues turn; Consolidation has no turn in the loop. Within each type, FIFO order is preserved
    /// by the per-queue dequeue logic. Returns (found=false, default) when all queues are exhausted.
    /// </summary>
    internal static (bool found, DispatchTurn selectedTurn) TrySelectHighestPriorityQueue(
        bool hasIssues, bool hasPrs, bool hasDecomp, bool hasTriage = false,
        IReadOnlyList<WorkItemTaskType>? dispatchOrder = null)
    {
        foreach (var taskType in dispatchOrder ?? WorkItemDispatchOrder.Default)
        {
            DispatchTurn? turn = taskType switch
            {
                WorkItemTaskType.Triage when hasTriage => DispatchTurn.Triage,
                WorkItemTaskType.Review when hasPrs => DispatchTurn.PullRequests,
                WorkItemTaskType.Decomposition when hasDecomp => DispatchTurn.Decomposition,
                WorkItemTaskType.Implementation when hasIssues => DispatchTurn.Issues,
                _ => null,
            };
            if (turn is { } selected)
                return (true, selected);
        }
        return (false, default);
    }
}
