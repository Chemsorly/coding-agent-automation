using CodingAgent.Contracts.Services;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Orchestration.Health;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using ILogger = Serilog.ILogger;

namespace CodingAgent.AgentGateway;

/// <summary>
/// Facade for consolidation-related hub operations: model fetch result handling
/// and consolidation job completion processing.
///
/// Extracts the consolidation cluster from <see cref="AgentHub"/> so that
/// <see cref="AgentHubDependencies"/> shrinks from 13 to 10 members and the
/// two consolidation-only services (<see cref="ModelFetchService"/>,
/// <see cref="ConsolidationBadgeService"/>)
/// are no longer injected directly into the hub.
///
/// T10 (arch-audit 2026-08-22).
/// </summary>
public interface IHubConsolidationOperations
{
    /// <summary>
    /// Completes a pending model fetch request by delivering the response
    /// to the waiting <see cref="ModelFetchService"/> continuation.
    /// When Redis is configured and this replica is not the one waiting for the request,
    /// the result is stored in Redis for the waiting replica to poll.
    /// </summary>
    /// <param name="response">The agent's result.</param>
    /// <param name="callerAgentId">
    /// Spec 058 DD6: the reporting agent's authenticated id; only the agent the request was sent to completes it.
    /// </param>
    Task CompleteModelFetchRequestAsync(FetchModelsResponse response, string? callerAgentId);

    /// <summary>
    /// Handles consolidation job completion: updates run status, increments badge
    /// count, writes pipeline run history via
    /// <see cref="IRunLifecycleManager"/>, and notifies change listeners.
    /// Returns a debug info string for E2E test observability.
    /// </summary>
    Task<string> HandleConsolidationCompleteAsync(
        ConsolidationJobResult result,
        AgentEntry? agent,
        CancellationToken ct = default);
}

/// <summary>
/// Default implementation of <see cref="IHubConsolidationOperations"/>.
/// </summary>
internal sealed class HubConsolidationOperations : IHubConsolidationOperations
{
    private readonly ModelFetchService _modelFetchService;
    private readonly ConsolidationBadgeService _badgeService;
    private readonly IChangeNotifier _changeNotifier;
    private readonly IRunLifecycleManager _lifecycleManager;
    private readonly IOrchestratorRunService _runService;
    private readonly ILogger _logger;
    private readonly IProviderFailureHandler? _providerFailures;

