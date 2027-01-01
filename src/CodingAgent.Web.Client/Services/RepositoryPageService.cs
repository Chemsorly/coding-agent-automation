using System.Runtime.CompilerServices;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Connections;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Components.Shared;
using CodingAgent.Web.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Web.Services;

/// <summary>The API clients of the repository page.</summary>
public sealed record RepositoryPageClients(
    IUiConfigClient Config, IUiSettingsClient Settings, IUiConsolidationClient Consolidation,
    IUiProjectConnectionClient Connections, IUiProviderClient Providers);

/// <summary>
/// Coordinator for the RepositoryPage — owns template load, per-card save (Binding and Behaviour),
/// and forwards drawer operations to the focused drawer services.
/// Registered as Scoped (one instance per Blazor circuit).
/// </summary>
public class RepositoryPageService : DrawerStateAccessorBase
{
    private const string TemplateNotFoundMessage = "Template not found.";
    private const string BindingSavedMessage = "Binding saved. Changes apply from the next poll cycle.";
    private const string RoutesSavedMessage = "Agent routing saved. It applies at the next dispatch; running work keeps its route.";
    private const string BehaviourSavedMessage = "Behaviour saved. Changes apply from the next poll cycle.";

    private readonly IUiConfigClient _uiConfig;
    private readonly IUiSettingsClient _settings;
    private readonly IUiConsolidationClient _consolidation;
    private readonly IUiProjectConnectionClient _projectConnections;
    private readonly IUiProviderClient _providers;
    private readonly IIssueDrawerService _issueDrawerService;
    private readonly IPrReviewDrawerService _prReviewDrawerService;
    private readonly IEpicDrawerService _epicDrawerService;
    private readonly CurrentAccess _access;
    private readonly IAccessGuard _guard;
    // A save replaces the whole template and builds on the one before it, so the saves run one after another.
    private readonly SemaphoreSlim _templateSaveLock = new(1, 1);
    // Each template as this service last loaded or saved it. A queued save starts from here: the page may show another one.
    private readonly Dictionary<string, PipelineJobTemplate> _latestTemplates = [];

    public RepositoryPageService(
        RepositoryPageClients clients,
        DispatchDrawers drawers,
        CurrentAccess access,
        IAccessGuard guard) : base(drawers)
    {
        ArgumentNullException.ThrowIfNull(clients);
        _uiConfig = clients.Config;
        _settings = clients.Settings;
        _consolidation = clients.Consolidation;
        _projectConnections = clients.Connections;
        _providers = clients.Providers;
        _issueDrawerService = drawers.Issue;
        _prReviewDrawerService = drawers.PrReview;
        _epicDrawerService = drawers.Epic;
        _access = access;
        _guard = guard;
    }

    // ── Page data state ──

    public PipelineJobTemplate? Template { get; private set; }
    public PipelineProject? Project { get; private set; }
    // NOTE: IssueProviders, RepoProviders, PipelineProviders and BrainProviders are List<T> rather than
    // IReadOnlyList<T>, inconsistent with QualityGateConfigs, ReviewerConfigs, AllProjects and
    // AllTemplates below. Callers can mutate the list contents via .Add()/.Remove() despite the private setter.
    // Change these four to IReadOnlyList<ProviderConfig> and assign .AsReadOnly() in InitializeAsync to match
    // the existing pattern. (DotNetSpecialist review finding, issue #3576)
    public List<ProviderConfig> IssueProviders { get; private set; } = [];
    public List<ProviderConfig> RepoProviders { get; private set; } = [];
    public List<ProviderConfig> PipelineProviders { get; private set; } = [];
    public List<ProviderConfig> BrainProviders { get; private set; } = [];
    public IReadOnlyList<QualityGateConfiguration> QualityGateConfigs { get; private set; } = [];
    public IReadOnlyList<ReviewerConfiguration> ReviewerConfigs { get; private set; } = [];
    /// <summary>Spec 053 req 3.3: the route each task type of the template resolves to, as every reader may see it.</summary>
    public IReadOnlyList<UiResolvedRoute> Routes { get; private set; } = [];

    /// <summary>The global routing table and the profiles a row can name, for the global admin's routing editor; else null.</summary>
    public UiAgentRoutingPage? RoutingPage { get; private set; }

