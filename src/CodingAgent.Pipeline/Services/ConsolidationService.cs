using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using Serilog;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Manages consolidation loop execution: triggering runs.
/// </summary>
public sealed class ConsolidationService : IConsolidationService
{
    private const string GlobalScopeName = "Global";

    private readonly ILogger _logger;
    private readonly PipelineConfiguration _config;
    private readonly ConsolidationTemplateResolver _templateResolver;
    private readonly IWorkDistributor? _workDistributor;
    private readonly IPipelineConfigStore? _pipelineConfigStore;
    private readonly IProviderConfigStore? _providerConfigStore;

    /// <inheritdoc />
    public event Action? OnChange;

    public ConsolidationService(
        ConsolidationServiceDependencies deps)
    {
        ArgumentNullException.ThrowIfNull(deps);
        ArgumentNullException.ThrowIfNull(deps.Logger);
        ArgumentNullException.ThrowIfNull(deps.Config);
        ArgumentNullException.ThrowIfNull(deps.ProjectStore);

        _logger = deps.Logger;
        _config = deps.Config;
        _templateResolver = new ConsolidationTemplateResolver(deps.ProjectStore);
        _workDistributor = deps.WorkDistributor;
        _pipelineConfigStore = deps.PipelineConfigStore;
        _providerConfigStore = deps.ProviderConfigStore;
    }

    /// <inheritdoc />
    public Task<ConsolidationTriggerResult?> TriggerAsync(
        ConsolidationRunType type,
        TemplateId? templateId,
        CancellationToken ct,
        bool autoDispatch = false,
        RefactoringScanFocus focus = RefactoringScanFocus.All) =>
        TriggerCoreAsync(type, templateId, autoDispatch, focus, ConsolidationConstants.InitiatedBy, ct);

    /// <inheritdoc />
    public Task<ConsolidationTriggerResult?> TriggerAutomaticAsync(
        ConsolidationRunType type,
        TemplateId? templateId,
        CancellationToken ct) =>
        TriggerCoreAsync(type, templateId, autoDispatch: false, RefactoringScanFocus.All,
            InitiatedByConstants.ConsolidationAuto, ct);

    private async Task<ConsolidationTriggerResult?> TriggerCoreAsync(
        ConsolidationRunType type,
        TemplateId? templateId,
        bool autoDispatch,
        RefactoringScanFocus focus,
        string initiatedBy,
        CancellationToken ct)
    {
        var scope = await ResolveConsolidationScopeAsync(type, templateId, ct);
        if (scope is null)
            return null;

        // Guard: WorkDistributor required.
        if (_workDistributor is null)
        {
            // Should never happen in production (AddConsolidationServices always injects it).
            // In tests that don't provide a distributor, this surfaces a clear diagnostic.
            _logger.Error(
                "ConsolidationService: IWorkDistributor is not configured — cannot dispatch run for {Type}/{TemplateId}",
                type, scope.TemplateIdValue ?? GlobalScopeName);
            throw new InvalidOperationException(
                "ConsolidationService requires IWorkDistributor to be injected via ConsolidationServiceDependencies. " +
                "Ensure AddConsolidationServices passes WorkDistributor.");
        }

        var runId = Guid.NewGuid().ToString();
        // Taken before DistributeAsync: the API call behind it can take seconds under load (issue #3209).
        var startedAtUtc = DateTimeOffset.UtcNow;
        var traceContext = PipelineTelemetry.CaptureTraceContext("TriggerConsolidation");

        var request = BuildConsolidationDistributionRequest(traceContext, type, scope, autoDispatch, focus,
            initiatedBy);

        var result = await TryDistributeAsync(_workDistributor, request, type, scope.TemplateIdValue, ct);
        if (result is null)
            return null;

        // Detect duplicate rejection from the API layer.
        // KubernetesWorkDistributor maps a 409 Conflict from POST /api/work-items to
        // DistributionResult(Success: true, WorkItemId: null, Queued: true, AlreadyExists: true).
        // This happens when the partial unique index on (IssueIdentifier, IssueProviderConfigId)
        // rejects a duplicate insert because a live WorkItem already exists for this consolidation type.
        if (result.AlreadyExists)
        {
            _logger.Warning(
                "ConsolidationService: duplicate rejected for {Type}/{TemplateId} — " +
                "a live WorkItem already exists (API returned 409).",
                type, scope.TemplateIdValue ?? GlobalScopeName);
            return null;
        }

        var triggerResult = new ConsolidationTriggerResult(
            RunId: runId,
            Type: type,
            TemplateId: scope.TemplateIdValue,
            TemplateName: scope.TemplateName,
            ProjectId: scope.ProjectId,
            ProjectName: scope.ProjectName,
            StartedAtUtc: startedAtUtc,
            WorkItemId: result.WorkItemId);

        _logger.Information("Consolidation run {RunId} created: {Type} for {TemplateName} (WorkItem {WorkItemId} created as Pending)",
            runId, type, scope.TemplateName, result.WorkItemId);
        OnChange?.Invoke();
        return triggerResult;
    }

