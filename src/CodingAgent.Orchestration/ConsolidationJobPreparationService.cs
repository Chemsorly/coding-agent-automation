using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration;

/// <summary>
/// Shared consolidation job preparation: resolves provider configs from template,
/// vends scoped GitHub tokens, determines correct permission scope, and resolves
/// the pipeline configuration via <see cref="PipelineConfigurationResolver"/> so that
/// per-project overrides (AgentTimeout, *ReviewEnabled, etc.) are applied.
/// Used by both ConsolidationDispatchService (SignalR) and DispatchService (K8s).
/// </summary>
public sealed class ConsolidationJobPreparationService : IConsolidationJobPreparationService
{
    private readonly IProviderConfigStore _providerConfigStore;
    private readonly IProjectStore _projectStore;
    private readonly ITokenVendingService _tokenVending;
    private readonly IPipelineConfigStore _pipelineConfigStore;
    private readonly ILogger _logger;

    public ConsolidationJobPreparationService(
        IProviderConfigStore providerConfigStore,
        IProjectStore projectStore,
        ITokenVendingService tokenVending,
        ILogger logger,
        IPipelineConfigStore? pipelineConfigStore = null)
    {
        ArgumentNullException.ThrowIfNull(providerConfigStore);
        ArgumentNullException.ThrowIfNull(projectStore);
        ArgumentNullException.ThrowIfNull(tokenVending);
        ArgumentNullException.ThrowIfNull(logger);

        _providerConfigStore = providerConfigStore;
        _projectStore = projectStore;
        _tokenVending = tokenVending;
        _logger = logger;
        _pipelineConfigStore = pipelineConfigStore
            ?? providerConfigStore as IPipelineConfigStore
            ?? throw new ArgumentException(
                $"{nameof(providerConfigStore)} must implement IPipelineConfigStore when {nameof(pipelineConfigStore)} is not provided",
                nameof(providerConfigStore));
    }

    /// <summary>
    /// Convenience constructor for DI when IConfigurationStore is available (implements all sub-interfaces).
    /// </summary>
    public ConsolidationJobPreparationService(
        IConfigurationStore configStore,
        IProjectStore projectStore,
        ITokenVendingService tokenVending,
        ILogger logger)
        : this((IProviderConfigStore)configStore, projectStore, tokenVending, logger, configStore)
    {
    }

    /// <inheritdoc />
    public async Task<ConsolidationJobPreparationResult> PrepareAsync(
        ConsolidationRunType type,
        TemplateId? templateId,
        QueuedConnections queued,
        ProviderConfig? agentConfig,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(queued);
        var rawConfigs = new List<ProviderConfig>();
        if (agentConfig is not null)
            rawConfigs.Add(agentConfig);
        else
            _logger.Warning("ConsolidationJobPreparationService: no agent config supplied; no agent provider config will be injected.");

        var repoProviderId = "";
        string? brainProviderId = null;
        if (templateId is not null)
        {
            var template = await ResolveTemplateAsync(templateId.Value, ct);
            // The brain may have been switched while the review waited; the review was allowed for the queued one.
            if (template is not null && type == ConsolidationRunType.BrainConsolidation && !string.IsNullOrEmpty(queued.BrainProviderId))
                template = template with { BrainProviderId = queued.BrainProviderId };
            if (template is not null)
                (repoProviderId, brainProviderId) = await ResolveTemplateProviderConfigsAsync(rawConfigs, template, type, ct);
        }
        else if (type == ConsolidationRunType.BrainConsolidation && !string.IsNullOrEmpty(queued.BrainProviderId))
        {
            // The review of a shared brain. The ID of the repository stays in the result, because the token refresh refuses an
            // empty one.
            (repoProviderId, brainProviderId) = (queued.RepoProviderId, queued.BrainProviderId);
            var brain = await _providerConfigStore.GetProviderConfigByIdAsync(brainProviderId, ProviderKind.Repository, ct);
            if (brain is not null)
                rawConfigs.Add(brain);
        }

        // Resolve the pipeline configuration BEFORE vending tokens so that BrainReadOnly is known
        // when we choose the token permission scope. ResolvePipelineConfigurationAsync only reads
        // the repo blacklist from the provider configs; vending (Token/TokenExpiresAt/PrivateKeyBase64)
        // does not affect that field, so passing raw configs is safe.
        var pipelineConfiguration = await ResolvePipelineConfigurationAsync(
            templateId, repoProviderId, rawConfigs, ct);

        // Vend tokens: pass the brain config as read-only when BrainReadOnly is true.
        IReadOnlySet<string>? readOnlyConfigIds = pipelineConfiguration.BrainReadOnly && !string.IsNullOrEmpty(brainProviderId)
            ? new HashSet<string>(StringComparer.Ordinal) { brainProviderId }
            : null;
        var vendedConfigs = await VendProviderConfigsAsync(rawConfigs, repoProviderId, type, ct, readOnlyConfigIds);

        return new ConsolidationJobPreparationResult
        {
            ProviderConfigs = vendedConfigs,
            RepoProviderConfigId = repoProviderId,
            BrainProviderConfigId = brainProviderId,
            PipelineConfiguration = pipelineConfiguration
        };
    }

