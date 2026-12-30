using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace CodingAgent.Agent;

/// <summary>
/// Routes work item execution to the appropriate executor based on <see cref="WorkItemTaskType"/>.
/// Implementation/Review/Decomposition → <see cref="LocalPipelineExecutor"/>.
/// Consolidation → <see cref="LocalConsolidationExecutor"/> (adapts result to <see cref="JobCompletionPayload"/>).
/// </summary>
public sealed class WorkItemExecutorRouter : IWorkItemExecutor
{
    private readonly IPipelineExecutor _pipelineExecutor;
    private readonly IConsolidationExecutor _consolidationExecutor;
    private readonly Serilog.ILogger _logger;

    public WorkItemExecutorRouter(
        IPipelineExecutor pipelineExecutor,
        IConsolidationExecutor consolidationExecutor,
        Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(pipelineExecutor);
        ArgumentNullException.ThrowIfNull(consolidationExecutor);
        ArgumentNullException.ThrowIfNull(logger);

        _pipelineExecutor = pipelineExecutor;
        _consolidationExecutor = consolidationExecutor;
        _logger = logger;
    }

    public async Task<JobCompletionPayload> ExecuteAsync(
        JobAssignmentMessage assignment,
        Func<HubConnection> connection,
        OutputBatcher outputBatcher,
        Action<PipelineStep?>? onStepChanged,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(assignment);
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(outputBatcher);

        if (assignment.TaskType == WorkItemTaskType.Consolidation)
        {
            return await ExecuteConsolidationAsync(assignment, connection, outputBatcher, onStepChanged, ct);
        }

        // Standard pipeline execution (Implementation, Review, Decomposition)
        return await _pipelineExecutor.ExecuteAsync(assignment, connection, outputBatcher, onStepChanged, ct);
    }

    private async Task<JobCompletionPayload> ExecuteConsolidationAsync(
        JobAssignmentMessage assignment,
        Func<HubConnection> connection,
        OutputBatcher outputBatcher,
        Action<PipelineStep?>? onStepChanged,
        CancellationToken ct)
    {
        _logger.Information("Routing work item {JobId} to consolidation executor (type={ConsolidationType})",
            assignment.JobId, assignment.ConsolidationRunType);

        // The same set a pipeline run gives its agent: the run hands it to each agent call and masks it in everything it reports.
        var repoConfig = assignment.ProviderConfigs.TryGetProviderConfig(assignment.RepoProviderConfigId);
        var (agentSecrets, _) = RunEnvironmentSetupStep.MergeSecrets(assignment.ProjectSecrets, repoConfig?.Secrets);

        // Build ConsolidationJobMessage from the unified assignment
        var consolidationJob = new ConsolidationJobMessage
        {
            JobId = assignment.JobId,
            Type = assignment.ConsolidationRunType ?? ConsolidationRunType.BrainConsolidation,
            TemplateId = assignment.ConsolidationTemplateId,
            ProviderConfigs = assignment.ProviderConfigs,
            PipelineConfiguration = assignment.PipelineConfiguration,
            LastSuccessfulRunUtc = assignment.ConsolidationLastSuccessfulRunUtc?.UtcDateTime,
            TraceContext = assignment.TraceContext,
            AutoDispatch = assignment.AutoDispatch,
            RefactoringFocus = assignment.RefactoringFocus,
            McpServers = assignment.McpServers,
            StackLabels = assignment.StackLabels,
            BrainGroup = assignment.BrainGroup,
            FallbackAgentConfig = assignment.FallbackAgentConfig,
            FallbackCredential = assignment.FallbackCredential,
            AgentSecrets = agentSecrets,
            ProjectSteeringContent = assignment.ProjectSteeringContent,
            RepoSteeringContent = assignment.RepoSteeringContent
        };

        // Execute and report via the consolidation-specific hub method
        var result = await _consolidationExecutor.ExecuteAsync(consolidationJob, connection, outputBatcher, onStepChanged, ct);

        // Note: LocalConsolidationExecutor already calls ReportConsolidationComplete internally.
        // Adapt ConsolidationJobResult → JobCompletionPayload for uniform return type.
        return AdaptResult(result);
    }

    private static JobCompletionPayload AdaptResult(ConsolidationJobResult result)
    {
        return new JobCompletionPayload
        {
            FinalStep = result.Success ? PipelineStep.Completed : PipelineStep.Failed,
            FailureReason = result.ErrorMessage,
            FailureCategory = result.FailureCategory,
            CompletedAt = DateTimeOffset.UtcNow,
            PhaseBreakdown = result.PhaseBreakdown,
            // Spec 056: the HTTP completion carries it too, so the API requeues even when the hub report failed.
            ProviderFailure = result.ProviderFailure
        };
    }
}