    /// <summary>Why the routing editor could not load, or null.</summary>
    public string? RoutingLoadError { get; private set; }
    public PipelineConfiguration PipelineConfig { get; private set; } = new();
    public IReadOnlyList<PipelineProject> AllProjects { get; private set; } = [];
    public IReadOnlyList<PipelineJobTemplate> AllTemplates { get; private set; } = [];

    // ── Drawer state accessors ──

    // All 28 shared drawer state accessors (IsIssueDrawerOpen, IsPrDrawerOpen, IsEpicDrawerOpen,
    // IssueDrawerTemplate, IssueDrawerDispatching, DrawerIssues, DrawerReadiness etc.)
    // are inherited from DrawerStateAccessorBase.

    // ── Initialization ──

    /// <summary>
    /// Loads the page for the given template ID. Returns null on success; returns an error string on API failure.
    /// Call <see cref="CanView"/> after this to check whether the template is accessible.
    /// </summary>
    public async Task<string?> InitializeAsync(string templateId)
    {
        try
        {
            await _access.InitializeAsync();
            var page = await _uiConfig.GetPipelinesPageAsync(CancellationToken.None);
            IssueProviders = page.IssueProviders.ToList();
            PipelineProviders = page.PipelineProviders.ToList();
            BrainProviders = page.RepoProviders.Where(p => p.RepositoryRole == RepositoryRole.Brain).ToList();
            RepoProviders = page.RepoProviders.Where(p => p.RepositoryRole != RepositoryRole.Brain).ToList();
            QualityGateConfigs = page.QualityGateConfigs;
            ReviewerConfigs = page.ReviewerConfigs;
            PipelineConfig = new PipelineConfiguration { MaxRetries = page.MaxRetries };
            AllProjects = page.Projects;
            AllTemplates = page.Templates;

            Template = page.Templates.FirstOrDefault(t => t.Id == templateId);
            if (Template is not null)
            {
                _latestTemplates[templateId] = Template;
                Project = page.Projects.FirstOrDefault(p => p.TemplateIds.Contains(templateId));
                Routes = page.Routes.TryGetValue(templateId, out var routes) ? routes : [];
                Connections = Project is not null && _access.CanAdminister(Project.Id)
                    ? await _projectConnections.GetConnectionsAsync(Project.Id)
                    : null;
                if (_access.IsAdmin)
                    await LoadRoutingPageAsync();
            }

            return null;
        }
        catch (Exception ex)
        {
            return $"Failed to load configuration: {ex.Message}";
        }
    }

    /// <summary>
    /// Returns true when the current user may view the template.
    /// False for unknown template IDs and for templates whose project the user cannot read —
    /// both cases show the same not-found state to prevent information disclosure.
    /// </summary>
    public bool CanView()
    {
        if (Template is null) return false;
        var projectId = Project?.Id;
        return _access.CanRead(projectId);
    }

    /// <summary>Spec 049: the user may dispatch only when they are an operator on the template's project.</summary>
    public bool CanDispatch() => _access.CanOperate(Project?.Id);

    // ── Connections of the project (spec 062) ──

    /// <summary>What the project owns and may use; null for whoever does not administer it.</summary>
    public UiProjectConnections? Connections { get; private set; }

    /// <summary>Whether the page speaks of global and project connections.</summary>
    public bool ProjectsInUse => ProjectScope.InUse(
        AllProjects.Select(p => p.Id), [.. RepoProviders, .. BrainProviders, .. IssueProviders, .. PipelineProviders]);

    /// <summary>
    /// The user decides whether agents work on the repository on their own (Enabled, Triage): the global admin always, a
    /// project admin when the project owns the repository and the tracker connection.
    /// </summary>
    public bool CanSwitchWork => _access.IsAdmin
        || (_access.CanAdminister(Project?.Id) && IsOwn(NamedConnection(Template?.RepoProviderId)) && IsOwn(NamedConnection(Template?.IssueProviderId)));

    /// <summary>Every global brain and those of this project.</summary>
    public IReadOnlyList<ConnectionOption> BrainOptions => Options(
        BrainProviders, c => c is { Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Brain },
        Connections?.GlobalBrains ?? [], Template?.BrainProviderId);

    /// <summary>The CI connections of this project, and the global ones for the global admin.</summary>
    public IReadOnlyList<ConnectionOption> CiOptions => Options(
        PipelineProviders, c => c.Kind == ProviderKind.Pipeline, [], Template?.PipelineProviderId);