    public HubConsolidationOperations(
        ModelFetchService modelFetchService,
        ConsolidationBadgeService badgeService,
        IChangeNotifier changeNotifier,
        IRunLifecycleManager lifecycleManager,
        IOrchestratorRunService runService,
        ILogger logger,
        IProviderFailureHandler? providerFailures = null)
    {
        _providerFailures = providerFailures;
        ArgumentNullException.ThrowIfNull(modelFetchService);
        ArgumentNullException.ThrowIfNull(badgeService);
        ArgumentNullException.ThrowIfNull(changeNotifier);
        ArgumentNullException.ThrowIfNull(lifecycleManager);
        ArgumentNullException.ThrowIfNull(runService);
        ArgumentNullException.ThrowIfNull(logger);

        _modelFetchService = modelFetchService;
        _badgeService = badgeService;
        _changeNotifier = changeNotifier;
        _lifecycleManager = lifecycleManager;
        _runService = runService;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task CompleteModelFetchRequestAsync(FetchModelsResponse response, string? callerAgentId)
    {
        ArgumentNullException.ThrowIfNull(response);
        await _modelFetchService.CompleteRequestAsync(response, callerAgentId);
    }

    /// <inheritdoc />
    public async Task<string> HandleConsolidationCompleteAsync(
        ConsolidationJobResult result,
        AgentEntry? agent,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        // result.JobId has already been validated by the hub: the caller must be a registered
        // agent with an active consolidation job whose JobId matches result.JobId.
        var sanitizedJobId = LogSanitizer.SanitizeForLog(result.JobId);
        var debugInfo = BuildDebugInfo(agent);
        _logger.Debug("HubConsolidationOperations.HandleConsolidationComplete ENTRY: {DebugInfo}", debugInfo);

        // Transition agent to Idle BEFORE slow I/O operations
        if (agent is not null)
        {
            agent.ActiveJobId = null;
            // Note: The distributed write (_facade.UpdateAgentFieldAsync) is performed by the
            // calling hub method (AgentHub.Consolidation.cs) before delegating here.
            // The facade's TransitionStatus is called by the Hub before delegating here.
        }

        _changeNotifier.NotifyChange();

        // Route through RunLifecycleManager to write pipeline run history and transition WorkItem.
        // RunLifecycleManager.CompleteRunAsync/FailRunAsync will internally call RemoveRun (which is
        // a no-op if the ghost run is not in memory) and AddRunToHistoryAsync.
        // RunLifecycleManager already skips the label swap for consolidation runs via the
        // run.IsConsolidation() guard in CompleteRunAsync.
        try
        {
            var runId = new RunId(result.JobId);
            ApplyResultToInMemoryRun(result, runId);
            await RouteLifecycleAsync(result, agent, runId, ct);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to route consolidation run {JobId} through RunLifecycleManager (non-fatal)", result.JobId);
        }

        IncrementCreatedIssueBadge(result, sanitizedJobId);

        return debugInfo;
    }

    private static string BuildDebugInfo(AgentEntry? agent) =>
        $"agentFound={agent is not null}, agentId={agent?.AgentId ?? "NULL"}, activeJobId={agent?.ActiveJobId ?? "NULL"}";

    /// <summary>
    /// Copies the result onto the in-memory run before <see cref="IRunLifecycleManager"/> claims it,
    /// so the summary, token usage, scan/brain outcomes and refusals survive serialisation into history.
    /// </summary>
    private void ApplyResultToInMemoryRun(ConsolidationJobResult result, RunId runId)
    {
        // Fix [CRITICAL]: Set ConsolidationResultSummary on the in-memory PipelineRun BEFORE
        // RunLifecycleManager.RemoveRun claims it. RemoveRun is called inside CompleteRunAsync /
        // FailRunAsync; after RemoveRun the run instance still exists but is no longer in the
        // store — AddRunToHistoryAsync is called on the same instance immediately after, so the
        // summary written here is serialised into PipelineRunSummary.ConsolidationResultSummary
        // and persisted. Without this step the field is null and the history row renders "—".
        // (review-findings-correctness.md CRITICAL:L299, L412)
        var inMemoryRun = _runService.GetRun(runId);
        if (inMemoryRun is null)
        {
            _logger.Debug(
                "HubConsolidationOperations: in-memory run {JobId} not found — ConsolidationResultSummary not set (run may have been removed by another path)",
                result.JobId);
            return;
        }

        ApplySummaryAndUsage(inMemoryRun, result);
        ApplyBrainOutcome(inMemoryRun, result);
        RecordBrainRefusal(result);

        // Write the change back: with Redis, GetRun returns a copy, and RemoveRun inside
        // CompleteRunAsync/FailRunAsync reads the stored run again.
        _runService.ReplaceRun(inMemoryRun);
    }

    private static void ApplySummaryAndUsage(PipelineRun run, ConsolidationJobResult result)
    {
        if (result.Success)
            run.ConsolidationResultSummary = result.Summary;
        else
            // Map the error message to ConsolidationResultSummary so it surfaces in the
            // history row's Summary column. FailureReason is also set by FailRunCoreAsync,
            // but that field is not rendered in the Consolidation history row markup.
            run.ConsolidationResultSummary = result.ErrorMessage;

        if (result.TotalTokens > 0)
        {
            run.TotalTokens = result.TotalTokens;
            run.TotalCost = result.TotalCost;
            run.CacheReadTokens = result.CacheReadTokens;
            run.CacheWriteTokens = result.CacheWriteTokens;
        }
        if (result.ScanOutcome is not null)
            run.RefactoringScanOutcome = result.ScanOutcome;
    }

    private void ApplyBrainOutcome(PipelineRun run, ConsolidationJobResult result)
    {
        if (result.BrainOutcome is not { } rawOutcome) return;

        var capped = BrainReviewSummaryParser.Cap(rawOutcome);
        if (capped.LinesTruncated && !rawOutcome.LinesTruncated)
            _logger.Warning(
                "Brain review outcome for run {RunId} over {MaxBytes} bytes; lines truncated",
                result.JobId, BrainLayout.MaxReviewSummaryBytes);
        run.BrainConsolidationOutcome = capped with
        {
            PushedCommitUrl = AgentLinkSanitizer.HttpsOrNull(capped.PushedCommitUrl)
        };
        run.BrainUpdatesPushed = true;

        RecordBrainReviewLines(rawOutcome.Lines);

        _logger.Information(
            "Brain review recorded for run {RunId}: {Promoted} promoted, {Appended} appended, {Retired} retired, {MissedAgain} missed again",
            result.JobId, rawOutcome.Promoted, rawOutcome.Appended, rawOutcome.Retired, rawOutcome.MissedAgain);
    }

    private static void RecordBrainReviewLines(IReadOnlyList<BrainReviewLine> lines)
    {
        // Record BrainReviewLines once per line (action + scope tags, T18)
        foreach (var line in lines)
        {
            var scope = line.Scope switch
            {
                "repository" or "technology" or "general" => line.Scope,
                _ => "other"
            };
            PipelineTelemetry.BrainReviewLines.Add(1,
                new KeyValuePair<string, object?>("action", line.Action),
                new KeyValuePair<string, object?>("scope", scope));
        }
    }

    private void RecordBrainRefusal(ConsolidationJobResult result)
    {
        // Record refusal independently of whether BrainOutcome was set (T18: known reason only)
        if (result.Success || result.BrainReviewRefusalReason is not { } reason) return;

        var tag = BrainReviewRefusalReasons.All.Contains(reason) ? reason : "other";
        PipelineTelemetry.BrainReviewRefusals.Add(1,
            new KeyValuePair<string, object?>("reason", tag));
        _logger.Warning("Brain review refused for run {RunId}: {ValidationReason}",
            result.JobId, reason);
    }

    private async Task RouteLifecycleAsync(
        ConsolidationJobResult result, AgentEntry? agent, RunId runId, CancellationToken ct)
    {
        // Spec 056 DD11: a provider failure ends the run, pauses the credential and queues the work again;
        // it never falls through to FailRunAsync (a lost race does nothing more).
        if (!result.Success && result.ProviderFailure is { } providerFailure && _providerFailures is not null
            && agent is not null && Guid.TryParse(result.JobId, out var workItemId))
        {
            await _providerFailures.HandleAsync(workItemId, agent.AgentId.Value, providerFailure, ct);
        }
        else if (result.Success)
        {
            await _lifecycleManager.CompleteRunAsync(runId, WorkItemStatus.Succeeded, ct: ct);
            _logger.Information("Consolidation run {JobId} CompleteRunAsync completed", result.JobId);
        }
        else
        {
            var errorMsg = result.ErrorMessage ?? "Consolidation run failed";
            await _lifecycleManager.FailRunAsync(runId, errorMsg, ct: ct);
            _logger.Information("Consolidation run {JobId} FailRunAsync completed", result.JobId);
        }
    }

    private void IncrementCreatedIssueBadge(ConsolidationJobResult result, string sanitizedJobId)
    {
        if (result.CreatedIssues is not { Count: > 0 }) return;

        _badgeService.IncrementBy(result.CreatedIssues.Count);
        _logger.Information("Refactoring consolidation job {JobId} created {Count} issue(s)",
            sanitizedJobId, result.CreatedIssues.Count);
    }
}
