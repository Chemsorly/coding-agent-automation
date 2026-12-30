using System.Text.Json;
using CodingAgent.AgentGateway;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CodingAgent.Api;

/// <summary>
/// Outcome of a <see cref="WorkItemStatusTransitionService.TransitionAsync"/> call.
/// Mirrors the semantics of <see cref="TransitionResult"/> but is surfaced as a typed enum
/// that callers can map to <c>IResult</c> without taking a dependency on the persistence layer.
/// </summary>
public enum StatusTransitionOutcome
{
    /// <summary>A real state change was made and lifecycle events were dispatched.</summary>
    Transitioned,

    /// <summary>The item was already at the requested status; no change was made.</summary>
    AlreadyAtTarget,

    /// <summary>The work item does not exist.</summary>
    NotFound,

    /// <summary>The requested transition is not valid from the item's current state.</summary>
    Rejected,
}

/// <summary>
/// Encapsulates the compound status-transition orchestration that was previously inline in
/// <c>WorkItemAgentEndpoints.PostStatus</c>:
/// <list type="bullet">
///   <item>Infrastructure-recovery guard for <c>Running</c> requests (issue #2459).</item>
///   <item>Terminal-idempotency pre-read guard for incoming terminal statuses (issue #2461).</item>
///   <item><see cref="WorkItemTransitionService.TransitionDetailedAsync"/> call with entity mutation.</item>
///   <item>Lifecycle dispatch (<see cref="IRunLifecycleManager.FailRunWithLabelAsync"/> /
///         <see cref="IRunLifecycleManager.CancelRunAsync"/>) gated on
///         <see cref="TransitionResult.Transitioned"/>.</item>
///   <item>Terminal-status telemetry emission (fire-and-forget, or awaited via test seam).</item>
/// </list>
/// Placed in <c>CodingAgent.Api</c> (not <c>CodingAgent.Orchestration</c>) because it depends on
/// the concrete <see cref="WorkItemTransitionService"/> from <c>CodingAgent.Infrastructure.Persistence</c>,
/// and the architecture boundary enforced by <c>Orchestration_ShouldNot_ReferenceInfrastructurePersistenceAssembly</c>
/// prohibits that dependency from the Orchestration assembly.
/// </summary>
public sealed partial class WorkItemStatusTransitionService
{
    private readonly WorkItemTransitionService _transitionService;
    private readonly IRunLifecycleManager _runLifecycleManager;
    private readonly ILogger<WorkItemStatusTransitionService> _logger;
    private readonly IDbContextFactory<PipelineDbContext>? _dbFactory;
    private readonly IProviderFailureHandler? _providerFailures;
    private readonly IActiveRunRegistry? _runs;

    public WorkItemStatusTransitionService(
        WorkItemTransitionService transitionService,
        IRunLifecycleManager runLifecycleManager,
        ILogger<WorkItemStatusTransitionService> logger,
        IDbContextFactory<PipelineDbContext>? dbFactory = null,
        IProviderFailureHandler? providerFailures = null,
        IActiveRunRegistry? runs = null)
    {
        ArgumentNullException.ThrowIfNull(transitionService);
        ArgumentNullException.ThrowIfNull(runLifecycleManager);
        ArgumentNullException.ThrowIfNull(logger);

        _transitionService = transitionService;
        _runLifecycleManager = runLifecycleManager;
        _logger = logger;
        _dbFactory = dbFactory;
        _providerFailures = providerFailures;
        _runs = runs;
    }