    /// <summary>A project admin who leaves this CI connection cannot choose it again.</summary>
    public bool LeavesGlobalCiForGood => !_access.IsAdmin && NamedConnection(Template?.PipelineProviderId) is { OwnerProjectId: null };

    /// <summary>The page of the project's connections, while it has no brain of its own; null when there is nothing to suggest.</summary>
    public string? OwnBrainLink => Project is null || ProjectScope.IsDefault(Project.Id) || BrainOptions.Any(b => b.IsProjects)
        ? null
        : $"projects/{Project.Id}?tab=pipelines";

    /// <summary>The global connections of this repository, which "Let the project manage this repository" hands over; empty when it is not offered.</summary>
    public IReadOnlyList<ProviderConfig> ToHandOver() =>
        _access.IsAdmin && ProjectsInUse && Project is not null && !ProjectScope.IsDefault(Project.Id) && Template is not null
            ? new[] { Template.RepoProviderId, Template.IssueProviderId, Template.PipelineProviderId }
                .Select(NamedConnection).OfType<ProviderConfig>().Where(c => c.OwnerProjectId is null).ToList()
            : [];

    /// <summary>Gives the repository, tracker and CI connection to the project; all of them or none.</summary>
    public async Task<(bool Success, string? Error, string? SuccessMessage)> HandOverAsync()
    {
        if (await DeniedGlobalAdminAsync() is { } denied) return (false, denied, null);
        if (Template is null || Project is null) return (false, TemplateNotFoundMessage, null);
        try { await _providers.SetOwnerAsync(ToHandOver().Select(c => c.Id).ToList(), Project.Id); }
        catch (Exception ex) { return (false, ex.Message, null); }
        var name = Project.Name;
        var reload = await InitializeAsync(Template.Id);
        return reload is null ? (true, null, $"The admins of \"{name}\" manage this repository now.") : (false, reload, null);
    }

    private bool IsOwn(ProviderConfig? connection) => ConnectionUseRules.IsOwnedBy(connection, Project?.Id);

    /// <summary>A connection the page got because a template names it, or because the user is the global admin.</summary>
    private ProviderConfig? NamedConnection(string? id) => string.IsNullOrEmpty(id)
        ? null
        : new[] { RepoProviders, BrainProviders, IssueProviders, PipelineProviders }.SelectMany(l => l).FirstOrDefault(c => c.Id == id);

    private List<ConnectionOption> Options(
        List<ProviderConfig> known, Func<ProviderConfig, bool> fits, IReadOnlyList<UiConnectionName> globalNames, string? storedId)
    {
        var options = _access.IsAdmin
            ? known.Where(c => c.OwnerProjectId is null || IsOwn(c)).Select(ConnectionOption.Of).ToList()
            : [
                .. globalNames.Select(n => new ConnectionOption(n.Id, n.Name, false)),
                .. (Connections?.Connections ?? []).Select(c => c.Connection).Where(fits).Select(ConnectionOption.Of),
            ];
        // What is stored stays selectable, also a global CI connection and one that no longer exists.
        if (!string.IsNullOrEmpty(storedId) && options.TrueForAll(o => o.Id != storedId))
            options.Add(new ConnectionOption(storedId, NamedConnection(storedId)?.DisplayName ?? $"Unknown ({UiFormatters.Truncate(storedId, 12)})", false));
        return options;
    }

    // ── Repository web URL ──

