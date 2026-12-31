using CodingAgent.Web.Ui;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Services;

/// <summary>An MCP server whose most recent run had a problem with it.</summary>
/// <param name="Reason">"unavailable (needs-auth)", "unavailable (failed)" or "all 3 calls failed (connection 2, auth 1)".</param>
/// <param name="ProblemRuns">Problem runs in a row, newest first, until the last run that used the server without one.</param>
public sealed record McpServerProblem(string Server, string Reason, int ProblemRuns, PipelineRunSummary LastProblemRun);

/// <summary>
/// Aggregation result produced by <see cref="AttentionAggregator.Aggregate"/>.
/// </summary>
public sealed record AttentionResult(
    IReadOnlyList<PipelineRunSummary> NeedsRefinement,
    IReadOnlyList<PipelineRunSummary> FailedRuns,
    IReadOnlyList<PipelineRunSummary> PlansToApprove,
    IReadOnlyList<TriageListItem>? Triages = null,
    IReadOnlyList<McpServerProblem>? McpProblems = null)
{
    /// <summary>Triages waiting for a person: an RCA to review or questions to answer.</summary>
    public IReadOnlyList<TriageListItem> TriagesNeedingYou { get; } = Triages ?? [];

    /// <summary>MCP servers whose most recent run had a problem with them.</summary>
    public IReadOnlyList<McpServerProblem> McpServerProblems { get; } = McpProblems ?? [];

    /// <summary>Sum of all section counts — drives the top-bar badge.</summary>
    public int TotalCount => NeedsRefinement.Count + FailedRuns.Count + PlansToApprove.Count + TriagesNeedingYou.Count + McpServerProblems.Count;
}

/// <summary>
/// Pure, stateless aggregation helper that de-duplicates a flat list of
/// <see cref="PipelineRunSummary"/> objects into the three Attention sections.
///
/// Algorithm:
/// 1. Exclude <see cref="PipelineRunType.Consolidation"/> runs — they are tracked separately (#2567).
/// 2. Group by (IssueIdentifier, normalised run type):
///    - <see cref="PipelineRunType.DecompositionAnalysis"/>, <see cref="PipelineRunType.Decomposition"/> and
///      <see cref="PipelineRunType.EpicReview"/> merge into one bucket ("decomp") so that a later run of the epic
///      supersedes its earlier plan.
///    - All other run types (<see cref="PipelineRunType.Implementation"/>,
///      <see cref="PipelineRunType.Review"/>) keep their own bucket per issue, because a completed
///      code review does not resolve a failed implementation.
/// 3. Pick the most-recent run per group (by <see cref="PipelineRunSummary.StartedAtOffset"/>).
/// 4. Classify the representative:
///    - NeedsRefinement  → AnalysisRecommendation == NotReady
///    - FailedRuns       → <see cref="RunOutcomeDisplay.Classify(PipelineRunSummary)"/> == Failed,
///                         except NotReady runs (those are NeedsRefinement)
///    - PlansToApprove   → RunType is DecompositionAnalysis or EpicReview &amp;&amp; FinalStep == Completed
///      (once Phase-2 ran, the representative is a Decomposition run, automatically excluded). A completed
///      EpicReview counts whatever its result.
/// </summary>
public static class AttentionAggregator
{
    // Intentionally does NOT equal any PipelineRunType.ToString() value
    // ("Decomposition" or "DecompositionAnalysis"), so there is no key collision.
    private const string DecompBucket = "decomp";

