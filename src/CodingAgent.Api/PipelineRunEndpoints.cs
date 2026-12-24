using System.Runtime.CompilerServices;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api;

/// <summary>
/// Minimal API endpoints for pipeline run history.
/// Every endpoint here requires authentication: /api/pipeline-runs and the /api/export/runs.json
/// download both carry issue identifiers and project names, so the export is operator-gated too.
/// </summary>
public static class PipelineRunEndpoints
{
    /// <summary>
    /// Maps pipeline run endpoints onto the application endpoint route builder.
    /// </summary>
    public static void MapPipelineRunEndpoints(this IEndpointRouteBuilder app)
    {
        // All /api/pipeline-runs routes are operator-gated.
        // GET routes carry issue identifiers and project names — must not be exposed to agent-tier keys.
        // POST (CreateRunSummary) is called by the orchestrator (ApiBackedPipelineRunHistoryService),
        // which authenticates with the operator key. See W0-04 remediation.
        var group = app.MapGroup("/api/pipeline-runs")
            .RequireAuthorization(ApiAuthPolicies.Operator);

        // Paginated history with optional feedbackOnly filter (DB-side filter)
        group.MapGet("/", GetRunHistory);

        // Create: persists a completed run summary. Called by the orchestrator.
        group.MapPost("/", CreateRunSummary);

        // Active branch names — used by SchedulerRunQueryService for the housekeeping guard.
        // NOTE: This endpoint inherits RequireAuthorization(ApiAuthPolicies.Operator) from the group.
        //   The Scheduler's HttpClient (via PipelineApiRunHistoryClient) must authenticate with an operator-tier
        //   key, not an agent-tier key. If misconfigured with an agent key, the request receives 403 and
        //   GetFromJsonAsync silently returns null → [], which is indistinguishable from "no active runs" and
        //   defeats the conservative fallback. Document this requirement in the Scheduler configuration guide
        //   and consider adding a startup check that the Scheduler can reach this endpoint.
        group.MapGet("/active-branches", GetActiveBranches);

        // Run history export — operator-authenticated file download.
        // Returns pipeline run summaries including issue identifiers and project names;
        // these must not be exposed to unauthenticated callers.
        app.MapGet("/api/export/runs.json", ExportRunsJson)
            .RequireAuthorization(ApiAuthPolicies.Operator);
    }

    // ── GET /api/pipeline-runs ─────────────────────────────────────────────