    /// <summary>
    /// Performs the compound transition: infra-recovery guard → idempotency guard →
    /// <see cref="WorkItemTransitionService.TransitionDetailedAsync"/> → lifecycle dispatch → telemetry.
    /// </summary>
    /// <param name="id">Work item ID.</param>
    /// <param name="request">The incoming status request from the agent.</param>
    /// <param name="ct">Request-scoped cancellation token. It applies until the status is saved: the run's cleanup and
    /// the telemetry after that get <see cref="CancellationToken.None"/>, so they finish when the caller disconnects.
    /// For a provider failure report it applies until the handler has ended the item
    /// (<see cref="IProviderFailureHandler.HandleAsync"/>).</param>
    /// <param name="awaitTelemetry">
    /// When <c>true</c>, the telemetry task is awaited before returning. Used by integration
    /// tests that assert metric side-effects synchronously. Production callers never pass this.
    /// </param>
    // Suppression: CA1068 — awaitTelemetry is a test-only seam appended after ct intentionally,
    // matching the pre-existing pattern in WorkItemAgentEndpoints.PostStatus.
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1068", Justification = "Test seam bool appended after ct intentionally")]
    public async Task<StatusTransitionOutcome> TransitionAsync(
        Guid id,
        WorkItemStatusRequest request,
        CancellationToken ct,
        bool awaitTelemetry = false,
        string? agentCaller = null)
    {
        ArgumentNullException.ThrowIfNull(request);

        // ── Spec 056 DD11: a provider failure from the agent that runs the item ───────────────────
        // Handled first and never falls through: the item is ended and queued again, exactly once. A provider failure
        // posted with the operator key is ignored (agentCaller null): the request is handled as a plain Failed.
        if (await TryHandleProviderFailureAsync(id, request, agentCaller, ct) is { } providerOutcome)
            return providerOutcome;

        // NOTE: [WARNING] id is not validated for Guid.Empty. Passing Guid.Empty flows through to
        // TryRecoverFromInfrastructureFailureAsync and then TransitionDetailedAsync, which will issue
        // a DB query returning null (not found) and return StatusTransitionOutcome.NotFound. This is the
        // correct observable outcome, but Guid.Empty reaching the persistence layer is a correctness
        // hazard if EF or the DB ever treats the all-zeros GUID specially (e.g. default value handling,
        // optimistic concurrency on a default GUID). Consider returning NotFound early for an empty id,
        // or throwing ArgumentException to fail fast at the public boundary.

        // ── Infrastructure-recovery guard (issue #2459) ───────────────────────────────────
        // When the agent reports Running, attempt to recover a Failed/Timeout or
        // Failed/InfrastructureFailure item back to Running before reaching
        // TransitionDetailedAsync (which would reject Failed→Running as invalid).
        if (request.Status == WorkItemStatus.Running)
        {
            var recovered = await _transitionService.TryRecoverFromInfrastructureFailureAsync(
                id, WorkItemStatus.Running,
                mutate: entity => ApplyStatusMutation(entity, request),
                ct: ct);
            if (recovered)
                return StatusTransitionOutcome.Transitioned;
            // false → not a recoverable race; fall through to TransitionDetailedAsync.
        }

        // ── Pre-read terminal-idempotency guard (issue #2461) ─────────────────────────────
        // For incoming terminal statuses, read the current DB status and return AlreadyAtTarget
        // silently when the item is already terminal: the first terminal report wins and later
        // ones are no-ops. This prevents the "Invalid transition" warning that TransitionCoreAsync
        // would emit for Cancelled→Failed, Failed→Succeeded, etc. — the JobController reports
        // Succeeded for every Job that ended Complete, including runs the agent recorded as Failed.
        // The warning cannot be suppressed after TransitionCoreAsync returns Rejected, so a
        // pre-read is required.
        var incomingIsTerminal = request.Status is WorkItemStatus.Failed or WorkItemStatus.Cancelled or WorkItemStatus.Succeeded;
        if (incomingIsTerminal)
        {
            var currentStatus = await _transitionService.GetCurrentStatusAsync(id, ct);
            if (IsTerminal(currentStatus))
                return await AlreadyTerminalAsync(id, request, awaitTelemetry);
            // null → item not found; fall through so TransitionDetailedAsync returns NotFound.
            // Any non-terminal current status → fall through for normal processing.
        }

        // ── Core transition ───────────────────────────────────────────────────────────────
        var transitionResult = await _transitionService.TransitionDetailedAsync(
            id, request.Status,
            mutate: entity => ApplyStatusMutation(entity, request),
            ct: ct);

        if (transitionResult == TransitionResult.NotFound)
            return StatusTransitionOutcome.NotFound;

        if (transitionResult == TransitionResult.Rejected)
        {
            // The pre-read above and the transition are two separate reads. Another terminal report (the agent's
            // hub completion vs. the JobController's timeout report) can land between them, so the transition
            // then sees a terminal item and rejects the loser. The first terminal report wins and later ones are
            // no-ops, so answer exactly as the pre-read would have had it run a moment later, instead of a 400.
            if (incomingIsTerminal && IsTerminal(await _transitionService.GetCurrentStatusAsync(id, ct)))
                return await AlreadyTerminalAsync(id, request, awaitTelemetry);
            return StatusTransitionOutcome.Rejected;
        }

        // ── Lifecycle dispatch + telemetry (Transitioned only) ───────────────────────────
        if (transitionResult == TransitionResult.Transitioned)
        {
            await DispatchTransitionedAsync(id, request, awaitTelemetry);
            return StatusTransitionOutcome.Transitioned;
        }

        // AlreadyAtTarget — idempotent no-op
        return StatusTransitionOutcome.AlreadyAtTarget;
    }

