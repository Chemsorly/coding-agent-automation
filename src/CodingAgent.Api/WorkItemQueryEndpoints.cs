using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Serilog;
using StackExchange.Redis;

namespace CodingAgent.Api;

/// <summary>
/// Minimal API endpoints for read-only Work Item query and metrics routes:
/// pending, active, staleness, counts-by-status, and status.
/// </summary>
public static class WorkItemQueryEndpoints
{
    /// <summary>
    /// Maps read-only work item query endpoints onto the application endpoint route builder.
    /// </summary>
    public static void MapWorkItemQueryEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/work-items")
            .RequireAuthorization(ApiAuthPolicies.Agent);

        group.MapGet("/pending", GetPendingWorkItems).RequireAuthorization(ApiAuthPolicies.Operator);
        group.MapGet("/active", GetActiveWorkItems).RequireAuthorization(ApiAuthPolicies.Operator);
        group.MapGet("/staleness", GetStaleness).RequireAuthorization(ApiAuthPolicies.Operator);

        // ── Metrics feed for the Scheduler's WorkItemCountsService ─────────────
        group.MapGet("/counts-by-status", GetCountsByStatus).RequireAuthorization(ApiAuthPolicies.Operator);
        group.MapGet("/{id:guid}/status", GetWorkItemStatus).RequireAuthorization(ApiAuthPolicies.Operator);