    /// <summary>
    /// Resolves all template, project, configuration, and provider-ID context needed to trigger a
    /// consolidation run. Returns null (after logging) when the run is rejected — either because
    /// the template was not found or because the brain is read-only for brain consolidation.
    /// </summary>
    private async Task<ConsolidationScope?> ResolveConsolidationScopeAsync(
        ConsolidationRunType type,
        TemplateId? templateId,
        CancellationToken ct)
    {
        var templateIdValue = templateId?.Value;

        PipelineJobTemplate? template = null;
        PipelineProject? project = null;

        if (templateId is not null)
        {
            (template, project) = await _templateResolver.ResolveTemplateAndProjectAsync(templateIdValue!, ct);
            if (template is null)
            {
                _logger.Warning("Consolidation run rejected: template {TemplateId} not found", templateIdValue);
                return null;
            }
        }

        var templateName = template?.Name ?? GlobalScopeName;
        var projectName = project?.Name;
        var projectId = project?.Id;

        // Resolve repoProviderId and brainProviderId for the JobDistributionRequest payload.
        // AgentTokenRefreshService reads RepoProviderConfigId directly from WorkItems.Payload
        // (JSONB) and will fail with HubException if it is empty for template-scoped runs.
        var repoProviderId = template?.RepoProviderId ?? "";
        var brainProviderId = template?.BrainProviderId;

        // The configuration the job runs with: the live global settings with the project's overrides,
        // as the agent resolves them at claim time. The bootstrap _config is only a fallback for hosts
        // without a configuration store (tests); it never reflects saved settings.
        var globalConfig = _pipelineConfigStore is not null
            ? await _pipelineConfigStore.LoadPipelineConfigAsync(ct)
            : _config;
        var sharedBrain = type == ConsolidationRunType.BrainConsolidation && !string.IsNullOrEmpty(brainProviderId)
            ? await SharedBrainNameAsync(brainProviderId, projectId, ct)
            : null;

        // Brain consolidation writes to the brain, so it does not run from a template whose brain is read-only. A shared
        // brain's review runs with the global settings, so a project cannot lift the global lock for it.
        if (type == ConsolidationRunType.BrainConsolidation && template is not null
            && (ConsolidationTemplateFilter.IsBrainReadOnly(template, project, globalConfig) || (sharedBrain is not null && globalConfig.BrainReadOnly)))
        {
            _logger.Warning(
                "Consolidation run rejected: the brain of template {TemplateName} is read-only, so brain consolidation does not run from it",
                templateName);
            return null;
        }

        if (sharedBrain is not null)
            return SharedBrainScope(sharedBrain, repoProviderId, brainProviderId!, globalConfig);

        return new ConsolidationScope(
            TemplateIdValue: templateIdValue,
            TemplateName: templateName,
            ProjectId: projectId,
            ProjectName: projectName,
            RepoProviderId: repoProviderId,
            BrainProviderId: brainProviderId,
            RunName: template?.Name,
            Config: PipelineConfigurationResolver.ApplyProjectOverrides(globalConfig, project));
    }

    /// <summary>The name of a brain that <paramref name="projectId"/> does not own (its ID when the connection is missing), else null.</summary>
    private async Task<string?> SharedBrainNameAsync(string brainProviderId, string? projectId, CancellationToken ct)
    {
        var brain = _providerConfigStore is null
            ? null
            : await _providerConfigStore.GetProviderConfigByIdAsync(brainProviderId, ProviderKind.Repository, ct);
        return ConnectionUseRules.IsOwnedBy(brain, projectId) ? null : brain?.DisplayName ?? brainProviderId;
    }

    /// <summary>
    /// Spec 062 DD8: the review of a brain that several teams can use belongs to no project and no template. Every project
    /// admin can select a global brain, so a review with the settings of the project it happens to start from would run
    /// their tools, secrets and time limit. Without project and template, everything that follows uses the global ones.
    /// The repository stays: a token refresh refuses an empty one.
    /// </summary>
    private static ConsolidationScope SharedBrainScope(
        string brainName, string repoProviderId, string brainProviderId, PipelineConfiguration globalConfig) => new(
            TemplateIdValue: null,
            TemplateName: brainName,
            ProjectId: null,
            ProjectName: null,
            RepoProviderId: repoProviderId,
            BrainProviderId: brainProviderId,
            RunName: brainName,
            Config: globalConfig);