    /// <summary>
    /// Constructs the web URL for the repository from the provider's Settings dictionary.
    /// Returns null when the required settings keys are absent or the provider type is not recognised.
    /// Never throws.
    /// </summary>
    public static string? GetRepositoryWebUrl(ProviderConfig config)
    {
        try
        {
            var settings = config.Settings;
            if (string.Equals(config.ProviderType, ProviderTypes.GitHub, StringComparison.OrdinalIgnoreCase))
            {
                settings.TryGetValue(ProviderSettingKeys.Owner, out var owner);
                settings.TryGetValue(ProviderSettingKeys.Repo, out var repo);
                if (string.IsNullOrEmpty(owner) || string.IsNullOrEmpty(repo)) return null;

                // For GitHub Enterprise, derive the web base from apiUrl.
                settings.TryGetValue(ProviderSettingKeys.ApiUrl, out var apiUrl);
                if (!string.IsNullOrEmpty(apiUrl)
                    && !string.Equals(apiUrl, ProviderSettingKeys.DefaultApiUrl, StringComparison.OrdinalIgnoreCase)
                    && Uri.TryCreate(apiUrl, UriKind.Absolute, out var apiUri))
                {
                    // apiUrl is typically https://github.example.com/api/v3 for GHE.
                    // Web base is the scheme+host, e.g. https://github.example.com.
                    // NOTE: apiUri.Host is used here rather than apiUri.Authority (host + port).
                    // For a GHE instance at https://ghe.example.com:8443/api/v3 this omits port 8443
                    // and produces the wrong link. Change Host to Authority to fix GHE on non-default
                    // ports. (Correctness review finding, issue #3576)
                    var webBase = $"{apiUri.Scheme}://{apiUri.Host}";
                    return $"{webBase}/{owner}/{repo}";
                }

                return $"https://github.com/{owner}/{repo}";
            }

            if (string.Equals(config.ProviderType, ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase))
            {
                settings.TryGetValue(ProviderSettingKeys.ApiUrl, out var apiUrl);
                settings.TryGetValue(ProviderSettingKeys.ProjectId, out var projectId);
                // GitLab web URLs require the project's full path, not its numeric id.
                // We cannot reconstruct a path from an id without an API call, so return null.
                // The provider's DisplayName is already shown; the link is optional.
                _ = apiUrl;
                _ = projectId;
                return null;
            }
        }
        catch (Exception)
        {
            // Missing keys or unexpected format: silently suppress the link.
        }

        return null;
    }

    // ── Label preview ──

    /// <summary>The quality gates and reviewers the given stack labels pick, from the current page data.</summary>
    public TemplateTableSection.LabelPreviewResult GetLabelPreview(IReadOnlyList<string>? requiredLabels) =>
        TemplateTableSection.LabelPreviewResult.For(requiredLabels, QualityGateConfigs, ReviewerConfigs);

    /// <summary>Loads the routing editor's data (global admin only); a failure leaves the editor out with the reason.</summary>
    private async Task LoadRoutingPageAsync()
    {
        try
        {
            RoutingPage = await _settings.GetAgentRoutingAsync(CancellationToken.None);
            RoutingLoadError = null;
        }
        catch (Exception ex)
        {
            RoutingPage = null;
            RoutingLoadError = $"Failed to load the routing: {ex.Message}";
        }
    }

    // ── Save operations ──
    // A save may wait for the one before it, while its form stays editable and the page may open another template. So
    // each takes what belongs to the click before it waits, and gets the template only after.

    /// <summary>
    /// Saves only the Binding fields of the template (brain, CI provider, labels, enabled). A project admin has a route of
    /// their own, which takes only what they may change.
    /// </summary>
    public async Task<(bool Success, string? Error, string? SuccessMessage)> SaveBindingAsync(
        BindingFormModel form)
    {
        if (!_access.IsAdmin) return await SaveBindingOfProjectAsync(form);
        if (await DeniedGlobalAdminAsync() is { } denied) return (false, denied, null);
        if (Template is null || Project is null) return (false, TemplateNotFoundMessage, null);

        var (project, edit) = (Project, form.Snapshot());
        return await SaveInOrderAsync(Template.Id, BindingSavedMessage,
            template => ValidateAndSendAsync(project.Id, ApplyBindingEdit(template, edit)));
    }

    private async Task<(bool Success, string? Error, string? SuccessMessage)> SaveBindingOfProjectAsync(BindingFormModel form)
    {
        if (await DeniedAsync(AccessRole.Admin) is { } denied) return (false, denied, null);
        if (Template is null || Project is null) return (false, TemplateNotFoundMessage, null);

        var (project, edit, canSwitchWork) = (Project, form.Snapshot(), CanSwitchWork);
        return await SaveInOrderAsync(Template.Id, BindingSavedMessage, template =>
        {
            var updated = ApplyBindingEdit(template, edit) with { Enabled = canSwitchWork ? edit.Enabled : template.Enabled };
            return SendAsync(updated, () => _projectConnections.SaveBindingAsync(project.Id, template.Id, new UiRepositoryBinding(
                updated.BrainProviderId, updated.BrainReadOnly, updated.PipelineProviderId, updated.RequiredLabels, updated.Enabled)));
        });
    }