        // ── Decomposition concurrency enforcement (cross-cycle) ─────────────
        // NOTE [WARNING]: This endpoint is protected by ApiAuthPolicies.Operator, consistent with all
        // other endpoints in this group. If a misconfiguration causes authorization middleware to be
        // skipped (e.g. accidental re-registration without .RequireAuthorization, or an integration-test
        // host that disables auth globally), the active decomposition count would be readable by
        // unauthenticated callers. The count itself carries no secret data (low-severity information
        // disclosure), but ensure the existing authorization policy tests cover this new route.
        group.MapGet("/active-decomposition-count", GetActiveDecompositionCount).RequireAuthorization(ApiAuthPolicies.Operator);
    }

    // ── GET /pending ──────────────────────────────────────────────────────

    /// <summary>
    /// GET /api/work-items/pending
    /// Returns Pending work items for all task types (including Consolidation), ordered by
    /// PriorityWeight DESC, CreatedAt ASC.
    /// Query param: maxResults (default 50).
    /// Includes display fields (IssueTitle, InitiatedBy, ProjectName, ProjectId) extracted from
    /// the Payload JSONB column for the Agent Monitoring Job Queue UI.
    /// </summary>
    // NOTE: [WARNING] IConfiguration was removed from this method's parameter list as part of #2566
    // (the flag read was deleted). The MapGet registration uses a method group reference
    // (GetPendingWorkItems), so ASP.NET Core's minimal API binder resolves parameters by type from
    // DI/route/query — no IConfiguration argument is passed explicitly and none will leak. Confirmed
    // correct: the registration site does not pass IConfiguration positionally. If IConfiguration
    // is ever re-added here, verify the registration site matches.
    internal static Task<IResult> GetPendingWorkItems(
        IDbContextFactory<PipelineDbContext> dbFactory,
        IPipelineConfigStore configStore,
        int maxResults = 50,
        string? projectId = null,
        QueueLabelGuard? queueLabels = null,
        CancellationToken ct = default) =>
        QueryPendingWorkItemsAsync(dbFactory, configStore, new PendingQuery(maxResults, projectId), queueLabels, derive: null, ct);

    /// <summary>Which Pending items to return: at most <paramref name="MaxResults"/>, of one project or task type if given.</summary>
    internal sealed record PendingQuery(int MaxResults, string? ProjectId = null, WorkItemTaskType? TaskType = null);

    /// <summary>
    /// The pending query of <see cref="GetPendingWorkItems"/>. With <paramref name="derive"/> (the Work page), an item
    /// without a stored hold gets a derived hold text (spec 056 DD7): its credential is paused, the limit for all agents
    /// is reached, or its job template is at its limit. A stored hold wins. <paramref name="queueLabels"/> knows the
    /// trackers that cannot be read right now, whose held items come after the others.
    /// </summary>
    internal static async Task<IResult> QueryPendingWorkItemsAsync(
        IDbContextFactory<PipelineDbContext> dbFactory,
        IPipelineConfigStore configStore,
        PendingQuery query,
        QueueLabelGuard? queueLabels,
        PendingHoldSources? derive,
        CancellationToken ct)
    {
        var (maxResults, projectId, taskType) = query;
        // PostgreSQL refuses a negative LIMIT (500); EF InMemory hides it, so T9 cannot see it.
        if (maxResults < 1)
            return TypedResults.BadRequest($"maxResults must be 1 or more, not {maxResults}.");
        var dispatchOrder = (await configStore.LoadPipelineConfigAsync(ct)).DispatchOrder;
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Phase 1: SQL projection — include Payload and ProjectId alongside the 7 scalar fields.
        // Payload is fetched here so we can extract display fields in-memory (Phase 2).
        var pending = db.WorkItems
            .AsNoTracking()
            .Where(w => w.Status == WorkItemStatus.Pending);

        // Optional project scope. WorkItem.ProjectId is a uuid column while the switcher passes the
        // project's id as a string (PipelineProject.Id is a Guid-string), so parse before comparing.
        // A scope that is not a GUID matches no work item; it must not widen the list to every project.
        if (!string.IsNullOrEmpty(projectId))
        {
            if (!Guid.TryParse(projectId, out var scopeProjectId))
                return TypedResults.Ok(Array.Empty<PendingWorkItemDto>());
            pending = pending.Where(w => w.ProjectId == scopeProjectId);
        }

        // Optional task-type scope. Applied before the take so a task type that sorts last in the
        // dispatch order still fills the page (issue #4435).
        if (taskType is not null)
            pending = pending.Where(w => w.TaskType == taskType.Value);

        var raw = await pending
            .ApplyDispatchOrder(dispatchOrder, queueLabels?.Paused())
            .Take(maxResults)
            .Select(w => new
            {
                w.Id,
                w.IssueIdentifier,
                w.IssueProviderConfigId,
                w.TaskType,
                w.CreatedAt,
                w.AgentSelector,
                w.RetryCount,
                w.Payload,
                w.ProjectId,
                w.TimeoutSeconds,
                w.PriorityWeight,
                w.TraceParent,
                w.HoldReason,
                w.HoldText,
                w.HeldAt,
                w.Credential,
                w.FallbackCredential
            })
            .ToListAsync(ct);

        // Phase 2: in-memory deserialization to extract display fields from Payload.
        // Uses PipelineJsonOptions.Lenient (PropertyNameCaseInsensitive=true) for robustness against
        // payloads written by older serializer configs or with PascalCase keys.
        // A malformed payload produces null display fields rather than a 500.
        var items = raw.Select(w =>
        {
            WorkItemPayload.TryDeserialize(w.Payload, out var req);
            return new PendingWorkItemDto
            {
                Id = w.Id,
                IssueIdentifier = w.IssueIdentifier,
                IssueProviderConfigId = w.IssueProviderConfigId,
                TaskType = w.TaskType,
                CreatedAt = w.CreatedAt,
                AgentSelector = w.AgentSelector,
                RetryCount = w.RetryCount,
                TimeoutSeconds = w.TimeoutSeconds,
                PriorityWeight = w.PriorityWeight,
                IssueTitle = req?.IssueDetail?.Title,
                IssueUrl = req?.IssueDetail?.Url,
                InitiatedBy = req?.InitiatedBy,
                ProjectName = req?.ProjectName,
                ProjectId = w.ProjectId,
                ConsolidationType = req?.ConsolidationRunType,
                ConsolidationTemplateId = req?.ConsolidationTemplateId,
                ConsolidationTemplateName = req?.ConsolidationTemplateName,
                TraceParent = w.TraceParent,
                HoldReason = w.HoldReason,
                HoldText = w.HoldText,
                HeldAt = w.HeldAt,
                Credential = w.Credential,
                FallbackCredential = w.FallbackCredential
            };
        }).ToList();

        if (derive is not null && items.Any(i => i.HoldReason is null))
            items = await PendingHoldTexts.DeriveAsync(items, derive, ct);

        return TypedResults.Ok((IReadOnlyList<PendingWorkItemDto>)items);
    }

    // ── GET /active ───────────────────────────────────────────────────────

    /// <summary>
    /// GET /api/work-items/active?olderThanSeconds=N
    /// Returns WorkItems in Dispatched or Running status with DispatchedAt &lt; now - N seconds.
    /// Used by ReconciliationService for timeout enforcement and short-circuit Dispatched sweep.
    /// </summary>
    internal static async Task<IResult> GetActiveWorkItems(
        int olderThanSeconds,
        IDbContextFactory<PipelineDbContext> dbFactory,
        // TODO: The nullable optional DI service creates a silent-degradation pattern — if
        // IOrchestratorRunService is ever accidentally unregistered, the endpoint silently returns
        // no CurrentStep enrichment instead of failing at startup. Tests call this handler directly
        // with an explicit null argument so they do not rely on DI optional resolution; in
        // production the service is always registered as a singleton. Consider switching to a
        // non-nullable required [FromServices] parameter once the test callability story is clear.
        IOrchestratorRunService? runService = null,
        string? projectId = null,
        CancellationToken ct = default)
    {
        var cutoff = DateTimeOffset.UtcNow.AddSeconds(-olderThanSeconds);

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = FilterActiveOlderThan(db.WorkItems.AsNoTracking(), cutoff);
        // Optional project scope (not passed by reconciliation). ProjectId is a uuid column; parse the
        // switcher's Guid-string id before comparing. A scope that is not a GUID matches nothing.
        if (!string.IsNullOrEmpty(projectId))
        {
            if (!Guid.TryParse(projectId, out var scopeProjectId))
                return TypedResults.Ok(Array.Empty<ActiveWorkItemDto>());
            active = active.Where(w => w.ProjectId == scopeProjectId);
        }

        var items = await active
            .Select(w => new
            {
                w.Id,
                w.Status,
                w.DispatchedAt,
                w.CreatedAt,
                w.AgentSelector,
                w.IssueIdentifier,
                w.K8sJobName,
                w.TimeoutSeconds,
                w.Payload,
                w.ProjectId,
                w.IssueProviderConfigId,
                w.TaskType
            })
            .ToListAsync(ct);

        // Phase 2: in-memory deserialization to extract IssueTitle and InitiatedBy from Payload.
        // Same defensive pattern as GetPendingWorkItems — a malformed or absent payload
        // produces null display fields rather than a 500.
        var dtos = items.Select(w =>
        {
            WorkItemPayload.TryDeserialize(w.Payload, out var req);
            var issueTitle = req?.IssueDetail?.Title;
            var issueUrl = req?.IssueDetail?.Url;
            var initiatedBy = req?.InitiatedBy;
            return new ActiveWorkItemDto
            {
                Id = w.Id,
                Status = w.Status,
                DispatchedAt = w.DispatchedAt,
                CreatedAt = w.CreatedAt,
                AgentSelector = w.AgentSelector,
                IssueIdentifier = w.IssueIdentifier,
                K8sJobName = w.K8sJobName,
                TimeoutSeconds = w.TimeoutSeconds,
                IssueTitle = issueTitle,
                IssueUrl = issueUrl,
                InitiatedBy = initiatedBy,
                ProjectId = w.ProjectId,
                IssueProviderConfigId = w.IssueProviderConfigId,
                TaskType = w.TaskType,
                ConsolidationType = req?.ConsolidationRunType,
                ConsolidationTemplateId = req?.ConsolidationTemplateId,
                ConsolidationTemplateName = req?.ConsolidationTemplateName
            };
            // NOTE [WARNING]: ct is available and used in the SQL phase (ToListAsync(ct)) but is not
            // propagated to this in-memory LINQ loop. Under normal payload sizes this is harmless because
            // the deserialization is synchronous and fast. If payload sizes grow significantly, consider
            // adding a cancellation check (ct.ThrowIfCancellationRequested()) inside the loop body.
        }).ToList();

        // Enrich with live pipeline step from the in-memory run service when available.
        // runService may be null in test scenarios that construct the handler directly without DI.
        EnrichWithCurrentStep(dtos, runService);

        return TypedResults.Ok((IReadOnlyList<ActiveWorkItemDto>)dtos);
    }

    /// <summary>
    /// The active WorkItems (Dispatched/Running) whose dispatch is older than <paramref name="cutoff"/>.
    /// Kept as one EF-translatable expression tree; items with a null <c>DispatchedAt</c> fall back to
    /// <c>CreatedAt</c> so they are not permanently invisible to timeout enforcement.
    /// </summary>
    private static IQueryable<WorkItemEntity> FilterActiveOlderThan(IQueryable<WorkItemEntity> query, DateTimeOffset cutoff)
    {
        // Fallback for items where DispatchedAt is null (e.g., claim write failed): use CreatedAt so they
        // are not permanently invisible to timeout enforcement.
        // 1C-001: NULL < cutoff evaluates to NULL (falsy) in SQL, excluding these rows.
        // NOTE [WARNING]: This fallback uses olderThanSeconds (TimeoutCanaryMinAgeSeconds=60s)
        // as the CreatedAt cutoff, but the reconciliation loop's grace window is
        // NullDispatchedAtGraceWindowSeconds (default 3600s). The query therefore
        // over-fetches null-DispatchedAt items (those aged 60s–3600s are returned but
        // immediately skipped by the loop's grace-window check), creating up to 60× more
        // API traffic than necessary. The fallback cutoff should use
        // NullDispatchedAtGraceWindowSeconds rather than olderThanSeconds, or the loop
        // should explicitly document that it expects and discards within-grace items.
        // (Correctness review [WARNING])
        return query.Where(w => (w.Status == WorkItemStatus.Dispatched || w.Status == WorkItemStatus.Running)
                     && (w.DispatchedAt < cutoff
                         || (w.DispatchedAt == null && w.CreatedAt < cutoff)));
    }

    /// <summary>
    /// Replaces each row with its live pipeline step when the in-memory run service is available.
    /// Redis being unavailable must not fail this read: the rows come from Postgres and the step is
    /// optional, so a Redis failure stops enrichment and returns the rows without the live step.
    /// </summary>
    private static void EnrichWithCurrentStep(List<ActiveWorkItemDto> dtos, IOrchestratorRunService? runService)
    {
        if (runService is null) return;

        try
        {
            for (var i = 0; i < dtos.Count; i++)
            {
                // TODO: The explicit cast (RunId) calls ArgumentException.ThrowIfNullOrEmpty internally.
                // Guid.ToString() is always non-null/non-empty, so this is safe in practice, but if
                // ActiveWorkItemDto.Id ever becomes nullable (Guid?) the cast would throw instead of
                // skipping enrichment. Consider using new RunId(dtos[i].Id.ToString()) for clarity.
                var liveRun = runService.GetRun((RunId)dtos[i].Id.ToString());
                if (liveRun is not null)
                    dtos[i] = dtos[i] with { CurrentStep = liveRun.CurrentStep };
            }
        }
        catch (RedisException ex)
        {
            // The rows come from Postgres; the live step is optional, so Redis being down must not fail this read.
            Log.Warning(ex, "GetActiveWorkItems: Redis unavailable, returning {Count} work items without the live step", dtos.Count);
        }
        catch (RedisTimeoutException ex)
        {
            // RedisTimeoutException derives from TimeoutException, not RedisException: a stalled Redis needs its own catch.
            Log.Warning(ex, "GetActiveWorkItems: Redis timed out, returning {Count} work items without the live step", dtos.Count);
        }
    }

    // ── GET /staleness ─────────────────────────────────────────────────────

    /// <summary>
    /// GET /api/work-items/staleness?issueIdentifier=...&amp;issueProviderConfigId=...&amp;since=...
    /// Returns WorkItemStalenessResult.
    /// </summary>
    internal static async Task<IResult> GetStaleness(
        string issueIdentifier,
        string issueProviderConfigId,
        DateTimeOffset since,
        WorkItemTransitionService transitionService,
        CancellationToken ct)
    {
        var issueId = new IssueIdentifier(issueIdentifier);
        var providerConfigId = new ProviderConfigId(issueProviderConfigId);

        var hasAgentError = await transitionService.HasAgentErrorSinceAsync(issueId, providerConfigId, since, ct);
        var lastSuccess = await transitionService.GetLastSuccessfulCompletionAsync(issueId, providerConfigId, ct);

        return TypedResults.Ok(new WorkItemStalenessResult
        {
            HasAgentErrorSince = hasAgentError,
            LastSuccessfulCompletion = lastSuccess
        });
    }

    // ── GET /api/work-items/counts-by-status ─────────────────────────────────

    /// <summary>
    /// Returns work item counts grouped by (Status, AgentSelector) plus the oldest Pending item's
    /// creation timestamp.
    /// Called by the Scheduler's WorkItemCountsService to feed Prometheus gauges.
    /// </summary>
    internal static async Task<IResult> GetCountsByStatus(
        IDbContextFactory<PipelineDbContext> dbFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var counts = await db.WorkItems
            .GroupBy(w => new { w.Status, w.AgentSelector })
            .Select(g => new
            {
                Status = g.Key.Status.ToString(),
                AgentSelector = g.Key.AgentSelector,
                Count = (long)g.Count()
            })
            .ToListAsync(ct);

        // Additional query for the oldest-pending-age gauge.
        // Returns null when there are no Pending items — the gauge emits nothing in that case.
        var oldestPendingCreatedAt = await db.WorkItems
            .AsNoTracking()
            .Where(w => w.Status == WorkItemStatus.Pending)
            .OrderBy(w => w.CreatedAt)
            .Select(w => (DateTimeOffset?)w.CreatedAt)
            .FirstOrDefaultAsync(ct);

        var countsArray = counts
            .Select(c => new CodingAgent.Api.Client.WorkItemCountDto(c.Status, c.AgentSelector, c.Count))
            .ToArray();

        return Results.Ok(new CodingAgent.Api.Client.WorkItemCountsResponseDto(countsArray, oldestPendingCreatedAt));
    }

    // ── GET /{id}/status ──────────────────────────────────────────────────

    /// <summary>
    /// GET /api/work-items/{id}/status
    /// Returns the current <see cref="WorkItemStatus"/> of a WorkItem.
    /// Used by KubernetesWorkDistributor.GetJobStatusAsync to check run status.
    /// 200 with { status: string }, 404 if not found.
    /// </summary>
    internal static async Task<IResult> GetWorkItemStatus(
        Guid id,
        WorkItemStore store,
        CancellationToken ct) =>
        await store.GetStatusAsync(id, ct) is { } status
            ? TypedResults.Ok(new { status })
            : TypedResults.NotFound();

    // ── GET /active-decomposition-count ──────────────────────────────────

    /// <summary>
    /// GET /api/work-items/active-decomposition-count
    /// Returns the count of Decomposition and DecompositionAnalysis WorkItems that are currently
    /// active (Pending, Dispatched, or Running). Used by the Scheduler to enforce
    /// <c>MaxConcurrentDecompositions</c> across poll cycles.
    /// 200 with { count: int }.
    /// </summary>
    internal static async Task<IResult> GetActiveDecompositionCount(
        WorkItemStore store,
        CancellationToken ct) =>
        TypedResults.Ok(new { count = await store.GetActiveDecompositionCountAsync(ct) });
}
