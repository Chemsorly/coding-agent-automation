using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Registry;

namespace CodingAgent.Infrastructure.Persistence.Services;

/// <summary>
/// Handles optimistic concurrency conflicts on WorkItem status updates.
/// Uses IDbContextFactory for singleton-safe context creation (compatible with BackgroundServices).
/// Wraps DB operations with a Polly resilience pipeline for transient fault tolerance.
/// </summary>
public sealed class WorkItemTransitionService : IWorkItemQueryService, IWorkItemTransitionService
{
    private readonly IDbContextFactory<PipelineDbContext> _dbFactory;
    private readonly ILogger<WorkItemTransitionService> _logger;
    private readonly ResiliencePipeline? _resiliencePipeline;

    /// <summary>
    /// Well-known pipeline key for DB background operations (matches WorkDistributionRegistration).
    /// </summary>
    internal const string DbBackgroundPipelineKey = "db-background";

    public WorkItemTransitionService(
        IDbContextFactory<PipelineDbContext> dbFactory,
        ILogger<WorkItemTransitionService> logger,
        ResiliencePipelineProvider<string>? pipelineProvider = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;

        // Optional: if Polly pipelines are registered (DB mode), use them for transient fault retry.
        if (pipelineProvider is not null)
        {
            try
            {
                _resiliencePipeline = pipelineProvider.GetPipeline(DbBackgroundPipelineKey);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Failed to resolve resilience pipeline '{Key}', operating without retry protection",
                    DbBackgroundPipelineKey);
            }
        }
    }

    /// <summary>
    /// Attempts a state transition with retry-on-conflict and returns a rich <see cref="TransitionResult"/>
    /// discriminating between an actual state change, an idempotent no-op, a rejected transition, and a
    /// missing work item.
    /// </summary>
    /// <remarks>
    /// Use this overload when the caller needs to distinguish an idempotent no-op
    /// (item already at <paramref name="target"/>) from a real transition — for example,
    /// to gate telemetry or lifecycle events that must fire exactly once.
    /// All other callers should use <see cref="TransitionAsync"/> which preserves the historical
    /// <c>bool</c> contract.
    /// </remarks>
    /// <param name="workItemId">The work item to transition.</param>
    /// <param name="target">The desired target status.</param>
    /// <param name="mutate">Optional action to set additional fields during the transition (e.g., CompletedAt, ErrorMessage). Not called on the idempotent no-op path.</param>
    /// <param name="maxRetries">Maximum retry attempts on concurrency conflict (default 3).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<TransitionResult> TransitionDetailedAsync(
        Guid workItemId, WorkItemStatus target,
        Action<WorkItemEntity>? mutate = null,
        int maxRetries = 3,
        CancellationToken ct = default)
    {
        if (_resiliencePipeline is not null)
        {
            return await _resiliencePipeline.ExecuteAsync(
                async token => await TransitionCoreAsync(workItemId, target, mutate, maxRetries, token),
                ct);
        }

        return await TransitionCoreAsync(workItemId, target, mutate, maxRetries, ct);
    }

    /// <summary>
    /// Attempts a state transition with retry-on-conflict.
    /// Re-reads the row after DbUpdateConcurrencyException and re-validates
    /// that the transition is still legal against the refreshed state.
    /// Returns true if transition succeeded OR the item was already at the target state
    /// (idempotent); returns false if rejected or the work item does not exist.
    /// </summary>
    /// <remarks>
    /// When the caller must distinguish an idempotent no-op from a real transition (e.g. to gate
    /// telemetry that should fire exactly once), use <see cref="TransitionDetailedAsync"/> instead.
    /// </remarks>
    /// <param name="workItemId">The work item to transition.</param>
    /// <param name="target">The desired target status.</param>
    /// <param name="mutate">Optional action to set additional fields during the transition (e.g., CompletedAt, ErrorMessage).</param>
    /// <param name="maxRetries">Maximum retry attempts on concurrency conflict (default 3).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> TransitionAsync(
        Guid workItemId, WorkItemStatus target,
        Action<WorkItemEntity>? mutate = null,
        int maxRetries = 3,
        CancellationToken ct = default)
    {
        var result = await TransitionDetailedAsync(workItemId, target, mutate, maxRetries, ct);
        return result is TransitionResult.Transitioned or TransitionResult.AlreadyAtTarget;
    }

    private async Task<TransitionResult> TransitionCoreAsync(
        Guid workItemId, WorkItemStatus target,
        Action<WorkItemEntity>? mutate,
        int maxRetries, CancellationToken ct)
    {
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var item = await db.WorkItems.FindAsync([workItemId], ct);
            if (item is null)
            {
                _logger.LogWarning("WorkItem {WorkItemId} not found during transition to {Target}", workItemId, target);
                return TransitionResult.NotFound;
            }

            // Already at target — idempotent no-op, no DB write needed.
            // Do NOT invoke mutate: the fields it would set were already applied on the first transition.
            if (item.Status == target) return TransitionResult.AlreadyAtTarget;

            // Validate transition is legal from current state
            if (!IsValidTransition(item.Status, target))
            {
                _logger.LogWarning(
                    "Invalid transition for WorkItem {WorkItemId}: {Current} → {Target}",
                    workItemId, item.Status, target);
                return TransitionResult.Rejected;
            }

            item.Status = target;
            mutate?.Invoke(item);

            try
            {
                await db.SaveChangesAsync(ct);
                return TransitionResult.Transitioned;
            }
            catch (DbUpdateConcurrencyException) when (attempt < maxRetries)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation( // NOSONAR S6667 — expected concurrency conflict, retried; the message says so
                        "Concurrency conflict on WorkItem {WorkItemId} transition to {Target}, retry {Attempt}/{MaxRetries}",
                        workItemId, target, attempt + 1, maxRetries);
                // Row modified by another writer — retry with fresh state
            }
            catch (DbUpdateConcurrencyException ex)
            {
                // Final attempt exhausted — all retries consumed by concurrency conflicts
                _logger.LogWarning(ex,
                    "WorkItem {WorkItemId} transition to {Target} failed after all retries (concurrency exhausted)",
                    workItemId, target);
                // TODO: ConcurrencyExhausted is semantically distinct from an invalid state-machine transition
                // (e.g. Cancelled → Succeeded) but both surface here as TransitionResult.Rejected. PostStatus
                // returns 400 BadRequest for Rejected, so a valid transition exhausted by write contention
                // incorrectly produces a 400 instead of a 5xx. Consider adding a ConcurrencyExhausted member
                // to TransitionResult (or mapping to 503 in PostStatus) to prevent false 400s under contention.
                return TransitionResult.Rejected;
            }
        }

        _logger.LogWarning(
            "WorkItem {WorkItemId} transition to {Target} failed after exhausting all retries",
            workItemId, target);
        // TODO: Same as above — concurrency exhaustion mapped to Rejected. See comment in the catch block above.
        return TransitionResult.Rejected;
    }

    /// <summary>
    /// Atomic compare-and-swap transition.
    /// Succeeds only if the current status matches <paramref name="expectedCurrent"/>.
    /// Never idempotent — returns false when current == target regardless of expectedCurrent.
    /// Two concurrent callers with the same expectedCurrent will see exactly one succeed.
    /// </summary>
    /// <param name="workItemId">The work item to transition.</param>
    /// <param name="expectedCurrent">The status the row must currently have for the transition to apply.</param>
    /// <param name="target">The desired target status.</param>
    /// <param name="mutate">Optional action to set additional fields on success (e.g., AssignedAgentId, DispatchedAt).</param>
    /// <param name="ct">Cancellation token.</param>
    public async Task<bool> TransitionIfAsync(
        Guid workItemId,
        WorkItemStatus expectedCurrent,
        WorkItemStatus target,
        Action<WorkItemEntity>? mutate = null,
        CancellationToken ct = default)
    {
        return await TransitionIfAsync(workItemId, item => item.Status == expectedCurrent, target, mutate, ct);
    }

    /// <summary>
    /// Atomic compare-and-swap transition on a row predicate (spec 056 DD11): succeeds only when <paramref name="matches"/>
    /// holds for the current row (for example its status is one of several and its Job is the reporter). Never idempotent;
    /// two concurrent callers see exactly one succeed (the row version is the concurrency token).
    /// </summary>
    public async Task<bool> TransitionIfAsync(
        Guid workItemId,
        Func<WorkItemEntity, bool> matches,
        WorkItemStatus target,
        Action<WorkItemEntity>? mutate = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(matches);
        if (_resiliencePipeline is not null)
            return await _resiliencePipeline.ExecuteAsync(
                async token => await TransitionIfCoreAsync(workItemId, matches, target, mutate, 3, token), ct);

        return await TransitionIfCoreAsync(workItemId, matches, target, mutate, 3, ct);
    }

    private async Task<bool> TransitionIfCoreAsync(
        Guid workItemId, Func<WorkItemEntity, bool> matches, WorkItemStatus target,
        Action<WorkItemEntity>? mutate, int maxRetries, CancellationToken ct)
    {
        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var item = await db.WorkItems.FindAsync([workItemId], ct);
            if (item is null)
            {
                _logger.LogWarning("WorkItem {WorkItemId} not found during TransitionIfAsync to {Target}", workItemId, target);
                return false;
            }

            if (!CanTransitionIf(item, matches, target))
                return false;

            item.Status = target;
            mutate?.Invoke(item);

            try
            {
                await db.SaveChangesAsync(ct);
                return true;
            }
            catch (DbUpdateConcurrencyException ex) when (attempt < maxRetries)
            {
                if (_logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation(
                        ex,
                        "Concurrency conflict on WorkItem {WorkItemId} TransitionIfAsync to {Target}, retry {Attempt}/{MaxRetries}",
                        workItemId, target, attempt + 1, maxRetries);
                // Row changed — retry; the loop will re-read and re-check both conditions
            }
            catch (DbUpdateConcurrencyException ex)
            {
                // Final attempt exhausted — all retries consumed by concurrency conflicts
                _logger.LogWarning(
                    ex,
                    "WorkItem {WorkItemId} TransitionIfAsync to {Target} failed after all retries (concurrency exhausted)",
                    workItemId, target);
                return false;
            }
        }

        _logger.LogWarning(
            "WorkItem {WorkItemId} TransitionIfAsync to {Target} failed after exhausting all retries",
            workItemId, target);
        return false;
    }

    /// <summary>The compare step of <see cref="TransitionIfCoreAsync"/>: whether the row, as just read, may move to <paramref name="target"/>.</summary>
    private bool CanTransitionIf(WorkItemEntity item, Func<WorkItemEntity, bool> matches, WorkItemStatus target)
    {
        // Not idempotent — fail if already at target
        if (item.Status == target) return false;

        // CAS guard — fail if the row does not match
        if (!matches(item)) return false;

        // Standard transition validation
        if (IsValidTransition(item.Status, target)) return true;

        _logger.LogWarning(
            "Invalid transition for WorkItem {WorkItemId}: {Current} → {Target} (TransitionIfAsync)",
            item.Id, item.Status, target);
        return false;
    }

    /// <summary>
    /// Determines whether a state transition from <paramref name="current"/> to <paramref name="target"/> is allowed.
    /// </summary>
    public static bool IsValidTransition(WorkItemStatus current, WorkItemStatus target)
        => (current, target) switch
        {
            // Pending→Dispatched: the dispatch (POST /api/work-items/{id}/dispatch), which the Scheduler's
            // WorkItemDispatchLoop calls for all task types.
            (WorkItemStatus.Pending, WorkItemStatus.Dispatched or WorkItemStatus.Failed or WorkItemStatus.Cancelled) => true,
            // Dispatched→Pending: back to the queue for a retry instead of staying Dispatched. Spec 052 deleted
            // the caller-less POST /api/work-items/{id}/requeue; the transition stays valid in process.
            (WorkItemStatus.Dispatched, WorkItemStatus.Running or WorkItemStatus.Failed or WorkItemStatus.Cancelled or WorkItemStatus.Pending) => true,
            (WorkItemStatus.Running, WorkItemStatus.Succeeded or WorkItemStatus.Failed or WorkItemStatus.Cancelled) => true,
            // Requeue paths: Failed/Cancelled → Pending (Req 6.1; the /requeue endpoint is gone, see above)
            (WorkItemStatus.Failed, WorkItemStatus.Pending) => true,
            (WorkItemStatus.Cancelled, WorkItemStatus.Pending) => true,
            _ => false
        };

    /// <summary>
    /// Attempts to recover a WorkItem from a race-induced Failed state.
    /// This is an explicit, auditable bypass of the terminal state machine rule that activates
    /// when the FailureReason is <see cref="FailureReason.InfrastructureFailure"/> (e.g., SignalR
    /// delivery timeout) or <see cref="FailureReason.Timeout"/> (e.g., ReconciliationLoop timeout
    /// race where the agent completed after the server gave up waiting). Both reasons represent
    /// "server gave up waiting, but the agent may still succeed" and share identical recovery semantics.
    /// Does NOT modify IsValidTransition — the standard state machine remains strict.
    /// Wraps DB operations in the Polly resilience pipeline for transient fault tolerance,
    /// and retries up to 3 times on DbUpdateConcurrencyException (matching TransitionCoreAsync).
    /// </summary>
    /// <param name="workItemId">The work item to recover.</param>
    /// <param name="desiredStatus">The target status (Running, Succeeded or Failed; Cancelled is not recovered).</param>
    /// <param name="mutate">Optional action to set additional fields during recovery.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>True if recovery succeeded, false if not applicable (wrong state, wrong reason, or item not found).</returns>
    public async Task<bool> TryRecoverFromInfrastructureFailureAsync(
        Guid workItemId, WorkItemStatus desiredStatus,
        Action<WorkItemEntity>? mutate = null,
        CancellationToken ct = default)
    {
        if (_resiliencePipeline is not null)
        {
            return await _resiliencePipeline.ExecuteAsync(
                async token => await TryRecoverFromInfrastructureFailureCoreAsync(workItemId, desiredStatus, mutate, token),
                ct);
        }

        return await TryRecoverFromInfrastructureFailureCoreAsync(workItemId, desiredStatus, mutate, ct);
    }

    private async Task<bool> TryRecoverFromInfrastructureFailureCoreAsync(
        Guid workItemId, WorkItemStatus desiredStatus,
        Action<WorkItemEntity>? mutate,
        CancellationToken ct)
    {
        const int MaxRetries = 3;

        // Validate desiredStatus upfront (no retry needed for invalid input)
        if (!IsRecoverableTargetStatus(desiredStatus))
        {
            return false;
        }

        for (int attempt = 0; attempt <= MaxRetries; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var item = await db.WorkItems.FindAsync([workItemId], ct);
            if (item is null)
            {
                _logger.LogWarning("TryRecoverFromInfrastructureFailure: WorkItem {WorkItemId} not found", workItemId);
                return false;
            }

            // Idempotent: already at target
            if (item.Status == desiredStatus)
                return true;

            if (!IsRaceInducedFailure(item))
                return false;

            // Perform the recovery transition
            item.Status = desiredStatus;
            mutate?.Invoke(item);

            try
            {
                await db.SaveChangesAsync(ct);
                _logger.LogWarning(
                    "Recovered WorkItem {WorkItemId} from {FailureReason}-induced Failed to {DesiredStatus}",
                    workItemId, item.FailureReason, desiredStatus);
                return true;
            }
            catch (DbUpdateConcurrencyException) when (attempt < MaxRetries)
            {
                var retryAttempt = attempt + 1;
                if (_logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation( // NOSONAR S6667 — expected concurrency conflict, retried; the message says so
                        "Concurrency conflict on WorkItem {WorkItemId} recovery to {DesiredStatus}, retry {Attempt}/{MaxRetries}",
                        workItemId, desiredStatus, retryAttempt, MaxRetries);
                // Row modified by another writer — retry with fresh state
            }
            catch (DbUpdateConcurrencyException ex)
            {
                // Final attempt exhausted — all retries consumed by concurrency conflicts
                _logger.LogWarning(ex,
                    "WorkItem {WorkItemId} recovery to {DesiredStatus} failed after all retries (concurrency exhausted)",
                    workItemId, desiredStatus);
                return false;
            }
        }

        _logger.LogWarning(
            "WorkItem {WorkItemId} recovery to {DesiredStatus} failed after exhausting all retries",
            workItemId, desiredStatus);
        return false;
    }

    // Not Cancelled: an agent that reports Cancelled after the server gave up was stopped by that
    // timeout, so the failure stands and the run keeps agent:state:error (#3009). agent:state:cancelled would read
    // as an operator's abandon and block rework.
    private static bool IsRecoverableTargetStatus(WorkItemStatus desiredStatus)
        => desiredStatus is WorkItemStatus.Running or WorkItemStatus.Succeeded or WorkItemStatus.Failed;

    private static bool IsRaceInducedFailure(WorkItemEntity item)
    {
        // Only recover from Failed state
        if (item.Status != WorkItemStatus.Failed)
            return false;

        // Only recover race-induced failures (delivery timeouts, reconciliation-loop timeouts),
        // not legitimate agent errors. Both InfrastructureFailure and Timeout represent
        // "server gave up waiting, but agent may still succeed" — recovery semantics are identical.
        // A claim refused for a routing reason is InfrastructureFailure too (spec 053 req 4.5), but no retry changes it.
        return item.FailureReason is FailureReason.InfrastructureFailure or FailureReason.Timeout
            && !IsRoutingRefusal(item.Payload);
    }

    /// <summary>Whether the payload records a refused claim (<see cref="AgentRouteRefusalReason.PayloadProperty"/>).</summary>
    private static bool IsRoutingRefusal(string? payload)
    {
        if (string.IsNullOrEmpty(payload))
            return false;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty(AgentRouteRefusalReason.PayloadProperty, out var reason)
                && reason.ValueKind == System.Text.Json.JsonValueKind.String;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Gets the current status of a work item, or null if not found.
    /// Used by <see cref="WorkItemFallbackTransitionService"/> for early-exit detection.
    /// </summary>
    public async Task<WorkItemStatus?> GetCurrentStatusAsync(Guid workItemId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.WorkItems.AsNoTracking()
            .Where(w => w.Id == workItemId)
            .Select(w => (WorkItemStatus?)w.Status)
            .FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Gets the current RetryCount for a work item.
    /// </summary>
    public async Task<int> GetRetryCountAsync(Guid workItemId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var item = await db.WorkItems.AsNoTracking().FirstOrDefaultAsync(w => w.Id == workItemId, ct);
        return item?.RetryCount ?? 0;
    }

    /// <summary>
    /// Updates the <see cref="WorkItemEntity.PriorityWeight"/> of a Pending work item.
    /// Returns <see langword="true"/> on success, <see langword="false"/> if not found or not Pending.
    /// The caller is responsible for range validation (0–1000) before calling this method.
    /// Retries up to <paramref name="maxRetries"/> times on DbUpdateConcurrencyException.
    /// </summary>
    public async Task<UpdatePriorityWeightResult> UpdatePriorityWeightAsync(
        Guid workItemId,
        int priorityWeight,
        int maxRetries = 3,
        CancellationToken ct = default)
    {
        Exception? lastConcurrencyEx = null;

        for (int attempt = 0; attempt <= maxRetries; attempt++)
        {
            await using var db = await _dbFactory.CreateDbContextAsync(ct);
            var item = await db.WorkItems.FindAsync([workItemId], ct);
            if (item is null)
                return UpdatePriorityWeightResult.NotFound;

            if (item.Status != WorkItemStatus.Pending)
                return UpdatePriorityWeightResult.NotPending;

            item.PriorityWeight = priorityWeight;

            try
            {
                await db.SaveChangesAsync(ct);
                return UpdatePriorityWeightResult.Success;
            }
            catch (DbUpdateConcurrencyException ex)
            {
                lastConcurrencyEx = ex;
                if (attempt < maxRetries && _logger.IsEnabled(LogLevel.Information))
                    _logger.LogInformation(
                        ex,
                        "Concurrency conflict on WorkItem {WorkItemId} PriorityWeight update, retry {Attempt}/{MaxRetries}",
                        workItemId, attempt + 1, maxRetries);
            }
        }

        _logger.LogWarning(
            lastConcurrencyEx,
            "WorkItem {WorkItemId} PriorityWeight update failed after all {MaxRetries} retries (concurrency exhausted)",
            workItemId, maxRetries);
        return UpdatePriorityWeightResult.ConcurrencyConflict;
    }

    /// <summary>
    /// Re-queues a work item: transitions back to Pending, increments RetryCount,
    /// clears DispatchedAt and AssignedAgentId so the drain service picks it up again.
    /// </summary>
    public async Task RequeueAsync(Guid workItemId, CancellationToken ct)
    {
        await TransitionAsync(workItemId, WorkItemStatus.Pending, item =>
        {
            item.RetryCount++;
            item.DispatchedAt = null;
            item.AssignedAgentId = null;
            // Clear the claimed PVC so QueryAvailablePvcsAsync does not count this requeued item
            // as consuming a credential slot. If the K8s Job creation failed, no agent ever ran
            // against this PVC, so the slot must be released back to the pool (issue #2338).
            item.ClaimedPvcName = null;
        }, ct: ct);
    }

    /// <inheritdoc />
    public async Task<bool> HasAgentErrorSinceAsync(
        IssueIdentifier issueIdentifier, ProviderConfigId issueProviderConfigId,
        DateTimeOffset since, CancellationToken ct)
    {
        var issueIdentifierValue = issueIdentifier.Value;
        var providerConfigIdValue = issueProviderConfigId.Value;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.WorkItems.AnyAsync(w =>
            w.IssueIdentifier == issueIdentifierValue
            && w.IssueProviderConfigId == providerConfigIdValue
            && w.Status == WorkItemStatus.Failed
            && w.FailureReason == FailureReason.AgentError
            && w.CompletedAt > since, ct);
    }

    /// <inheritdoc />
    public async Task<DateTimeOffset?> GetLastSuccessfulCompletionAsync(
        IssueIdentifier issueIdentifier, ProviderConfigId issueProviderConfigId,
        CancellationToken ct)
    {
        var issueIdentifierValue = issueIdentifier.Value;
        var providerConfigIdValue = issueProviderConfigId.Value;
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        return await db.WorkItems
            .Where(w => w.IssueIdentifier == issueIdentifierValue
                && w.IssueProviderConfigId == providerConfigIdValue
                && w.Status == WorkItemStatus.Succeeded
                && w.CompletedAt != null)
            .Select(w => w.CompletedAt)
            .MaxAsync(ct);
    }
}

/// <summary>
/// Result codes returned by <see cref="WorkItemTransitionService.UpdatePriorityWeightAsync"/>.
/// </summary>
public enum UpdatePriorityWeightResult
{
    /// <summary>Update succeeded.</summary>
    Success,
    /// <summary>Work item was not found.</summary>
    NotFound,
    /// <summary>Work item exists but is not in Pending status.</summary>
    NotPending,
    /// <summary>Save failed after all retry attempts due to repeated concurrency conflicts.</summary>
    ConcurrencyConflict
}