    /// <summary>
    /// Saves the template's repository rows (spec 053 req 3.2): the routing editor is the only template save that sends
    /// rows; task types without a route inherit the global table.
    /// </summary>
    public async Task<(bool Success, string? Error, string? SuccessMessage)> SaveRoutesAsync(IReadOnlyList<RouteRow> rows)
    {
        // The rows are part of the Binding card: global admin only (D17), not a project admin.
        if (await DeniedGlobalAdminAsync() is { } denied) return (false, denied, null);
        if (Template is null || Project is null) return (false, TemplateNotFoundMessage, null);

        var (project, routes) = (Project, RouteRow.ToRepositoryRoutes(rows));
        return await SaveInOrderAsync(Template.Id, RoutesSavedMessage, template =>
        {
            var updated = template with { AgentRoutes = routes };
            return SendAsync(updated, () => _settings.SaveTemplateAsync(project.Id, updated, CancellationToken.None));
        });
    }

    /// <summary>Saves only the Behaviour fields of the template (name, switches, housekeeping, repo settings).</summary>
    public async Task<(bool Success, string? Error, string? SuccessMessage)> SaveBehaviourAsync(
        BehaviourFormModel form)
    {
        if (await DeniedAsync(AccessRole.Admin) is { } denied) return (false, denied, null);
        if (Template is null || Project is null) return (false, TemplateNotFoundMessage, null);

        if (string.IsNullOrWhiteSpace(form.Name)) return (false, "Name is required.", null);

        var (project, edit) = (Project, form.Snapshot());
        return await SaveInOrderAsync(Template.Id, BehaviourSavedMessage,
            template => ValidateAndSendAsync(project.Id, ApplyBehaviourEdit(template, edit)));
    }

    /// <summary>
    /// Runs one template save after the saves before it. <paramref name="save"/> gets the template as the last of them left
    /// it, and returns the template it stored, or why it stored none.
    /// </summary>
    private async Task<(bool Success, string? Error, string? SuccessMessage)> SaveInOrderAsync(
        string templateId,
        string successMessage,
        Func<PipelineJobTemplate, Task<(PipelineJobTemplate? Saved, string? Error)>> save)
    {
        await _templateSaveLock.WaitAsync();
        try
        {
            var (saved, error) = await save(_latestTemplates[templateId]);
            if (saved is null) return (false, error, null);

            _latestTemplates[templateId] = saved;
            if (Template?.Id == templateId) Template = saved;
            return (true, null, successMessage);
        }
        finally { _templateSaveLock.Release(); }
    }

    /// <summary>Checks the edited template against the other ones and saves it without its routes.</summary>
    private async Task<(PipelineJobTemplate? Saved, string? Error)> ValidateAndSendAsync(string projectId, PipelineJobTemplate updated)
    {
        var conflict = TemplateBindingRules.Validate(
            updated, projectId, AllTemplates.ToList(), AllProjects.ToList(), [.. IssueProviders, .. RepoProviders]);
        if (conflict is not null) return (null, conflict);

        return await SendAsync(updated, () => _settings.SaveTemplateAsync(projectId, WithoutRoutes(updated), CancellationToken.None));
    }

    private static async Task<(PipelineJobTemplate? Saved, string? Error)> SendAsync(PipelineJobTemplate updated, Func<Task> send)
    {
        try { await send(); }
        catch (Exception ex) { return (null, $"Failed to save: {ex.Message}"); }
        return (updated, null);
    }

    // ── Apply helpers ──

    /// <summary>
    /// Spec 053 req 3.6: a template save that does not edit routes sends none, so the API keeps the stored rows and a
    /// page loaded before a routing change cannot revert it.
    /// </summary>
    private static PipelineJobTemplate WithoutRoutes(PipelineJobTemplate template) => template with { AgentRoutes = null };

    private static PipelineJobTemplate ApplyBindingEdit(PipelineJobTemplate existing, BindingFormModel form) =>
        existing with
        {
            BrainProviderId = string.IsNullOrEmpty(form.BrainProviderId) ? null : form.BrainProviderId,
            BrainReadOnly = !string.IsNullOrEmpty(form.BrainProviderId) && form.BrainReadOnly,
            PipelineProviderId = string.IsNullOrEmpty(form.PipelineProviderId) ? null : form.PipelineProviderId,
            RequiredLabels = form.RequiredLabels is { Count: > 0 } ? form.RequiredLabels : null,
            Enabled = form.Enabled,
        };