    /// <summary>
    /// GET /api/pipeline-runs?page=1&amp;pageSize=50&amp;feedbackOnly=false&amp;includeActive=false
    /// Returns paginated run history, optionally merged with in-flight active runs from
    /// IOrchestratorRunService. includeActive=true is used by the monitoring page so it can
    /// show dispatched/running jobs that haven't reached a terminal state yet.
    /// The query-string keys (page, pageSize, feedbackOnly, includeActive, finalStep, projectId, since,
    /// runType) bind to the <see cref="RunHistoryQuery"/> properties via <c>[AsParameters]</c>.
    /// </summary>
    internal static async Task<IResult> GetRunHistory(
        IPipelineRunHistoryService history,
        IOrchestratorRunService runService,
        IDbContextFactory<PipelineDbContext> dbFactory,
        [AsParameters] RunHistoryQuery query,
        CancellationToken ct = default)
    {
        if (PagingLimits.Validate(query.Page, query.PageSize, RunHistoryQuery.MaxPageSize) is { } invalid)
            return invalid;
        var result = await history.GetRunHistoryAsync(query, ct);

        // Skip the in-flight merge when an outcome filter (FinalStep or Outcomes) is set: active runs are
        // non-terminal, so they never match a Completed/Failed/Cancelled tab and merging them in would violate the filter.
        if (!query.IncludeActive || query.FeedbackOnly || query.FinalStep is not null || query.Outcomes is { Length: > 0 })
            return TypedResults.Ok(result);

        // Merge in-flight runs from IOrchestratorRunService that are not yet in history.
        // These are runs that CreateWorkItem materialised in memory but have not yet reached
        // a terminal step (Completed/Failed/Cancelled) — so they are absent from history.
        var activeRunIds = result.Items
            .Where(r => !s_terminalSteps.Contains(r.FinalStep))
            .Select(r => r.RunId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        // Capture the active-run snapshot once — DistributedRunService.GetActiveRuns() blocks
        // on Redis internally, so calling it once avoids a second blocking round-trip.
        var activeRuns = runService.GetActiveRuns();

        // Resolve WorkItem status for active runs to exclude Pending (queued) items from the
        // merge. RunId == WorkItem.Id.ToString() by contract (enforced in CreateWorkItem).
        // Runs with no matching WorkItem row (rehydrated/orphaned) are
        // treated conservatively as non-Pending and included. See issue #2528.
        // NOTE [WARNING]: The LINQ chain below parses each GUID string twice — once in the
        // Where predicate (result discarded) and once in the Select projection. Consider
        // collapsing to a single Select: .Select(id => Guid.TryParse(id, out var g) ? (Guid?)g : null)
        // .Where(g => g.HasValue).Select(g => g!.Value) to avoid the redundant parse.
        var runIdGuids = activeRuns
            .Select(r => r.RunId)
            .Where(id => Guid.TryParse(id, out _))
            .Select(Guid.Parse)
            .ToList();

        HashSet<string> pendingIds;
        if (runIdGuids.Count > 0)
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            pendingIds = (await db.WorkItems
                .AsNoTracking()
                .Where(w => runIdGuids.Contains(w.Id) && w.Status == WorkItemStatus.Pending)
                .Select(w => w.Id.ToString())
                .ToListAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        else
        {
            pendingIds = [];
        }

        var inFlightSummaries = activeRuns
            // Exclude Pending (queued) runs: the queue lists them, the run list starts at dispatch (#2528).
            .Where(r => !pendingIds.Contains(r.RunId))
            .Where(r => !activeRunIds.Contains(r.RunId))        // not already in history page
            .Select(r => r.ToSummary())
            .Where(s => string.IsNullOrEmpty(query.ProjectId) || s.ProjectId == query.ProjectId)  // honor the project scope
            .Where(s => query.RunType == null || s.RunType == query.RunType)                 // honor the runType scope
            .Where(s => query.RunTypes is not { Length: > 0 } types || types.Contains(s.RunType))
            .Where(s => query.MatchesNumber(s.IssueIdentifier, s.PullRequestUrl))
            .ToList();

        if (inFlightSummaries.Count == 0)
            return TypedResults.Ok(result);

        // Prepend in-flight runs (newest activity first) to the paged history result.
        var mergedItems = inFlightSummaries
            .Concat(result.Items)
            .ToList()
            .AsReadOnly();

        return TypedResults.Ok(new PagedResult<PipelineRunSummary>
        {
            Items = mergedItems,
            Page = result.Page,
            PageSize = result.PageSize,
            HasMore = result.HasMore
        });
    }

    // ── POST /api/pipeline-runs/ ────────────────────────────────────────────

    /// <summary>
    /// POST /api/pipeline-runs/
    /// Persists a completed run summary sent by the orchestrator process.
    /// The orchestrator (CodingAgent.Web) calls this instead of writing directly to Postgres.
    /// Idempotent: an existing run with the same RunId is updated, not duplicated.
    /// 201 Created on success.
    /// </summary>
    internal static async Task<IResult> CreateRunSummary(
        PipelineRunSummary summary,
        IPipelineRunHistoryService history,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(summary);
        await history.AddRunSummaryAsync(summary, ct);
        return Results.StatusCode(201);
    }

    // ── GET /api/pipeline-runs/active-branches ─────────────────────────────

    /// <summary>
    /// GET /api/pipeline-runs/active-branches
    /// Returns the branch names of all currently active (non-terminal) pipeline runs by
    /// querying the WorkItems table directly. Only WorkItems whose Status is Dispatched or
    /// Running and whose BranchName column is non-null are returned.
    ///
    /// This is structurally immune to ghost runs: WorkItems.Status transitions atomically in
    /// Postgres, so a completed run is always in a terminal state (Succeeded/Failed/Cancelled)
    /// regardless of whether RemoveRun was ever called on the in-memory _activeRuns collection.
    ///
    /// Used by <c>SchedulerRunQueryService</c> to populate <c>GetActiveRunBranchesAsync()</c>
    /// so the housekeeping branch-update guard works correctly in the Scheduler deployment.
    /// Returns an empty array when no runs are active or no branches have been registered.
    /// </summary>
    internal static async Task<IResult> GetActiveBranches(
        IDbContextFactory<PipelineDbContext> dbFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var branches = await db.WorkItems
            .AsNoTracking()
            .WhereActive()                              // Status IN (Dispatched, Running)
            .Where(w => w.BranchName != null)
            .Select(w => w.BranchName!)
            .Distinct()
            .ToListAsync(ct);

        return TypedResults.Ok((IReadOnlyList<string>)branches);
    }

    private static readonly HashSet<PipelineStep> s_terminalSteps =
    [
        PipelineStep.Completed,
        PipelineStep.Failed,
        PipelineStep.Cancelled
    ];

    // ── One run (the UI's run page, UiRunEndpoints) ───────────────────────

    /// <summary>
    /// The run from history, or else the in-flight run with that ID; null when neither exists. The
    /// fallback mirrors the <c>includeActive</c> path on the list endpoint above: a page that lists a
    /// running job must also be able to open it.
    /// </summary>
    internal static async Task<PipelineRunSummary?> FindRunAsync(
        Guid runId, IPipelineRunHistoryService history, IOrchestratorRunService runService, CancellationToken ct) =>
        await history.GetRunAsync(runId, ct)
        ?? runService.GetActiveRuns()
            .FirstOrDefault(r => string.Equals(r.RunId, runId.ToString(), StringComparison.OrdinalIgnoreCase))
            ?.ToSummary();

    // ── GET /api/export/runs.json — operator-authenticated download ───

    /// <summary>Runs that the export without paging reads, and so holds in memory, at a time.</summary>
    private const int ExportPageSize = 200;

    /// <summary>
    /// GET /api/export/runs.json
    /// Operator-authenticated file download of run history as JSON. The monolith served this
    /// behind its own login wall; the split API is separately reachable, so the export is gated on
    /// <see cref="ApiAuthPolicies.Operator"/> (see the mapping) rather than left anonymous.
    /// Without paging it holds every stored run. feedbackOnly is applied after paging: a page then holds the runs
    /// with feedback among its rows, an export without paging all runs with feedback.
    /// </summary>
    internal static async Task<IResult> ExportRunsJson(
        IPipelineRunHistoryService history,
        bool? feedbackOnly,
        int? page,
        int? pageSize,
        CancellationToken ct = default)
    {
        IAsyncEnumerable<PipelineRunSummary> runs;
        if (page.HasValue || pageSize.HasValue)
        {
            var p = page ?? 1;
            var ps = pageSize ?? 50;
            if (PagingLimits.Validate(p, ps, RunHistoryQuery.MaxPageSize) is { } invalid)
                return invalid;
            var pagedResult = await history.GetRunHistoryAsync(p, ps, ct);
            runs = pagedResult.Items.ToAsyncEnumerable();
        }
        else
        {
            // A run that ends during the download moves older runs to the next page, where they are read again
            runs = AllRunsAsync(history, ct).DistinctBy(r => r.RunId);
        }

        if (feedbackOnly == true)
            runs = runs.Where(r => r.Feedback is not null);

        // Written while it is read: a long history in memory could end the API process
        var fileName = $"pipeline-runs-{DateTime.UtcNow:yyyy-MM-dd}.json";
        return Results.Stream(
            stream => System.Text.Json.JsonSerializer.SerializeAsync(stream, runs, PipelineJsonOptions.Default, ct),
            "application/json", fileName);
    }

    /// <summary>The whole history, newest first, read page by page.</summary>
    private static async IAsyncEnumerable<PipelineRunSummary> AllRunsAsync(
        IPipelineRunHistoryService history, [EnumeratorCancellation] CancellationToken ct)
    {
        var page = 1;
        PagedResult<PipelineRunSummary> result;
        do
        {
            result = await history.GetRunHistoryAsync(page, ExportPageSize, ct);
            foreach (var run in result.Items)
                yield return run;
            page++;
        } while (result.HasMore);
    }
}
