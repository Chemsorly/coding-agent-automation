using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Serilog;

namespace CodingAgent.Api;

/// <summary>
/// Minimal API endpoints for control-plane Work Item dispatch and lifecycle routes:
/// create, dispatch a Pending item, priority, is-distributed, and active-identifiers.
/// </summary>
public static class WorkItemDispatchEndpoints
{
    /// <summary>
    /// Maps control-plane dispatch and lifecycle work item endpoints onto the application endpoint route builder.
    /// </summary>
    public static void MapWorkItemDispatchEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/work-items")
            .RequireAuthorization(ApiAuthPolicies.Agent);

        // ── Control-plane endpoints ────────────────────────────────────────
        // Called by the Job Controller and the monolith, which authenticate with the master
        // key (operator tier). No agent pod calls these, so agent-derived keys are refused
        // outright — otherwise a single compromised pod could create, dispatch or enumerate
        // every work item in the cluster.
        group.MapPost("/", CreateWorkItem).RequireAuthorization(ApiAuthPolicies.Operator);
        group.MapPost("/{id:guid}/dispatch", DispatchPendingWorkItem).RequireAuthorization(ApiAuthPolicies.Operator);
        group.MapPost("/{id:guid}/priority", PostPriorityWeight).RequireAuthorization(ApiAuthPolicies.Operator);