    private static PipelineJobTemplate ApplyBehaviourEdit(PipelineJobTemplate existing, BehaviourFormModel form)
    {
        // Build the new secrets: for write-only mode, keep existing entries that weren't replaced.
        // BehaviourFormModel.Secrets already contains the merged result from RepositorySettingsEditor.
        var newSecrets = form.Secrets is { Count: > 0 } ? new Dictionary<string, string>(form.Secrets) : null;

        return existing with
        {
            Name = form.Name.Trim(),
            ImplementationEnabled = form.ImplementationEnabled,
            ReviewEnabled = form.ReviewEnabled,
            DecompositionEnabled = form.DecompositionEnabled,
            TriageEnabled = form.TriageEnabled,
            HousekeepingEnabled = form.HousekeepingEnabled,
            HousekeepingConcurrencyLimit = form.HousekeepingConcurrencyLimit,
            HousekeepingBranchCleanupEnabled = form.HousekeepingBranchCleanupEnabled,
            RequiredLabels = existing.RequiredLabels, // Preserved — owned by Binding card
            Secrets = newSecrets,
            SetupSteps = form.SetupSteps is { Count: > 0 } ? form.SetupSteps : null,
            SteeringContent = !string.IsNullOrEmpty(form.SteeringContent) ? form.SteeringContent : null,
            BlacklistedPaths = form.BlacklistedPaths is { Count: > 0 } ? form.BlacklistedPaths : null,
        };
    }

    // ── Consolidation trigger ──

    /// <summary>Queues a refactoring scan: the API's answer, or why no scan was queued.</summary>
    public async Task<(string? Message, string? Error)> TriggerRefactoringScanAsync(string templateId, bool autoDispatch, RefactoringScanFocus focus)
    {
        // Req 9: a project operator on the template's project may start a refactoring scan.
        if (await DeniedAsync(AccessRole.Operator) is { } denied) return (null, denied);
        try
        {
            var message = await _consolidation.TriggerAsync(ConsolidationRunType.RefactoringDetection, templateId, autoDispatch, focus: focus);
            return (message, null);
        }
        catch (InvalidOperationException ex) { return (null, ex.Message); }
        catch (Exception ex) { return (null, $"Refactoring scan dispatch failed: {ex.Message}"); }
    }

    // ── Drawer orchestration (forwarded to drawer services) ──

    public Task<string?> OpenIssueDrawerAsync(Func<Task> notifyStateChanged)
    {
        if (Template is null) return Task.FromResult<string?>(TemplateNotFoundMessage);
        return _issueDrawerService.OpenIssueDrawerAsync(
            new TemplateId(Template.Id), AllTemplates, notifyStateChanged);
    }

    public async Task<string?> OpenPrDrawerAsync(Func<Task> notifyStateChanged)
    {
        if (Template is null) return TemplateNotFoundMessage;
        var templateId = new TemplateId(Template.Id);
        await TryRefreshActiveIssuesAsync(templateId);
        return await _prReviewDrawerService.OpenPrDrawerAsync(templateId, AllTemplates, notifyStateChanged);
    }

    public async Task<string?> OpenEpicDrawerAsync(Func<Task> notifyStateChanged)
    {
        if (Template is null) return TemplateNotFoundMessage;
        var templateId = new TemplateId(Template.Id);
        await TryRefreshActiveIssuesAsync(templateId);
        return await _epicDrawerService.OpenEpicDrawerAsync(templateId, AllTemplates, notifyStateChanged);
    }

    public void CloseIssueDrawer() => _issueDrawerService.CloseIssueDrawer();
    public void ClosePrDrawer() => _prReviewDrawerService.ClosePrDrawer();
    public void CloseEpicDrawer() => _epicDrawerService.CloseEpicDrawer();

    public Task<string?> DrawerNextPageAsync() => LoadIssuePageAsync(DrawerPage + 1);

    public Task<string?> DrawerPrevPageAsync() => LoadIssuePageAsync(Math.Max(1, DrawerPage - 1));

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchFromIssueDrawerAsync(IssueSummary issue)
        => _issueDrawerService.DispatchFromIssueDrawerAsync(issue);

    public Task<string?> PrDrawerNextPageAsync() => LoadPrPageAsync(PrDrawerPage + 1);