    /// <summary>
    /// Resolves repo, brain, and issue provider configs from the template, appending to rawConfigs.
    /// Returns a tuple of (repoProviderId, brainProviderId).
    /// </summary>
    private async Task<(string repoProviderId, string? brainProviderId)> ResolveTemplateProviderConfigsAsync(
        List<ProviderConfig> rawConfigs,
        PipelineJobTemplate template,
        ConsolidationRunType type,
        CancellationToken ct)
    {
        var repoProviderId = "";
        string? brainProviderId = null;

        if (string.IsNullOrEmpty(template.RepoProviderId))
            return (repoProviderId, brainProviderId);

        repoProviderId = template.RepoProviderId;
        var repoConfigs = await _providerConfigStore.LoadProviderConfigsAsync(ProviderKind.Repository, ct);
        // A brain review works on the brain only, so it gets no connection to the repository, and no token. It reads what the
        // runs of several repositories wrote, and the repository may have moved to another project while it waited.
        var repoConfig = type == ConsolidationRunType.BrainConsolidation ? null : repoConfigs.TryGetProviderConfig(template.RepoProviderId);
        if (repoConfig is not null)
            rawConfigs.Add(RepositorySettings.WithTemplateSettings(repoConfig, template));

        // Add brain provider if configured
        if (!string.IsNullOrEmpty(template.BrainProviderId))
        {
            brainProviderId = template.BrainProviderId;
            var brainConfig = repoConfigs.TryGetProviderConfig(template.BrainProviderId);
            if (brainConfig is not null)
                rawConfigs.Add(brainConfig);
        }

        // Add issue provider for refactoring detection
        if (type == ConsolidationRunType.RefactoringDetection && !string.IsNullOrEmpty(template.IssueProviderId))
        {
            var issueConfig = await _providerConfigStore.GetProviderConfigByIdAsync(
                template.IssueProviderId, ProviderKind.Issue, ct);
            if (issueConfig is not null)
                rawConfigs.Add(issueConfig);
        }

        return (repoProviderId, brainProviderId);
    }

    /// <summary>
    /// Vends tokens with correct permission scope and returns the prepared configs. No consolidation pushes to the code
    /// repository: a refactoring scan clones it and creates issues with its token, a brain consolidation has no connection to
    /// it. The brain keeps its write token unless it is read-only.
    /// </summary>
    private async Task<IReadOnlyList<ProviderConfig>> VendProviderConfigsAsync(
        List<ProviderConfig> rawConfigs,
        string repoProviderId,
        ConsolidationRunType type,
        CancellationToken ct,
        IReadOnlySet<string>? readOnlyConfigIds = null)
    {
        if (rawConfigs.Count == 0)
            return rawConfigs.AsReadOnly();

        var repoScope = RepositoryTokenScopes.ForRun(PipelineRunType.Consolidation, type);
        return await _tokenVending.PrepareAgentConfigsAsync(
            rawConfigs, repoProviderId, repoScope, ct, readOnlyConfigIds);
    }

    /// <summary>
    /// Resolves the pipeline configuration for the consolidation job.
    /// When a template is available, applies the full resolution chain:
    /// global → project overrides → template overrides (via PipelineConfigurationResolver.ResolveAsync).
    /// When no template is available, returns the global config unchanged.
    /// </summary>
    private async Task<PipelineConfiguration> ResolvePipelineConfigurationAsync(
        TemplateId? templateId,
        string repoProviderId,
        IReadOnlyList<ProviderConfig> vendedConfigs,
        CancellationToken ct)
    {
        // No template context — return global config without project/template overrides.
        if (templateId is null)
            return await _pipelineConfigStore.LoadPipelineConfigAsync(ct);

        // Resolve owning project so per-project overrides (AgentTimeout, *ReviewEnabled, etc.) apply.
        // A template may belong to no project (uncommon); both ApplyProjectOverrides and ResolveAsync
        // accept a null project and return the config unchanged in that case.
        var projects = await _projectStore.LoadProjectsAsync(ct);
        var project = projects.FirstOrDefault(p => p.TemplateIds.Contains(templateId.Value.Value));

        if (string.IsNullOrEmpty(repoProviderId))
        {
            // Template has no repo provider. Template-level overrides (blacklist, brain read-only) need a
            // repoProviderId, but project overrides do not — apply those directly so per-project settings
            // are not silently dropped. ProviderConfigId rejects an empty value, so the full ResolveAsync
            // chain cannot run here.
            var globalConfig = await _pipelineConfigStore.LoadPipelineConfigAsync(ct);
            // TODO: ClampSubIssueCap is not applied here because it is private to PipelineConfigurationResolver
            // and ProviderConfigId rejects an empty string, preventing the full ResolveAsync chain from running.
            // A project-level override that sets MaxDecompositionSubIssues to 0 would bypass the clamp on this
            // code path. Fix by either exposing ClampSubIssueCap as an internal/public static method on
            // PipelineConfigurationResolver, or by constructing a dummy ProviderConfigId that allows ResolveAsync
            // to run when no real repo provider is configured.
            return PipelineConfigurationResolver.ApplyProjectOverrides(globalConfig, project);
        }

        return await PipelineConfigurationResolver.ResolveAsync(
            _pipelineConfigStore.LoadPipelineConfigAsync,
            _projectStore.LoadAllTemplatesAsync,
            project,
            (ProviderConfigId)repoProviderId,
            vendedConfigs,
            ct);
    }

    private async Task<PipelineJobTemplate?> ResolveTemplateAsync(TemplateId templateId, CancellationToken ct)
    {
        var templates = await _projectStore.LoadAllTemplatesAsync(ct);
        return templates.FirstOrDefault(t => t.Id == templateId.Value);
    }
}