    /// <summary>
    /// Takes an item out of the queue: Pending → Cancelled with <paramref name="reason"/>, its run into the history as
    /// cancelled, the run outcome counted. Only an item that is still Pending: false, and nothing changed, when another
    /// transition came first. Unlike a Cancelled status report it writes no label.
    /// </summary>
    public async Task<bool> CancelQueuedAsync(Guid id, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);

        var request = new WorkItemStatusRequest { Status = WorkItemStatus.Cancelled, ErrorMessage = reason };
        if (!await _transitionService.TransitionIfAsync(
                id, WorkItemStatus.Pending, WorkItemStatus.Cancelled, entity => ApplyStatusMutation(entity, request), ct))
        {
            return false;
        }

        // The item left the queue: finish without the caller's token, or its run would stay active.
        await _runLifecycleManager.CancelQueuedRunAsync(new RunId(id.ToString()), reason, CancellationToken.None);
        await EmitTerminalStatusTelemetryAsync(id, request, _dbFactory, CancellationToken.None);
        return true;
    }

    // ── Private helpers ───────────────────────────────────────────────────────────────────

    /// <summary>The handler's outcome for an agent's Failed status carrying a provider failure; null otherwise.</summary>
    private async Task<StatusTransitionOutcome?> TryHandleProviderFailureAsync(
        Guid id, WorkItemStatusRequest request, string? agentCaller, CancellationToken ct)
    {
        if (request.Status != WorkItemStatus.Failed || agentCaller is null || _providerFailures is null
            || ReadProviderFailure(request.Result) is not { } providerFailure)
        {
            return null;
        }

        return await _providerFailures.HandleAsync(id, agentCaller, providerFailure, ct)
            ? StatusTransitionOutcome.Transitioned
            : StatusTransitionOutcome.AlreadyAtTarget;
    }

    /// <summary>The provider failure of a completion payload; null when absent or the payload cannot be read.</summary>
    private static AgentProviderFailure? ReadProviderFailure(string? resultJson)
    {
        if (string.IsNullOrEmpty(resultJson))
            return null;
        try
        {
            return JsonSerializer.Deserialize<JobCompletionPayload>(resultJson, PipelineJsonOptions.Lenient)?.ProviderFailure;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsTerminal(WorkItemStatus? status)
        => status is WorkItemStatus.Cancelled or WorkItemStatus.Succeeded or WorkItemStatus.Failed;

    /// <summary>
    /// Outcome for a terminal report that arrives for an item that is already terminal: the first terminal
    /// report wins, so this one changes nothing.
    /// </summary>
    private async Task<StatusTransitionOutcome> AlreadyTerminalAsync(
        Guid id, WorkItemStatusRequest request, bool awaitTelemetry)
    {
        // A consolidation job reports to the hub first, which completes the work item; this HTTP completion
        // then arrives with the job's usage. Record it here — the hub path records no usage.
        if (ResolvePayloadAndFailureReason(request).Payload?.PhaseBreakdown is { Count: > 0 })
        {
            var usageTask = EmitConsolidationUsageTelemetryAsync(id, request, _dbFactory, CancellationToken.None);
            if (awaitTelemetry)
                await usageTask;
            else
                _ = usageTask;
        }
        return StatusTransitionOutcome.AlreadyAtTarget;
    }

    private const string PhaseTag = "phase";
    private const string ProviderTag = "provider";
    private const string ModelTag = "model";

    /// <summary>
    /// Dispatches the run lifecycle event for a real (<see cref="TransitionResult.Transitioned"/>)
    /// state change and launches the terminal-status telemetry. Takes no cancellation token: the state change is
    /// already saved, and a repeated report would not get here again.
    /// </summary>
    private async Task DispatchTransitionedAsync(
        Guid id,
        WorkItemStatusRequest request,
        bool awaitTelemetry)
    {
        if (request.Status is WorkItemStatus.Failed or WorkItemStatus.Cancelled)
            ApplyReportToRun(id, request);

        // The item is saved as ended: finish without the caller's token, or a caller that disconnects loses the run's
        // history row, its final label and the deletion of its Job.
        if (request.Status == WorkItemStatus.Failed)
        {
            var failureReason = request.ErrorMessage ?? request.FailureReason ?? "Infrastructure failure";

            // Resolve the FinalLabel from the payload, allowing only agent:state:needs-refinement
            // on the HTTP Failed path. All other values (including agent:state:error, agent:state:wont-do,
            // any disallowed label, or absent payload) fall back to null — which causes
            // RunLifecycleManager to use its default agent:state:error label.
            string? resolvedFinalLabel = ResolveAllowedFinalLabelFromPayload(request.Result, id);

            await _runLifecycleManager.FailRunWithLabelAsync(
                new RunId(id.ToString()),
                failureReason,
                resolvedFinalLabel,
                ParseFailureReason(request.FailureReason) ?? CodingAgent.Pipeline.Models.FailureReason.InfrastructureFailure,
                SanitizePodLogTail(request.PodLogTail),
                CancellationToken.None);
        }
        else if (request.Status == WorkItemStatus.Cancelled)
        {
            await _runLifecycleManager.CancelRunAsync(new RunId(id.ToString()), ct: CancellationToken.None);
        }

        if (request.Status is WorkItemStatus.Succeeded or WorkItemStatus.Failed or WorkItemStatus.Cancelled)
        {
            // CancellationToken.None is intentional: this task outlives the HTTP request
            // lifetime. The request's token is cancelled when the response is sent,
            // which would cause spurious OperationCanceledException inside the task.
            var emitTask = EmitTerminalStatusTelemetryAsync(id, request, _dbFactory, CancellationToken.None);
            if (awaitTelemetry)
                await emitTask;
            else
                // NOTE: [WARNING] The fire-and-forget discard (_ = emitTask) is safe as long as all
                // awaits inside EmitTerminalStatusTelemetryAsync are covered by the outer try/catch.
                // If EmitTerminalStatusTelemetryAsync is ever modified to add an await outside that
                // try/catch block (e.g. for a new enrichment read), an exception on that path would
                // produce an unobserved faulted Task and trigger TaskScheduler.UnobservedTaskException.
                // The current implementation is safe, but reviewers should ensure any future changes
                // to EmitTerminalStatusTelemetryAsync keep all awaits inside the try/catch.
                _ = emitTask;
        }
    }

    /// <summary>
    /// Copies the agent's final report onto the active run, so the history row written next keeps the cost per phase, the
    /// feedback and the pull request. The hub report with the same data arrives when the run is already gone.
    /// </summary>
    private void ApplyReportToRun(Guid id, WorkItemStatusRequest request)
    {
        // A report without phases (a cancelled run, or one that failed before any agent call) has nothing to keep, and its
        // zero totals would overwrite the ones the run already has.
        if (ResolvePayloadAndFailureReason(request).Payload is not { PhaseBreakdown.Count: > 0 } payload)
            return;

        try
        {
            if (_runs?.GetRun(new RunId(id.ToString())) is not { } run || run.IsConsolidation())
                return;

            // The label is decided by ResolveAllowedFinalLabelFromPayload, not by the report.
            JobCompletionMapper.Apply(run, payload with { FinalLabel = run.FinalLabel });
            _runs.ReplaceRun(run);
        }
        catch (Exception ex)
        {
            // The work item is already terminal, so a repeated report does not get here again: the run must end now.
            _logger.LogWarning(ex, "Could not copy the agent's report to run {RunId}; the run ends without it", id);
        }
    }

    private static void ApplyStatusMutation(WorkItemEntity entity, WorkItemStatusRequest request)
    {
        if (request.AgentId is not null)
            entity.AssignedAgentId = request.AgentId;

        if (request.ErrorMessage is not null)
            entity.ErrorMessage = request.ErrorMessage;
        else if (request.Status == WorkItemStatus.Failed)
            entity.ErrorMessage = "Job failed without specific error information";

        if (request.Result is not null)
            entity.Result = request.Result;

        if (request.BranchName is not null)
            entity.BranchName = request.BranchName;

        if (request.Status == WorkItemStatus.Failed)
        {
            // Enum.TryParse succeeds for numeric string inputs (e.g. "99") even when they don't
            // correspond to a named FailureReason member. The IsDefined guard rejects such values
            // so only named members are persisted to entity.FailureReason. (Issue #2667)
            var parsed = ParseFailureReason(request.FailureReason);
            if (parsed is not null)
                entity.FailureReason ??= parsed;
            else
                entity.FailureReason ??= FailureReason.AgentError;
        }

        if (request.Status is WorkItemStatus.Succeeded or WorkItemStatus.Failed or WorkItemStatus.Cancelled)
            entity.CompletedAt = DateTimeOffset.UtcNow;
    }

    private static async Task EmitTerminalStatusTelemetryAsync(
        Guid id,
        WorkItemStatusRequest request,
        IDbContextFactory<PipelineDbContext>? dbFactory,
        // NOTE: [WARNING] The production call site fires this method as Task.Run with CancellationToken.None
        // (fire-and-forget). The ct parameter is only meaningful on the awaitTelemetry=true integration-test
        // path. If a test passes a cancellable token and cancels it mid-flight during a slow DB read, the
        // telemetry emission will be silently dropped and the test will see a missing metric without a clear
        // error. Consider documenting that ct should always be CancellationToken.None on the fire-and-forget
        // production path, or assert/log when ct can be cancelled to make the discrepancy observable.
        CancellationToken ct = default)
    {
        try
        {
            var (duration, runTypeTag, _, projectName, providerTag, modelTag) =
                await RunOutcomeTelemetry.ResolveRunContextAsync(id, dbFactory, ct);

            var (payload, failureReason) = ResolvePayloadAndFailureReason(request);

            var (outcome, failureReasonTag) = RunOutcomeTelemetry.DeriveOutcome(request.Status, payload, failureReason);

            RunOutcomeTelemetry.RecordRunOutcomeMetrics(runTypeTag, outcome, failureReasonTag, projectName, duration, providerTag, modelTag);

            // Record per-phase LLM usage metrics from the completion payload
            if (payload?.PhaseBreakdown is { Count: > 0 })
                RecordRunUsageMetrics(runTypeTag, payload.PhaseBreakdown, providerTag, modelTag);

            if (payload?.RateLimits is { Count: > 0 })
                RecordRateLimitMetrics(payload.RateLimits);

            Serilog.Log.Information(
                "WorkItem terminal: {WorkItemId} → {Status}, duration={DurationSeconds:F1}s, agent={AgentId}, reason={FailureReason}",
                id, request.Status, duration?.TotalSeconds ?? -1, request.AgentId ?? RunOutcomeTelemetry.UnknownTag,
                failureReason?.ToString() ?? "none");
        }
        catch (Exception ex)
        {
            Serilog.Log.ForContext("SourceContext", nameof(WorkItemStatusTransitionService))
                .Warning(ex, "Failed to emit terminal status telemetry for WorkItem {Id}", id);
        }
    }

    /// <summary>
    /// Records the usage counters of a consolidation run whose HTTP completion arrived after the hub
    /// completed the work item. No-op for every other run type, whose usage the transitioning HTTP
    /// completion already recorded.
    /// </summary>
    private static async Task EmitConsolidationUsageTelemetryAsync(
        Guid id,
        WorkItemStatusRequest request,
        IDbContextFactory<PipelineDbContext>? dbFactory,
        CancellationToken ct)
    {
        try
        {
            var (payload, _) = ResolvePayloadAndFailureReason(request);
            if (payload?.PhaseBreakdown is not { Count: > 0 })
                return;

            var (_, runTypeTag, _, _, providerTag, modelTag) =
                await RunOutcomeTelemetry.ResolveRunContextAsync(id, dbFactory, ct);

            if (runTypeTag != PipelineRunType.Consolidation.ToString().ToLowerInvariant())
                return;

            RecordRunUsageMetrics(runTypeTag, payload.PhaseBreakdown, providerTag, modelTag);
        }
        catch (Exception ex)
        {
            Serilog.Log.ForContext("SourceContext", nameof(WorkItemStatusTransitionService))
                .Warning(ex, "Failed to emit consolidation usage telemetry for WorkItem {Id}", id);
        }
    }

    /// <summary>
    /// Records <c>pipeline.run.tokens</c>, <c>pipeline.run.cost_usd</c>,
    /// <c>pipeline.run.agent_sessions</c>, and <c>pipeline.run.agent_time</c>
    /// for each phase in the per-phase breakdown, plus the phase-less detail counters
    /// (<c>pipeline.run.token_usage</c>, <c>pipeline.run.agent_turns</c>,
    /// <c>pipeline.run.web_search_requests</c>, <c>pipeline.run.billing_cost_usd</c>).
    /// </summary>
    private static void RecordRunUsageMetrics(
        string runTypeTag,
        IReadOnlyDictionary<string, PhaseUsagePayload> phaseBreakdown,
        string routeProviderTag,
        string routeModelTag)
    {
        foreach (var (rawPhase, usage) in phaseBreakdown)
        {
            var phase = PipelineTelemetry.NormalizeRunPhase(rawPhase);
            var provider = string.IsNullOrEmpty(usage.Provider)
                ? routeProviderTag
                : PipelineTelemetry.NormalizeRunProvider(usage.Provider);
            var model = string.IsNullOrEmpty(usage.Model) ? routeModelTag : usage.Model;

            RecordUsageDetailMetrics(runTypeTag, provider, usage);
            RecordContextMetrics(phase, provider, usage);

            if (usage.Tokens > 0)
            {
                PipelineTelemetry.RunTokens.Add(usage.Tokens,
                    new KeyValuePair<string, object?>(RunOutcomeTelemetry.RunTypeTag, runTypeTag),
                    new KeyValuePair<string, object?>(PhaseTag, phase),
                    new KeyValuePair<string, object?>(ProviderTag, provider),
                    new KeyValuePair<string, object?>(ModelTag, model));
            }

            if (usage.Cost is { } cost && cost > 0)
            {
                PipelineTelemetry.RunCostUsd.Add((double)cost,
                    new KeyValuePair<string, object?>(RunOutcomeTelemetry.RunTypeTag, runTypeTag),
                    new KeyValuePair<string, object?>(PhaseTag, phase),
                    new KeyValuePair<string, object?>(ProviderTag, provider),
                    new KeyValuePair<string, object?>(ModelTag, model));
            }

            if (usage.SessionCount > 0)
            {
                PipelineTelemetry.RunAgentSessions.Add(usage.SessionCount,
                    new KeyValuePair<string, object?>(RunOutcomeTelemetry.RunTypeTag, runTypeTag),
                    new KeyValuePair<string, object?>(PhaseTag, phase),
                    new KeyValuePair<string, object?>(ProviderTag, provider),
                    new KeyValuePair<string, object?>(ModelTag, model));
            }

            if (usage.AgentTimeSeconds > 0)
            {
                PipelineTelemetry.RunAgentTime.Add(usage.AgentTimeSeconds,
                    new KeyValuePair<string, object?>(RunOutcomeTelemetry.RunTypeTag, runTypeTag),
                    new KeyValuePair<string, object?>(PhaseTag, phase),
                    new KeyValuePair<string, object?>(ProviderTag, provider),
                    new KeyValuePair<string, object?>(ModelTag, model));
            }
        }
    }

    /// <summary>
    /// Records the phase-less usage detail counters for one phase of the breakdown.
    /// Zero values are skipped.
    /// </summary>
    private static void RecordUsageDetailMetrics(string runTypeTag, string provider, PhaseUsagePayload usage)
    {
        var runTypeTagPair = new KeyValuePair<string, object?>(RunOutcomeTelemetry.RunTypeTag, runTypeTag);
        var providerTagPair = new KeyValuePair<string, object?>(ProviderTag, provider);

        (string Type, long Count)[] tokenCounts =
        [
            (PipelineTelemetry.TokenTypes.Input, usage.InputTokens),
            (PipelineTelemetry.TokenTypes.Output, usage.OutputTokens),
            (PipelineTelemetry.TokenTypes.Reasoning, usage.ReasoningTokens),
            (PipelineTelemetry.TokenTypes.CacheRead, usage.CacheReadTokens),
            (PipelineTelemetry.TokenTypes.CacheWrite, usage.CacheWriteTokens)
        ];
        foreach (var (type, count) in tokenCounts)
        {
            if (count > 0)
                PipelineTelemetry.RunTokenUsage.Add(count, runTypeTagPair, providerTagPair,
                    new KeyValuePair<string, object?>("token_type", type));
        }

        if (usage.Turns > 0)
            PipelineTelemetry.RunAgentTurns.Add(usage.Turns, runTypeTagPair, providerTagPair);

        if (usage.WebSearchRequests > 0)
            PipelineTelemetry.RunWebSearchRequests.Add(usage.WebSearchRequests, runTypeTagPair, providerTagPair);

        if (usage.Cost is { } cost && cost > 0)
        {
            PipelineTelemetry.RunBillingCostUsd.Add((double)cost, runTypeTagPair, providerTagPair,
                new KeyValuePair<string, object?>("billing", PipelineTelemetry.NormalizeBillingMode(usage.BillingMode)));
        }
    }

    /// <summary>
    /// Records <c>pipeline.run.context_peak_tokens</c> for one phase, and
    /// <c>pipeline.run.context_peak_utilization</c> when the context window is known.
    /// Tagged by phase and provider only, to keep the histograms' series count small.
    /// </summary>
    private static void RecordContextMetrics(string phase, string provider, PhaseUsagePayload usage)
    {
        if (usage.PeakContextTokens is not ({ } peak and > 0))
            return;

        KeyValuePair<string, object?>[] tags = [new(PhaseTag, phase), new(ProviderTag, provider)];
        PipelineTelemetry.RunContextPeakTokens.Record(peak, tags);

        if (usage.ContextWindowTokens is { } window and > 0)
            PipelineTelemetry.RunContextPeakUtilization.Record(Math.Clamp((double)peak / window, 0d, 1d), tags);
    }

    /// <summary>
    /// Records <c>pipeline.run.rate_limit_events</c> and <c>pipeline.run.rate_limit_utilization</c>
    /// for the latest rate-limit reading per window the agent saw during the run.
    /// </summary>
    private static void RecordRateLimitMetrics(IReadOnlyList<AgentRateLimitObservation> rateLimits)
    {
        foreach (var observation in rateLimits)
        {
            KeyValuePair<string, object?>[] tags =
            [
                new(ProviderTag, PipelineTelemetry.NormalizeRunProvider(observation.Provider)),
                new("window", PipelineTelemetry.RateLimitTags.NormalizeWindow(observation.Window)),
                new("status", PipelineTelemetry.RateLimitTags.NormalizeStatus(observation.Status))
            ];

            PipelineTelemetry.RunRateLimitEvents.Add(1, tags);

            if (observation.Utilization is { } utilization)
                PipelineTelemetry.RunRateLimitUtilization.Record(Math.Clamp(utilization, 0d, 1d), tags);
        }
    }

    /// <summary>
    /// Deserializes the completion payload from the request result and resolves the failure reason.
    /// </summary>
    private static (JobCompletionPayload? Payload, FailureReason? FailureReason)
        ResolvePayloadAndFailureReason(WorkItemStatusRequest request)
    {
        // Prefer the typed FailureCategory from the payload; fall back to the string field.
        // NOTE: [WARNING] PipelineJsonOptions.Default is strict (PascalCase, case-sensitive). If agents
        // serialize JobCompletionPayload in camelCase, the deserialization will silently produce a null
        // payload — all payload-derived signals (PullRequestUrl, IsDraftPr, AnalysisRecommendation,
        // FailureCategory) will be lost and outcome derivation falls back to status-based heuristics
        // (e.g. 'succeeded' instead of 'pr_created'). The previous call site used PipelineJsonOptions.Lenient
        // (case-insensitive) to handle camelCase. Switch to PipelineJsonOptions.Lenient here unless it
        // has been confirmed that all agents exclusively use PascalCase serialization.
        JobCompletionPayload? payload = null;
        if (request.Result is not null)
        {
            try
            {
                payload = JsonSerializer.Deserialize<JobCompletionPayload>(
                    request.Result, PipelineJsonOptions.Default);
            }
            catch (JsonException)
            {
                // NOTE: [WARNING] JsonException is thrown when the JSON is syntactically invalid OR
                // when a required property (e.g. FinalStep, which is [required] on JobCompletionPayload)
                // is missing. A valid Result payload that omits FinalStep will reach this catch and be
                // discarded entirely, causing DeriveOutcome to fall back to status-based derivation and
                // potentially produce the wrong outcome (e.g. 'succeeded' instead of 'pr_created').
                // Fix: use relaxed deserialization (remove [required] from FinalStep for telemetry,
                // or deserialize with JsonIgnoreCondition.WhenWritingDefault) so partially-populated
                // payloads still contribute their non-null fields to outcome derivation.
                // Malformed payload — treat as absent; fall through to status-based derivation.
            }
        }

        // Build typed failureReason from FailureCategory (payload) first, then string field.
        // Apply an IsDefined guard on the payload path to reject out-of-range numeric values
        // (e.g. {"FailureCategory": 99}) that JsonSerializer would otherwise deserialize to an
        // undefined enum instance, producing a non-snake-case numeric failure_reason tag.
        FailureReason? failureReason = payload?.FailureCategory;
        if (failureReason.HasValue && !Enum.IsDefined<FailureReason>(failureReason.Value))
            failureReason = null;
        if (!failureReason.HasValue
            && Enum.TryParse<FailureReason>(request.FailureReason, ignoreCase: true, out var parsedReason)
            && Enum.IsDefined<FailureReason>(parsedReason))
        {
            failureReason = parsedReason;
        }

        return (payload, failureReason);
    }

    /// <summary>
    /// Tries to deserialize <paramref name="resultJson"/> as a <see cref="JobCompletionPayload"/>
    /// and returns the <c>FinalLabel</c> field if and only if it is
    /// <see cref="AgentLabels.NeedsRefinement"/>. Returns <c>null</c> in all other cases:
    /// absent or malformed payload, or any other label value.
    /// </summary>
    /// <remarks>
    /// Only <see cref="AgentLabels.NeedsRefinement"/> is a valid override label on the HTTP
    /// <c>Failed</c> path. All other values fall back to the <c>agent:state:error</c> default that
    /// <see cref="IRunLifecycleManager.FailRunWithLabelAsync"/> applies when
    /// <c>resolvedFinalLabel</c> is null.
    /// </remarks>
    private string? ResolveAllowedFinalLabelFromPayload(string? resultJson, Guid workItemId)
    {
        if (string.IsNullOrEmpty(resultJson))
            return null;

        try
        {
            var payload = JsonSerializer.Deserialize<JobCompletionPayload>(
                resultJson, PipelineJsonOptions.Default);
            var finalLabel = payload?.FinalLabel;

            if (finalLabel is null)
                return null;

            if (finalLabel == AgentLabels.NeedsRefinement)
                return AgentLabels.NeedsRefinement;

            // Non-null but not in the allowlist — log at Information so operators can diagnose
            // unexpected values without flooding the warning channel. The value comes from the
            // agent-controlled HTTP payload, so escape CR/LF before logging it.
            if (_logger.IsEnabled(LogLevel.Information))
                _logger.LogInformation(
                    "Ignoring FinalLabel {FinalLabel} from the Failed payload of WorkItem {WorkItemId}: only agent:state:needs-refinement is accepted. Falling back to agent:state:error label.",
                    LogSanitizer.SanitizeForLog(finalLabel),
                    workItemId);
            return null;
        }
        catch (JsonException ex)
        {
            // NOTE: [WARNING] System.Text.Json's JsonException.Message routinely embeds a snippet of
            // the offending input (e.g. "'n' is an invalid start of a value. Path: $ | ..."). Passing
            // `ex` as the first arg to LogWarning causes structured-log sinks (Serilog, OpenTelemetry)
            // to render ex.Message in the log record, which may expose a fragment of the raw payload.
            // The acceptance criterion (no raw JSON body in logs) is satisfied at the template-args
            // level, but if strict zero-payload-leakage is required, consider replacing `ex` with
            // only `ex.GetType().Name` as a named structured arg and omitting the exception object
            // entirely, or stripping it from the LogWarning call.
            _logger.LogWarning(ex,
                "Malformed agent Result payload for WorkItem {WorkItemId}. Falling back to agent:state:error label.",
                workItemId);
            return null;
        }
    }

    /// <summary>
    /// Parses a failure reason string into a typed <see cref="FailureReason"/> enum value.
    /// Returns null when the value is null, empty, or does not correspond to a defined member.
    /// </summary>
    internal static FailureReason? ParseFailureReason(string? value)
    {
        if (value is null) return null;
        if (Enum.TryParse<FailureReason>(value, ignoreCase: true, out var parsed)
            && Enum.IsDefined<FailureReason>(parsed))
            return parsed;
        return null;
    }

    /// <summary>
    /// Caps a pod log tail to the last 100 lines, truncates each line to 1000 characters,
    /// and redacts common secret patterns. Returns null for null or empty input.
    /// </summary>
    internal static IReadOnlyList<string>? SanitizePodLogTail(IReadOnlyList<string>? lines)
    {
        if (lines is null or { Count: 0 }) return null;

        var tail = lines.Count > 100 ? lines.Skip(lines.Count - 100).ToList() : lines;
        var result = new List<string>(tail.Count);
        foreach (var raw in tail)
        {
            var line = raw.Length > 1000 ? raw[..1000] : raw;
            // A line whose redaction timed out is dropped rather than kept unredacted.
            if (SecretPatternRedactor.TryRedact(line) is { } redacted)
                result.Add(redacted);
        }
        return result.Count > 0 ? result : null;
    }
}