    public Task<string?> PrDrawerPrevPageAsync() => LoadPrPageAsync(Math.Max(1, PrDrawerPage - 1));

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchFromPrDrawerAsync(PullRequestSummary pr)
        => _prReviewDrawerService.DispatchFromPrDrawerAsync(pr);

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchReworkFromPrDrawerAsync(PullRequestSummary pr)
    {
        ArgumentNullException.ThrowIfNull(pr);
        return _prReviewDrawerService.DispatchReworkFromPrDrawerAsync(pr);
    }

    public Task<string?> EpicDrawerNextPageAsync() => LoadEpicPageAsync(EpicDrawerPage + 1);

    public Task<string?> EpicDrawerPrevPageAsync() => LoadEpicPageAsync(Math.Max(1, EpicDrawerPage - 1));

    public Task<(bool Success, string? Error, string? SuccessMessage)> DispatchFromEpicDrawerAsync(IssueSummary issue)
        => _epicDrawerService.DispatchFromEpicDrawerAsync(issue);

    // ── Drawer label filter: the API applies it when it loads a page, so a change loads page 1 ──

    public Task<string?> DrawerToggleLabelAsync(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        _issueDrawerService.DrawerState.ToggleLabel(label);
        return LoadIssuePageAsync(1);
    }

    public Task<string?> DrawerClearLabelsAsync()
    {
        _issueDrawerService.DrawerState.ClearLabelFilter();
        return LoadIssuePageAsync(1);
    }

    public Task<string?> PrDrawerToggleLabelAsync(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        _prReviewDrawerService.DrawerState.ToggleLabel(label);
        return LoadPrPageAsync(1);
    }

    public Task<string?> PrDrawerClearLabelsAsync()
    {
        _prReviewDrawerService.DrawerState.ClearLabelFilter();
        return LoadPrPageAsync(1);
    }

    public Task<string?> EpicDrawerToggleLabelAsync(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        _epicDrawerService.DrawerState.ToggleLabel(label);
        return LoadEpicPageAsync(1);
    }

    public Task<string?> EpicDrawerClearLabelsAsync()
    {
        _epicDrawerService.DrawerState.ClearLabelFilter();
        return LoadEpicPageAsync(1);
    }

    private Task<string?> LoadIssuePageAsync(int page) =>
        Template is null
            ? Task.FromResult<string?>(null)
            : _issueDrawerService.LoadDrawerIssuesPageAsync(Template, page);

    private Task<string?> LoadPrPageAsync(int page) =>
        Template is null
            ? Task.FromResult<string?>(null)
            : _prReviewDrawerService.LoadPrDrawerPageAsync(Template, page);

    private Task<string?> LoadEpicPageAsync(int page) =>
        Template is null
            ? Task.FromResult<string?>(null)
            : _epicDrawerService.LoadEpicDrawerIssuesAsync(Template, page);

    // ── Issue drawer dependency check ──

    /// <summary>
    /// Checks the dependencies of the issue drawer's page, with the drawer's token. A drawer that was
    /// closed while its page loaded has no template any more, and there is nothing to check.
    /// </summary>
    public async Task CheckDrawerDependenciesAsync(Action onProgress)
    {
        ArgumentNullException.ThrowIfNull(onProgress);
        var drawer = _issueDrawerService.DrawerState;
        if (drawer.Template is not { } template) return;

        try
        {
            await _issueDrawerService.CheckDrawerDependenciesAsync(template, onProgress, drawer.CancellationToken);
        }
        catch (OperationCanceledException)
        {
            // Expected: the drawer was closed while the check ran.
        }
    }

    // ── Running and Queued badges of the drawers ──

    public WorkItemStatus? GetIssueProcessingStatus(string identifier) =>
        GetProcessingStatus(identifier, IssueDrawerTemplate?.IssueProviderId);

    public WorkItemStatus? GetPrProcessingStatus(string identifier) =>
        GetProcessingStatus(identifier, PrDrawerTemplate?.RepoProviderId);

    /// <summary>The epics come from the project's epic tracker, otherwise from the template's own, as the API lists them.</summary>
    public WorkItemStatus? GetEpicProcessingStatus(string identifier) =>
        GetProcessingStatus(identifier, string.IsNullOrEmpty(Project?.EpicIssueProviderId)
            ? EpicDrawerTemplate?.IssueProviderId
            : Project.EpicIssueProviderId);