    /// <summary>
    /// Drops the runs whose issue is closed, or queued or running again, from Needs refinement, Failed runs and
    /// Plans to approve: neither shows in the run history, so it alone keeps listing them. Degrades to
    /// <paramref name="result"/> unchanged when the check fails.
    /// </summary>
    public static async Task<AttentionResult> DropClosedIssuesAsync(
        AttentionResult result, IUiRunClient client, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(logger);

        var runIds = result.NeedsRefinement
            .Concat(result.FailedRuns)
            .Concat(result.PlansToApprove)
            .Select(r => r.RunId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (runIds.Count == 0)
            return result;

        IReadOnlyList<string>? closedIds;
        try
        {
            closedIds = await client.GetRunsWithClosedIssuesAsync(runIds, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Attention: failed to check closed issues");
            return result;
        }

        if (closedIds is null || closedIds.Count == 0)
            return result;

        var closed = closedIds
            .Where(id => id is not null)
            .ToHashSet(StringComparer.Ordinal);

        var needsRefinement = result.NeedsRefinement
            .Where(r => !closed.Contains(r.RunId))
            .ToList();
        var failedRuns = result.FailedRuns
            .Where(r => !closed.Contains(r.RunId))
            .ToList();
        var plansToApprove = result.PlansToApprove
            .Where(r => !closed.Contains(r.RunId))
            .ToList();

        return new AttentionResult(needsRefinement, failedRuns, plansToApprove, result.TriagesNeedingYou, result.McpServerProblems);
    }

    /// <summary>
    /// Aggregates <paramref name="items"/> into de-duplicated attention sections.
    /// The caller is responsible for pre-filtering by project and for passing only
    /// non-active runs when that is the desired scope.
    /// </summary>
    /// <remarks>
    /// <paramref name="triages"/> (both flows) are kept when they wait for a person; they come from the triage
    /// list, not from run history, because a triage's state is set by people as well as runs.
    /// </remarks>
    public static AttentionResult Aggregate(IReadOnlyList<PipelineRunSummary> items, IReadOnlyList<TriageListItem>? triages = null)
    {
        ArgumentNullException.ThrowIfNull(items);

        // Step 1: exclude Consolidation runs.
        var eligible = items.Where(r => r.RunType != PipelineRunType.Consolidation);

        // Step 2 & 3: group and pick the latest representative per group.
        // NOTE: [WARNING] If a PipelineRunSummary has a null IssueIdentifier.Value (e.g. from a
        // deserialization edge-case where the JSON field is absent), all such rows will bucket under
        // the same (null, runType) key and only one representative will survive, silently discarding
        // others. Guard against this with a null-coalesce (r.IssueIdentifier.Value ?? "") or by
        // skipping rows with null identifiers explicitly.
        var representatives = eligible
            .GroupBy(r => (r.IssueIdentifier.Value, NormaliseRunType(r.RunType)))
            .Select(g => g.OrderByDescending(r => r.StartedAtOffset).First())
            .ToList();

        // Step 4: classify.
        var needsRefinement = representatives
            .Where(r => r.AnalysisRecommendation == AnalysisGateResult.NotReady)
            .ToList();

        // Classified by the stored outcome, like Runs, Insights and About: a requeued run is carried on
        // by the system, while a draft-PR, timeout or failed outcome still needs a person. Runs without
        // a stored outcome fall back to their final step inside RunOutcomeDisplay.Classify.
        var failedRuns = representatives
            .Where(r => RunOutcomeDisplay.Classify(r) == RunOutcomeGroup.Failed && r.AnalysisRecommendation != AnalysisGateResult.NotReady)
            .ToList();

        var plansToApprove = representatives
            .Where(r => r.RunType is PipelineRunType.DecompositionAnalysis or PipelineRunType.EpicReview
                     && r.FinalStep == PipelineStep.Completed)
            .ToList();

        var triagesNeedingYou = (triages ?? [])
            .Where(t => TriageStatusResolver.IsInTab(t.Status, TriageListTab.NeedYou))
            .ToList();

        // MCP server problems use ALL items (including consolidation runs, which carry no tool data
        // and are therefore neutral for every server).
        var mcpProblems = FindMcpServerProblems(items);

        return new AttentionResult(needsRefinement, failedRuns, plansToApprove, triagesNeedingYou, mcpProblems);
    }

    /// <summary>
    /// Finds MCP servers whose most recent non-neutral run had a problem.
    /// </summary>
    /// <remarks>
    /// For each server across all runs, the outcome is:
    /// <list type="bullet">
    ///   <item>Problem (unavailable) — server appears in UnavailableMcpServers in any phase.</item>
    ///   <item>Problem (calls failed) — server has calls, every call failed, and none with cause "other".</item>
    ///   <item>OK — server was called but did not fail (entirely).</item>
    ///   <item>Neutral — server is configured but not called and not unavailable.</item>
    /// </list>
    /// A server is listed when its first non-neutral run (newest first) is a problem.
    /// </remarks>
    public static IReadOnlyList<McpServerProblem> FindMcpServerProblems(IReadOnlyList<PipelineRunSummary> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        // Sort runs newest first; runs without StartedAtOffset (default = DateTimeOffset.MinValue) sort last.
        var sortedRuns = items
            .OrderByDescending(r => r.StartedAtOffset)
            .ToList();

        // Collect all unique server names across all runs (case-insensitive), skipping "web".
        var allServers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var run in sortedRuns)
            CollectServerNames(run, allServers);
        allServers.Remove(McpToolKeys.WebServer);

        var result = new List<McpServerProblem>();

        foreach (var server in allServers)
        {
            var problem = FindProblemForServer(sortedRuns, server);
            if (problem is not null)
                result.Add(problem);
        }

        // Sort by LastProblemRun.StartedAtOffset, newest first.
        return result
            .OrderByDescending(p => p.LastProblemRun.StartedAtOffset)
            .ToList();
    }

    /// <summary>
    /// Finds one server's problem when its newest non-neutral run is a problem:
    /// the last problem run and the number of problem runs in a row ending there.
    /// </summary>
    private static McpServerProblem? FindProblemForServer(IReadOnlyList<PipelineRunSummary> sortedRuns, string server)
    {
        PipelineRunSummary? lastProblemRun = null;
        int problemRunsInARow = 0;
        bool foundFirstNonNeutral = false;

        foreach (var run in sortedRuns)
        {
            var outcome = ClassifyServer(run, server);

            if (outcome == ServerOutcome.Neutral) continue;

            if (!foundFirstNonNeutral)
            {
                foundFirstNonNeutral = true;
                if (outcome == ServerOutcome.Ok)
                {
                    // Most recent non-neutral run is OK → not listed.
                    break;
                }

                // Most recent non-neutral run is a problem → start counting.
                lastProblemRun = run;
                problemRunsInARow = 1;
            }
            else
            {
                if (outcome == ServerOutcome.Ok)
                {
                    // Hit an OK run → stop counting consecutive problems.
                    break;
                }

                problemRunsInARow++;
            }
        }

        if (lastProblemRun is null)
            return null;

        return new McpServerProblem(server, BuildReason(lastProblemRun, server), problemRunsInARow, lastProblemRun);
    }

    /// <summary>Most triages Attention lists; the Triage page shows the rest.</summary>
    public const int MaxTriages = 50;

    /// <summary>
    /// The triages of the project scope (<c>""</c> = all) that wait for a person, newest first. Attention
    /// degrades to no triage group when the triage API is unavailable.
    /// </summary>
    public static async Task<IReadOnlyList<TriageListItem>> LoadTriagesNeedingYouAsync(
        IUiTriageClient client, string? projectId, ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(client);
        try
        {
            var page = await client.ListAsync(new TriageListQuery
            {
                ProjectId = string.IsNullOrEmpty(projectId) ? null : projectId,
                Tab = TriageListTab.NeedYou,
                PageSize = MaxTriages,
            }, ct);
            return page.Items;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Attention: failed to load triages");
            return [];
        }
    }

    private static string NormaliseRunType(PipelineRunType runType) =>
        runType.IsEpicRun()
            ? DecompBucket
            : runType.ToString();

    // ── MCP helpers ──────────────────────────────────────────────────────────

    private enum ServerOutcome { Neutral, Problem, Ok }

    /// <summary>
    /// Single-pass summary of one run's data for a specific server.
    /// Produced by <see cref="SummarizeForServer"/> so that <see cref="ClassifyServer"/>
    /// and <see cref="BuildReason"/> never iterate <see cref="PipelineRunSummary.PhaseBreakdown"/> directly.
    /// </summary>
    private sealed record ServerRunSummary(
        bool AppearsInRun,
        bool IsUnavailable,
        /// <summary>
        /// Status value (<see cref="McpServerStatuses"/>) from the first phase where the server
        /// is unavailable. Null when <see cref="IsUnavailable"/> is false.
        /// First-found is used to match the short-circuit semantics of the original BuildReason.
        /// </summary>
        string? UnavailabilityStatus,
        bool HasCalls,
        McpCallCounts TotalCalls);

    /// <summary>
    /// Produces a <see cref="ServerRunSummary"/> for <paramref name="server"/> by combining the
    /// focused helpers over <see cref="PipelineRunSummary.PhaseBreakdown"/>. Iteration order of the
    /// dictionary is preserved (insertion order for <see cref="Dictionary{TKey,TValue}"/>), which is
    /// relevant for <see cref="UnavailabilityStatus"/>: the status from the first-iterated phase wins.
    /// </summary>
    private static ServerRunSummary SummarizeForServer(PipelineRunSummary run, string server)
    {
        var unavailable = FindUnavailability(run, server);
        var calls = SumToolCalls(run, server);

        bool appearsInRun = AppearsInConfiguredServers(run, server)
            || unavailable.Appears
            || calls.Appears;

        return new ServerRunSummary(appearsInRun, unavailable.IsUnavailable, unavailable.Status, calls.HasCalls, calls.Total);
    }

    /// <summary>True when the server is configured on the run.</summary>
    private static bool AppearsInConfiguredServers(PipelineRunSummary run, string server) =>
        run.McpServers?.Any(s => string.Equals(s, server, StringComparison.OrdinalIgnoreCase)) == true;

    /// <summary>
    /// Whether the server appears in any phase's unavailable map, with the status from the
    /// first phase where it does (insertion order of <see cref="PipelineRunSummary.PhaseBreakdown"/>).
    /// </summary>
    private static (bool Appears, bool IsUnavailable, string? Status) FindUnavailability(
        PipelineRunSummary run, string server)
    {
        if (run.PhaseBreakdown is null)
            return (false, false, null);

        bool appears = false;
        bool isUnavailable = false;
        string? status = null;

        foreach (var unavailable in run.PhaseBreakdown.Values.Select(phase => phase.UnavailableMcpServers))
        {
            if (unavailable is null) continue;

            foreach (var (name, phaseStatus) in unavailable)
            {
                if (!string.Equals(name, server, StringComparison.OrdinalIgnoreCase)) continue;

                appears = true;
                if (isUnavailable) continue;          // capture first-found status only

                isUnavailable = true;
                status = phaseStatus;
            }
        }

        return (appears, isUnavailable, status);
    }

    /// <summary>Whether the server was called in any phase, and its calls summed over phases.</summary>
    private static (bool Appears, bool HasCalls, McpCallCounts Total) SumToolCalls(
        PipelineRunSummary run, string server)
    {
        if (run.PhaseBreakdown is null)
            return (false, false, new McpCallCounts());

        bool appears = false;
        bool hasCalls = false;
        var total = new McpCallCounts();

        foreach (var calls in run.PhaseBreakdown.Values.Select(phase => phase.ToolCalls))
        {
            if (calls is null) continue;

            foreach (var (key, counts) in calls)
            {
                if (!string.Equals(McpToolKeys.ServerOf(key), server, StringComparison.OrdinalIgnoreCase)) continue;

                hasCalls = true;
                appears = true;
                total = total.Add(counts);
            }
        }

        return (appears, hasCalls, total);
    }

    /// <summary>Adds all server names mentioned by <paramref name="run"/> to <paramref name="servers"/>.</summary>
    private static void CollectServerNames(PipelineRunSummary run, HashSet<string> servers)
    {
        if (run.McpServers is not null)
            foreach (var s in run.McpServers)
                servers.Add(s);

        if (run.PhaseBreakdown is null) return;

        foreach (var phase in run.PhaseBreakdown.Values)
        {
            if (phase.ToolCalls is not null)
                foreach (var key in phase.ToolCalls.Keys)
                    servers.Add(McpToolKeys.ServerOf(key));

            if (phase.UnavailableMcpServers is not null)
                foreach (var name in phase.UnavailableMcpServers.Keys)
                    servers.Add(name);
        }
    }

    /// <summary>Determines this run's outcome for <paramref name="server"/>.</summary>
    private static ServerOutcome ClassifyServer(PipelineRunSummary run, string server)
    {
        var s = SummarizeForServer(run, server);

        if (!s.AppearsInRun) return ServerOutcome.Neutral;

        // Problem: unavailable in any phase.
        if (s.IsUnavailable) return ServerOutcome.Problem;

        // Problem: every call failed, none with cause "other".
        if (s.HasCalls && s.TotalCalls.Calls > 0 && s.TotalCalls.Failed == s.TotalCalls.Calls && s.TotalCalls.FailedOther == 0)
            return ServerOutcome.Problem;

        // OK: had calls (but not all failed, or some failed with "other").
        if (s.HasCalls) return ServerOutcome.Ok;

        // Neutral: configured but not unavailable and not called.
        return ServerOutcome.Neutral;
    }

    /// <summary>Builds the human-readable reason string for the first problem run of <paramref name="server"/>.</summary>
    private static string BuildReason(PipelineRunSummary run, string server)
    {
        var s = SummarizeForServer(run, server);

        if (s.IsUnavailable)
            return s.UnavailabilityStatus == McpServerStatuses.NeedsAuth
                ? "unavailable (needs-auth)"
                : "unavailable (failed)";

        // Calls failed.
        var total = s.TotalCalls;
        var causes = new List<string>();
        if (total.FailedConnection > 0) causes.Add($"connection {total.FailedConnection}");
        if (total.FailedAuth > 0) causes.Add($"auth {total.FailedAuth}");
        if (total.FailedUnknown > 0) causes.Add($"unknown {total.FailedUnknown}");

        return $"all {total.Calls} calls failed ({string.Join(", ", causes)})";
    }
}