        group.MapGet("/is-distributed", GetIsDistributed).RequireAuthorization(ApiAuthPolicies.Operator);
        group.MapGet("/active-identifiers", GetActiveIdentifiers).RequireAuthorization(ApiAuthPolicies.Operator);
        group.MapGet("/latest-outcome", GetLatestOutcome).RequireAuthorization(ApiAuthPolicies.Operator);
    }

    // ── POST / — create WorkItem ───────────────────────────────────────────

    /// <summary>
    /// POST /api/work-items
    /// Creates a new WorkItem with Status=Pending from a JobDistributionRequest.
    /// The work is done by <see cref="WorkItemStore.CreateAsync"/>, which the in-process
    /// <see cref="ApiWorkDistributor"/> shares.
    /// Also materialises an in-memory <see cref="PipelineRun"/> in <see cref="IOrchestratorRunService"/>
    /// so the UI can show the run immediately (Option A, Req 1a.1).
    /// Returns 201 + new GUID. Maps Postgres 23505 unique violation to 409 Conflict. 503 when a change of connections was
    /// being saved for too long; the caller tries again in its next cycle.
    /// <para>
    /// Spec 056 DD1: creation never routes and never refuses for routing. The caller sends the task type and the
    /// repository; <see cref="DispatchRouter"/> resolves the route when the item is dispatched and holds it, with the
    /// reason, when it cannot start.
    /// </para>
    /// <para>
    /// Only identity fields are serialized to <c>WorkItems.Payload</c> (issue #2171).
    /// Mutable config (ProviderConfigs, QualityGateConfigs, RepoSteeringContent, etc.) is stripped
    /// from the stored payload; <c>GET /api/work-items/{id}/assignment</c> fetches it fresh at
    /// dispatch time via <see cref="AssignmentEnricher"/>.
    /// </para>
    /// </summary>
    internal static async Task<IResult> CreateWorkItem(
        [FromBody] JobDistributionRequest request,
        WorkItemStore store,
        CancellationToken ct = default)
    {
        try
        {
            var (outcome, workItemId) = await store.CreateAsync(request, ct);
            return outcome switch
            {
                WorkItemCreateOutcome.LiveItemExists => DispatchWorkItemService.HandleUniqueViolationFallback(),
                // Not 409, which the Scheduler reads as "already queued".
                WorkItemCreateOutcome.Refused => TypedResults.UnprocessableEntity(JobConnectionCheck.RefusalText),
                _ => TypedResults.Created($"/api/work-items/{workItemId}", workItemId),
            };
        }
        catch (TimeoutException)
        {
            Log.Warning("The work item for issue {IssueIdentifier} was not created: another change of connections took too long", // NOSONAR S6667 — expected lock timeout; the message says so
                request.IssueIdentifier);
            return TypedResults.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    // ── POST /{id}/dispatch — claim-by-CAS dispatch for a single-owner Scheduler ──

    /// <summary>
    /// POST /api/work-items/{id}/dispatch
    /// Claims an existing <c>Pending</c> WorkItem by CAS and creates the K8s Job atomically.
    /// Designed for the leader-elected Scheduler poller (issue #2541) which enqueues items as
    /// <c>Pending</c> via <c>POST /api/work-items</c> and then dispatches them via this endpoint.
    ///
    /// <para>
    /// Spec 056 D14: the route, the job template and the credential are resolved first, outside the lock; a held item
    /// never takes it. Then the count → limit checks → PVC gate → CAS → Job creation run inside the agent start gate
    /// (spec 057): one Postgres advisory lock, <c>dispatch-agents</c>, that every agent start takes, chats included,
    /// so two starts cannot both pass a limit that only one of them may pass.
    /// </para>
    ///
    /// Returns:
    /// <list type="bullet">
    ///   <item>200 <c>{ "dispatched": true, "reason": "none" }</c> — dispatch succeeded (K8s Job running, WorkItem=Dispatched)</item>
    ///   <item>200 <c>{ "dispatched": false, "reason", "holdText", "templateKey", "credential" }</c> — the item is held
    ///     (spec 056) and stays Pending with the hold recorded; the Scheduler stops the template
    ///     (<c>concurrency_limit</c>, <c>pvc_unavailable</c>) or the credential (<c>credential_paused</c>) for the cycle,
    ///     or ends the cycle (<c>global_concurrency_limit</c>); <c>not_pending</c> when the item moved on;
    ///     <c>queue_label_removed</c> when its queue label is gone and the item was cancelled</item>
    ///   <item>404 Not Found — no WorkItem with this ID</item>
    ///   <item>503 Service Unavailable — lock timeout, running agents not countable, or K8s Job creation failed</item>
    /// </list>
    /// </summary>
    internal static async Task<IResult> DispatchPendingWorkItem(
        Guid id,
        IDbContextFactory<PipelineDbContext> dbFactory,
        DispatchLifecycleService lifecycle,
        DispatchWorkItemService dispatchService,
        DispatchRouter router,
        CancellationToken ct = default)
    {
        // Delegate entirely to the service method which owns the full dispatch lifecycle
        // (fast-path check, agent start gate and its limits, PVC gate, K8s Job creation,
        // result interpretation, and telemetry). The static endpoint exists as the ASP.NET
        // Core minimal-API handler that the DI container resolves parameters for.
        return await dispatchService.DispatchPendingWorkItemAsync(id, dbFactory, lifecycle, router, ct);
    }

    // ── GET /is-distributed ───────────────────────────────────────────────

    /// <summary>
    /// GET /api/work-items/is-distributed?issueIdentifier=...&amp;issueProviderConfigId=...
    /// Returns true when a non-terminal WorkItem exists for this issue, OR when a WorkItem
    /// was recently terminated (within <see cref="PipelineConstants.DefaultRestartDedupCooldown"/>).
    /// Used by KubernetesWorkDistributor.IsIssueDistributedAsync for dispatch deduplication.
    /// 200 with { isDistributed: bool }; false for an empty issueProviderConfigId.
    /// </summary>
    internal static async Task<IResult> GetIsDistributed(
        string issueIdentifier,
        string issueProviderConfigId,
        WorkItemStore store,
        CancellationToken ct) =>
        TypedResults.Ok(new
        {
            // ProviderConfigId rejects an empty string, and nothing is distributed under an unnamed provider
            isDistributed = !string.IsNullOrEmpty(issueProviderConfigId)
                && await store.IsDistributedAsync(new IssueIdentifier(issueIdentifier), new ProviderConfigId(issueProviderConfigId), ct),
        });

    // ── GET /active-identifiers ───────────────────────────────────────────

    /// <summary>
    /// GET /api/work-items/active-identifiers
    /// Returns the set of (IssueIdentifier, IssueProviderConfigId) pairs that have active
    /// (non-terminal) WorkItems OR were recently terminated.
    /// Used by KubernetesWorkDistributor.GetActiveIssueIdentifiersAsync for dispatch deduplication.
    /// 200 with array of { issueIdentifier, issueProviderConfigId }.
    /// </summary>
    internal static async Task<IResult> GetActiveIdentifiers(
        WorkItemStore store,
        CancellationToken ct) =>
        TypedResults.Ok((IReadOnlyList<ActiveIdentifierDto>)(await store.GetActiveIdentifiersAsync(ct))
            .Select(p => new ActiveIdentifierDto(p.IssueIdentifier, p.IssueProviderConfigId))
            .ToList());

    /// <summary>
    /// DTO returned by <see cref="GetActiveIdentifiers"/>. Named type eliminates the
    /// S1944 suspicious-cast warning and preserves field-name stability on the wire.
    /// </summary>
    internal sealed record ActiveIdentifierDto(string IssueIdentifier, string IssueProviderConfigId);

    // ── GET /latest-outcome ───────────────────────────────────────────────

    /// <summary>
    /// GET /api/work-items/latest-outcome?issueIdentifier=...&amp;issueProviderConfigId=...
    /// Returns the status and final label of the most recently created work item for the given
    /// issue and provider. Used by the orphaned-label recovery sweep to distinguish a
    /// silently-succeeded run (hub completion report was lost) from a genuinely dead one.
    /// 200 with <see cref="WorkItemLatestOutcome"/>, or 404 when no work item exists or
    /// issueProviderConfigId is empty.
    /// </summary>
    internal static async Task<IResult> GetLatestOutcome(
        string issueIdentifier,
        string issueProviderConfigId,
        WorkItemStore store,
        CancellationToken ct)
    {
        // ProviderConfigId rejects an empty string, and no work item belongs to an unnamed provider
        if (string.IsNullOrEmpty(issueProviderConfigId))
            return TypedResults.NotFound();

        var outcome = await store.GetLatestOutcomeAsync(
            new IssueIdentifier(issueIdentifier), new ProviderConfigId(issueProviderConfigId), ct);
        return outcome is null ? TypedResults.NotFound() : TypedResults.Ok(outcome);
    }

    // ── POST /{id}/priority ───────────────────────────────────────────────

    /// <summary>
    /// POST /api/work-items/{id}/priority
    /// Body: { "priorityWeight": int }
    /// Sets <see cref="WorkItemEntity.PriorityWeight"/> on a Pending work item.
    /// Returns 200 on success.
    /// Returns 400 if <c>priorityWeight</c> is outside [0, 1000].
    /// Returns 409 if the item is not in Pending status.
    /// Returns 404 if the item does not exist.
    /// </summary>
    internal static async Task<IResult> PostPriorityWeight(
        Guid id,
        [FromBody] PriorityWeightRequest request,
        WorkItemTransitionService transitionService,
        CancellationToken ct)
    {
        if (request.PriorityWeight is null)
            return TypedResults.BadRequest("priorityWeight is required.");

        if (request.PriorityWeight < 0 || request.PriorityWeight > 1000)
            return TypedResults.BadRequest("priorityWeight must be between 0 and 1000 (inclusive).");

        var result = await transitionService.UpdatePriorityWeightAsync(id, request.PriorityWeight.Value, ct: ct);

        return result switch
        {
            Infrastructure.Persistence.Services.UpdatePriorityWeightResult.Success => TypedResults.Ok(),
            Infrastructure.Persistence.Services.UpdatePriorityWeightResult.NotPending =>
                TypedResults.Conflict("Cannot update PriorityWeight: work item is not in Pending status."),
            Infrastructure.Persistence.Services.UpdatePriorityWeightResult.ConcurrencyConflict =>
                TypedResults.Conflict("Cannot update PriorityWeight: concurrent update conflict, please retry."),
            _ => TypedResults.NotFound()
        };
    }

}

/// <summary>
/// Request body for POST /api/work-items/{id}/priority.
/// </summary>
public sealed class PriorityWeightRequest
{
    /// <summary>
    /// Dispatch priority weight. Must be between 0 and 1000 (inclusive). Required.
    /// </summary>
    public int? PriorityWeight { get; init; }
}