    /// <summary>
    /// Builds a <see cref="JobDistributionRequest"/> from the resolved consolidation scope and
    /// the trace context captured in <see cref="TriggerAsync"/> before dispatch.
    /// </summary>
    private static JobDistributionRequest BuildConsolidationDistributionRequest(
        Dictionary<string, string>? traceContext,
        ConsolidationRunType type,
        ConsolidationScope scope,
        bool autoDispatch,
        RefactoringScanFocus focus,
        string initiatedBy)
    {
        // IssueIdentifier format: "{type}:{scope}" (issue #3027). The scope is what the run works on:
        // the brain for brain consolidation, the template (and so its repository) for a refactoring scan.
        // Many templates can share one brain, and two consolidations of
        // one brain would race to push to it, so templates that share a brain share the key.
        // This deterministic format feeds the partial unique index on
        // (IssueIdentifier, IssueProviderConfigId) for non-terminal statuses in
        // PipelineDbContext.OnModelCreating, providing cross-replica dedup.
        var issueIdentifier = ScopeKey(type, scope.BrainProviderId, scope.TemplateIdValue);

        return new JobDistributionRequest
        {
            IssueIdentifier = issueIdentifier,
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = scope.RepoProviderId,
            BrainProviderConfigId = scope.BrainProviderId,
            InitiatedBy = initiatedBy,
            TaskType = WorkItemTaskType.Consolidation,
            TimeoutSeconds = (int)scope.Config.AgentTimeout.TotalSeconds,
            ConsolidationRunType = type,
            ConsolidationTemplateId = scope.TemplateIdValue,
            ConsolidationTemplateName = scope.RunName,
            AutoDispatch = autoDispatch,
            RefactoringFocus = focus,
            ProjectId = !string.IsNullOrEmpty(scope.ProjectId) && Guid.TryParse(scope.ProjectId, out var pid)
                ? pid
                : (Guid?)null,
            ProjectName = scope.ProjectName,
            // TraceContext captured before dispatch so the resulting WorkItem inherits
            // the originating trace even when dispatched through the API asynchronously.
            TraceContext = traceContext
        };
    }

    /// <summary>
    /// Resolves the scope part of the run's IssueIdentifier: the brain for brain consolidation,
    /// otherwise the template, or "global" when the run is not template-scoped.
    /// </summary>
    private static string ResolveRunScope(ConsolidationRunType type, string? brainProviderId, string? templateIdValue)
    {
        return type == ConsolidationRunType.BrainConsolidation && !string.IsNullOrEmpty(brainProviderId)
            ? brainProviderId
            : templateIdValue ?? "global";
    }

    /// <summary>
    /// Returns the <c>IssueIdentifier</c> key for a consolidation run: <c>"{type}:{scope}"</c>.
    /// Accessible statically so callers outside <see cref="TriggerAsync"/> (e.g. staleness counters)
    /// can build the same key without triggering a dispatch.
    /// </summary>
    public static string ScopeKey(ConsolidationRunType type, string? brainProviderId, string? templateId) =>
        $"{type}:{ResolveRunScope(type, brainProviderId, templateId)}";

    /// <summary>
    /// Submits <paramref name="request"/> to the work distributor. Returns null (after logging) when
    /// the call throws or the distributor reports a transient failure.
    /// </summary>
    private async Task<DistributionResult?> TryDistributeAsync(
        IWorkDistributor workDistributor,
        JobDistributionRequest request,
        ConsolidationRunType type,
        string? templateIdValue,
        CancellationToken ct)
    {
        DistributionResult result;
        try
        {
            result = await workDistributor.DistributeAsync(request, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.Error(ex,
                "ConsolidationService: unexpected error calling DistributeAsync for {Type}/{TemplateId}",
                type, templateIdValue ?? GlobalScopeName);
            return null;
        }

        if (result.Success)
            return result;

        if (result.Refused)
        {
            _logger.Warning("ConsolidationService: {Type}/{TemplateId} was refused: {Error}",
                type, templateIdValue ?? GlobalScopeName, result.ErrorMessage);
            return null;
        }

        // The enqueue failed; the caller can trigger again.
        _logger.Warning(
            "ConsolidationService: transient dispatch failure for {Type}/{TemplateId}: {Error}. " +
            "Re-trigger to retry.",
            type, templateIdValue ?? GlobalScopeName, result.ErrorMessage);
        return null;
    }

    /// <summary>
    /// Carries the resolved template, project, configuration, and provider-ID context
    /// from <see cref="ResolveConsolidationScopeAsync"/> to the rest of
    /// <see cref="TriggerAsync"/>. <c>RunName</c> is what lists show: the template, or the brain of a shared brain's review.
    /// </summary>
    private sealed record ConsolidationScope(
        string? TemplateIdValue,
        string TemplateName,
        string? ProjectId,
        string? ProjectName,
        string RepoProviderId,
        string? BrainProviderId,
        string? RunName,
        PipelineConfiguration Config);
}