    private WorkItemStatus? GetProcessingStatus(string identifier, string? providerId)
    {
        ArgumentNullException.ThrowIfNull(identifier);
        return string.IsNullOrEmpty(providerId)
            ? null
            : _issueDrawerService.GetIssueWorkItemStatus(identifier, providerId);
    }

    /// <summary>The badges are an aid: a drawer also opens when the active items can't be read.</summary>
    private async Task TryRefreshActiveIssuesAsync(TemplateId templateId)
    {
        try
        {
            // Not the drawer's token, as in IssueDrawerService: it is renewed only when the drawer opens.
            await _issueDrawerService.RefreshActiveIssuesAsync(templateId, CancellationToken.None);
        }
        catch (Exception)
        {
            // Ignored: the drawer opens with the badges it already has.
        }
    }

    // ── Helpers ──

    private async Task<string?> DeniedAsync(AccessRole required, [CallerMemberName] string action = "")
    {
        try
        {
            await _guard.DemandAsync(required, Project?.Id, action);
            return null;
        }
        catch (AccessDeniedException)
        {
            return AccessDeniedException.UserMessage;
        }
    }

    /// <summary>Global admin check (null project ID). Used for Binding card saves which are operator-only.</summary>
    private async Task<string?> DeniedGlobalAdminAsync([CallerMemberName] string action = "")
    {
        try
        {
            await _guard.DemandAsync(AccessRole.Admin, null, action);
            return null;
        }
        catch (AccessDeniedException)
        {
            return AccessDeniedException.UserMessage;
        }
    }

    // ── Form models ──

    /// <summary>Form model for the Binding card (brain, CI, labels, enabled).</summary>
    public sealed class BindingFormModel
    {
        public string BrainProviderId { get; set; } = "";
        public bool BrainReadOnly { get; set; }
        public string PipelineProviderId { get; set; } = "";
        public IReadOnlyList<string>? RequiredLabels { get; set; }
        public bool Enabled { get; set; } = true;

        /// <summary>The form as it is now. A shallow copy is enough: the page replaces the lists, it does not change them.</summary>
        internal BindingFormModel Snapshot() => (BindingFormModel)MemberwiseClone();

        public static BindingFormModel FromTemplate(PipelineJobTemplate t) => new()
        {
            BrainProviderId = t.BrainProviderId ?? "",
            BrainReadOnly = t.BrainReadOnly,
            PipelineProviderId = t.PipelineProviderId ?? "",
            RequiredLabels = t.RequiredLabels,
            Enabled = t.Enabled,
        };
    }

    /// <summary>Form model for the Behaviour card (name, switches, housekeeping, repo settings).</summary>
    public sealed class BehaviourFormModel
    {
        public string Name { get; set; } = "";
        public bool ImplementationEnabled { get; set; } = true;
        public bool ReviewEnabled { get; set; } = true;
        public bool DecompositionEnabled { get; set; }
        public bool TriageEnabled { get; set; }
        public bool HousekeepingEnabled { get; set; }
        public int? HousekeepingConcurrencyLimit { get; set; }
        public bool HousekeepingBranchCleanupEnabled { get; set; }
        public Dictionary<string, string>? Secrets { get; set; }
        public IReadOnlyList<SetupStep>? SetupSteps { get; set; }
        public string? SteeringContent { get; set; }
        public IReadOnlyList<string>? BlacklistedPaths { get; set; }

        /// <summary>The form as it is now. A shallow copy is enough: the page replaces the lists, it does not change them.</summary>
        internal BehaviourFormModel Snapshot() => (BehaviourFormModel)MemberwiseClone();

        public static BehaviourFormModel FromTemplate(PipelineJobTemplate t) => new()
        {
            Name = t.Name,
            ImplementationEnabled = t.ImplementationEnabled,
            ReviewEnabled = t.ReviewEnabled,
            DecompositionEnabled = t.DecompositionEnabled,
            TriageEnabled = t.TriageEnabled,
            HousekeepingEnabled = t.HousekeepingEnabled,
            HousekeepingConcurrencyLimit = t.HousekeepingConcurrencyLimit,
            HousekeepingBranchCleanupEnabled = t.HousekeepingBranchCleanupEnabled,
            Secrets = t.Secrets != null ? new Dictionary<string, string>(t.Secrets) : null,
            SetupSteps = t.SetupSteps,
            SteeringContent = t.SteeringContent,
            BlacklistedPaths = t.BlacklistedPaths,
        };
    }
}
