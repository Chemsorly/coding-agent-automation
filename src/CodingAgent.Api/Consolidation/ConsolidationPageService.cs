using CodingAgent.Api.Dispatch;
using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;

namespace CodingAgent.Api.Consolidation;

/// <summary>
/// Spec 051 2.4b: what the Consolidation page reads and triggers, moved from the web host. The page gets
/// each template's capabilities and the refactoring scan's settings, worked out here from the stored
/// templates, projects and settings, and triggers through the API's <see cref="IConsolidationService"/>.
/// </summary>
internal sealed class ConsolidationPageService(
    IProjectStore projects,
    IPipelineConfigStore configStore,
    IProviderConfigStore connections,
    IConsolidationService consolidation,
    ConsolidationStalenessService staleness,
    DispatchRouter router)
{
    private const string PausedText = "auto paused: the last run failed";

    public async Task<UiConsolidationOverview> GetOverviewAsync(CancellationToken ct)
    {
        var allProjects = await projects.LoadProjectsAsync(ct);
        var allTemplates = await projects.LoadAllTemplatesAsync(ct);
        var config = await configStore.LoadPipelineConfigAsync(ct);
        return BuildOverview(allProjects, allTemplates, config, await connections.LoadProviderConfigsAsync(ProviderKind.Repository, ct));
    }

    /// <summary>
    /// The page's brains and scans: the enabled templates of enabled projects, by project name. Whether the review of a brain
    /// is locked is the rule of the trigger (<see cref="ConsolidationTemplateFilter.IsBrainReviewLocked"/>).
    /// </summary>
    internal static UiConsolidationOverview BuildOverview(
        IReadOnlyList<PipelineProject> allProjects,
        IReadOnlyList<PipelineJobTemplate> allTemplates,
        PipelineConfiguration config,
        IReadOnlyList<ProviderConfig> repositories)
    {
        var pairs = BuildEnabledTemplatePairs(allProjects, allTemplates);
        var templates = pairs
            .Select(x => new UiConsolidationTemplate(
                x.Template.Id, x.Template.Name, x.Project.Id, x.Project.Name,
                ConsolidationTemplateFilter.SupportsRefactoringDetection(x.Template)))
            .ToList();
        var brains = pairs
            .Where(x => ConsolidationTemplateFilter.SupportsBrainConsolidation(x.Template))
            .GroupBy(x => x.Template.BrainProviderId!, StringComparer.Ordinal)
            .Select(g => new UiConsolidationBrain(
                g.Key,
                repositories.TryGetProviderConfig(g.Key)?.DisplayName ?? g.Key,
                g.Select(x => x.Template.Id).ToList(),
                g.Where(x => !IsReviewLocked(x.Project, x.Template, config, repositories)).Select(x => x.Template.Id).FirstOrDefault()))
            .OrderBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        return new UiConsolidationOverview(templates, brains);
    }

    private static bool IsReviewLocked(
        PipelineProject project, PipelineJobTemplate template, PipelineConfiguration config, IReadOnlyList<ProviderConfig> repositories) =>
        ConsolidationTemplateFilter.IsBrainReviewLocked(template, project, config, repositories.TryGetProviderConfig(template.BrainProviderId ?? ""));

    /// <summary>
    /// The enabled templates of enabled projects, in project-name then template-id order. Shared by
    /// <see cref="BuildOverview"/> and <see cref="GetAutoCountersAsync"/> so both see the same set.
    /// </summary>
    private static List<(PipelineProject Project, PipelineJobTemplate Template)> BuildEnabledTemplatePairs(
        IReadOnlyList<PipelineProject> allProjects,
        IReadOnlyList<PipelineJobTemplate> allTemplates)
    {
        var templatesById = allTemplates.ToDictionary(t => t.Id, StringComparer.Ordinal);
        return allProjects
            .Where(p => p.Enabled)
            .OrderBy(p => p.Name, StringComparer.Ordinal)
            .SelectMany(p => p.TemplateIds
                .Where(templatesById.ContainsKey)
                .Select(id => (Project: p, Template: templatesById[id])))
            .Where(x => x.Template.Enabled)
            .ToList();
    }

    public async Task<UiRefactoringScanSettings> GetRefactoringScanSettingsAsync(string templateId, CancellationToken ct)
    {
        var config = await configStore.LoadPipelineConfigAsync(ct);
        var project = (await projects.LoadProjectsAsync(ct)).FirstOrDefault(p => p.TemplateIds.Contains(templateId));
        return BuildRefactoringScanSettings(config, project);
    }

    /// <summary>
    /// The values the scan runs with. The hotspot lookback is not project-overridable, so it is always global.
    /// </summary>
    internal static UiRefactoringScanSettings BuildRefactoringScanSettings(PipelineConfiguration config, PipelineProject? project)
    {
        var effective = PipelineConfigurationResolver.ApplyProjectOverrides(config, project);
        return new UiRefactoringScanSettings(
            effective.MaxRefactoringProposals,
            project?.MaxRefactoringProposals is not null && effective.MaxRefactoringProposals != config.MaxRefactoringProposals,
            (int)config.HotspotAnalysisLookback.TotalDays,
            effective.RefactoringReviewEnabled,
            project?.RefactoringReviewEnabled is not null && effective.RefactoringReviewEnabled != config.RefactoringReviewEnabled);
    }

    /// <summary>
    /// Automatic-start counters for the Consolidation page (issue #3592). Only counters whose threshold is
    /// above zero are included. Per-scope errors are caught individually so one failing counter does not
    /// hide all other counters. <c>ConsolidationStalenessService</c> is the single source of truth for all
    /// counts — no counter logic is re-implemented here.
    /// </summary>
    public async Task<UiConsolidationAutoCounters> GetAutoCountersAsync(CancellationToken ct)
    {
        var config = await configStore.LoadPipelineConfigAsync(ct);
        var allProjects = await projects.LoadProjectsAsync(ct);
        var allTemplates = await projects.LoadAllTemplatesAsync(ct);

        // Enabled templates of enabled projects in the same order as BuildOverview.
        var enabledPairs = BuildEnabledTemplatePairs(allProjects, allTemplates);

        var brainCounters = new Dictionary<string, UiAutoCounter>(StringComparer.Ordinal);
        var refactoringCounters = new Dictionary<string, UiAutoCounter>(StringComparer.Ordinal);
        if (config.AutoBrainConsolidationAfterRuns <= 0 && config.AutoRefactoringScanAfterClosedIssues <= 0)
            return new UiConsolidationAutoCounters(brainCounters, refactoringCounters);

        if (config.AutoBrainConsolidationAfterRuns > 0)
            await AddBrainCountersAsync(enabledPairs, config, brainCounters, ct);

        if (config.AutoRefactoringScanAfterClosedIssues > 0)
            await AddRefactoringCountersAsync(enabledPairs, config, refactoringCounters, ct);

        return new UiConsolidationAutoCounters(brainCounters, refactoringCounters);
    }

    private async Task AddBrainCountersAsync(
        List<(PipelineProject Project, PipelineJobTemplate Template)> enabledPairs,
        PipelineConfiguration config,
        Dictionary<string, UiAutoCounter> brainCounters,
        CancellationToken ct)
    {
        var repositories = await connections.LoadProviderConfigsAsync(ProviderKind.Repository, ct);
        var brainIds = enabledPairs
            .Where(x =>
                ConsolidationTemplateFilter.SupportsBrainConsolidation(x.Template) &&
                !IsReviewLocked(x.Project, x.Template, config, repositories))
            .Select(x => x.Template.BrainProviderId!)
            .Distinct(StringComparer.Ordinal);
        foreach (var brainId in brainIds)
        {
            await AddBrainCounterAsync(brainId, config.AutoBrainConsolidationAfterRuns, brainCounters, ct);
        }
    }

    private async Task AddBrainCounterAsync(
        string brainId,
        int threshold,
        Dictionary<string, UiAutoCounter> brainCounters,
        CancellationToken ct)
    {
        var scopeKey = ConsolidationService.ScopeKey(ConsolidationRunType.BrainConsolidation, brainId, null);
        try
        {
            var count = await staleness.CountBrainRunsSinceLastConsolidationAsync(brainId, ct);
            var paused = await staleness.IsPausedAsync(scopeKey, ct);
            brainCounters[brainId] = new UiAutoCounter(
                count,
                threshold,
                paused ? PausedText : null);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Consolidation page: failed to load the automatic-start counter for {Scope}", scopeKey);
        }
    }

    private async Task AddRefactoringCountersAsync(
        List<(PipelineProject Project, PipelineJobTemplate Template)> enabledPairs,
        PipelineConfiguration config,
        Dictionary<string, UiAutoCounter> refactoringCounters,
        CancellationToken ct)
    {
        foreach (var (project, template) in enabledPairs.Where(x =>
            ConsolidationTemplateFilter.SupportsRefactoringDetection(x.Template)))
        {
            await AddRefactoringCounterForTemplateAsync(project, template, config, refactoringCounters, ct);
        }
    }

    private async Task AddRefactoringCounterForTemplateAsync(
        PipelineProject project,
        PipelineJobTemplate template,
        PipelineConfiguration config,
        Dictionary<string, UiAutoCounter> refactoringCounters,
        CancellationToken ct)
    {
        var scopeKey = ConsolidationService.ScopeKey(ConsolidationRunType.RefactoringDetection, null, template.Id);
        try
        {
            var paused = await staleness.IsPausedAsync(scopeKey, ct);
            var blocked = paused ? PausedText : null;
            if (blocked is null)
            {
                // Apply the same project-override logic as AutoConsolidationService.
                var limit = project.MaxRefactoringProposals ?? config.MaxRefactoringProposals;
                var open = await staleness.CountOpenScanIssuesAsync(template, ct);
                if (open >= limit)
                    blocked = $"auto waiting: {open} scan issues still open";
            }
            var count = await staleness.CountClosedIssuesSinceLastScanAsync(template, ct);
            refactoringCounters[template.Id] = new UiAutoCounter(
                count,
                config.AutoRefactoringScanAfterClosedIssues,
                blocked);
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Consolidation page: failed to load the automatic-start counter for {Scope}", scopeKey);
        }
    }

    /// <summary>
    /// Queues the run and returns the message to show, with why it waits when dispatch would hold it now (spec 056
    /// DD12). A refused trigger throws <see cref="DispatchRefusedException"/> with the possible causes (already running,
    /// a configuration error, an unknown template; <see cref="IConsolidationService"/> logs which).
    /// </summary>
    public async Task<string> TriggerAsync(UiConsolidationTriggerRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        TemplateId? templateId = string.IsNullOrEmpty(request.TemplateId) ? (TemplateId?)null : new TemplateId(request.TemplateId);

        var run = await consolidation.TriggerAsync(request.Type, templateId, ct, request.AutoDispatch, request.RefactoringFocus);
        if (run is not null)
        {
            // The review of a global brain has no template, so it waits on the global route, not on the requested one's.
            var waits = await WaitTextAsync(run.TemplateId, ct);
            return waits is null
                ? $"{FormatRunType(request.Type)} queued — waiting for an idle agent."
                : $"{FormatRunType(request.Type)} queued. It waits: {waits}";
        }

        string? templateName = request.TemplateId is null
            ? null
            : (await projects.LoadAllTemplatesAsync(ct)).FirstOrDefault(t => t.Id == request.TemplateId)?.Name ?? request.TemplateId;
        throw new DispatchRefusedException(request.Type switch
        {
            ConsolidationRunType.BrainConsolidation => $"Brain consolidation rejected for {templateName} — already running, a configuration error occurred, or template not found.",
            ConsolidationRunType.RefactoringDetection => $"Refactoring scan rejected for {templateName} — already running, a configuration error occurred, or template not found.",
            _ => "Consolidation rejected.",
        });
    }

    /// <summary>
    /// Spec 056 DD12: why a consolidation of <paramref name="templateId"/> would wait now (its route cannot run, or its
    /// credential is paused); null when it would start, or when the preview fails.
    /// </summary>
    private async Task<string?> WaitTextAsync(string? templateId, CancellationToken ct)
    {
        try
        {
            return await router.PreviewAsync(new JobDistributionRequest
            {
                IssueIdentifier = new IssueIdentifier("consolidation"),
                IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
                RepoProviderConfigId = "",
                InitiatedBy = InitiatedByConstants.Manual,
                TaskType = WorkItemTaskType.Consolidation,
                TimeoutSeconds = 0,
                ConsolidationTemplateId = templateId,
            }, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Consolidation page: could not preview the consolidation route of template {TemplateId}", templateId);
            return null;
        }
    }

    private static string FormatRunType(ConsolidationRunType type) => type switch
    {
        ConsolidationRunType.BrainConsolidation => "Brain Consolidation",
        ConsolidationRunType.RefactoringDetection => "Refactoring Scan",
        _ => type.ToString(),
    };
}
