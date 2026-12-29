using System.Text.Json;
using CodingAgent.Infrastructure;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline;
using Serilog;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api;

/// <summary>
/// Minimal API endpoints for config CRUD operations.
/// All endpoints require the OperatorApiKey authorization policy.
/// Secret redaction is applied on all GET endpoints returning ProviderConfig.
/// GET /api/config/export and POST /api/config/import are guarded by OperatorApiKey (Tier 2).
/// </summary>
public static class ConfigEndpoints
{
    /// <summary>The 400 for an agent provider config read or write: agent configs are built per route (spec 053).</summary>
    internal const string AgentProviderConfigsRetired =
        "Agent provider configs no longer exist: the tool settings are on the agent profile (Settings → Agents → Profiles).";

    private static readonly JsonSerializerOptions ExportOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly JsonSerializerOptions ImportOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() }
    };


    /// <summary>
    /// Maps all config endpoints onto the application endpoint route builder.
    /// </summary>
    public static void MapConfigEndpoints(this IEndpointRouteBuilder app)
    {
        // Spec 051: Settings writes (provider configs and templates included), the model fetch and the first-run
        // state are not mapped here; the web host makes them as the signed-in admin through
        // /api/ui/settings (UiSettingsEndpoints, UiProviderEndpoints), which reuses these handlers. What stays is what the Scheduler still reads or writes with
        // the API key, plus export and import, which operators script with the key (docs/bootstrap.md).
        var group = app.MapGroup("/api/config")
            .RequireAuthorization(ApiAuthPolicies.Operator);

        // ── Config import/export — OperatorApiKey Tier 2 (agent pods cannot overwrite config)
        group.MapGet("/export", ExportConfigAsync);
        group.MapPost("/import", ImportConfigAsync)
            .RequireConnectionLock()
            .DisableAntiforgery();

        // ── Pipeline config ─────────────────────────────────────────────
        group.MapGet("/pipeline", GetPipelineConfig);

        // ── Provider configs ────────────────────────────────────────────
        group.MapGet("/provider-configs", GetProviderConfigs);

        // ── Quality gate configs ────────────────────────────────────────
        group.MapGet("/quality-gate-configs", GetQualityGateConfigs);

        // ── Reviewer configs ────────────────────────────────────────────
        group.MapGet("/reviewer-configs", GetReviewerConfigs);

        // ── Projects (requires two store calls — Req 6.3a) ─────────────
        group.MapGet("/projects", GetProjects);

        // ── Templates ───────────────────────────────────────────────────
        group.MapGet("/templates", GetAllTemplates);
    }

    // ── Pipeline config ────────────────────────────────────────────────────

    internal static async Task<IResult> GetPipelineConfig(
        IPipelineConfigStore store, CancellationToken ct)
    {
        var config = await store.LoadPipelineConfigAsync(ct);
        return TypedResults.Ok(config);
    }

    // ── Provider configs ───────────────────────────────────────────────────

    /// <summary>
    /// GET /api/config/provider-configs?kind={kind}&amp;includeSecrets={bool}
    /// Returns all configs of the given kind. Settings and Secrets values are redacted unless
    /// <paramref name="includeSecrets"/> is explicitly requested.
    ///
    /// The opt-in exists because two very different callers share this endpoint. The Blazor
    /// settings pages render these configs and must never receive live credentials — they use
    /// the redacted default. The monolith's dispatch path reads the same configs through
    /// <c>ApiConfigurationStore</c> and embeds them in the job payload the agent receives;
    /// <c>RunEnvironmentSetupStep</c> writes <c>Secrets</c> straight into the run environment and
    /// the provider resolvers read tokens and base URLs out of <c>Settings</c>. Serving that path
    /// redacted ships every job with "****" in place of its credentials.
    ///
    /// The whole /api/config group already requires the operator key, so this is defence in depth
    /// for the UI rather than a trust boundary — an agent-derived key cannot reach either form.
    /// </summary>
    internal static async Task<IResult> GetProviderConfigs(
        ProviderKind kind,
        IProviderConfigStore store,
        CancellationToken ct,
        bool includeSecrets = false)
    {
        if (kind == ProviderKind.Agent)
            return TypedResults.BadRequest(AgentProviderConfigsRetired);
        var configs = await store.LoadProviderConfigsAsync(kind, ct);
        if (includeSecrets)
            return TypedResults.Ok(configs.ToList());

        return TypedResults.Ok(configs.Select(RedactProviderConfig).ToList());
    }

    /// <summary>Saves the config as given; the UI handler restores masked credentials first (<c>UiProviderEndpoints</c>).</summary>
    internal static async Task<IResult> SaveProviderConfig(
        [FromBody] ProviderConfig config,
        IProviderConfigStore store,
        CancellationToken ct)
    {
        if (config.Kind == ProviderKind.Repository)
        {
            // Repository settings live on the pipeline job template, not the connection.
            var hasRepoSettings = config.RequiredLabels is { Count: > 0 }
                || config.Secrets is { Count: > 0 }
                || config.SetupSteps is { Count: > 0 }
                || !string.IsNullOrEmpty(config.SteeringContent)
                || config.BlacklistedPaths is { Count: > 0 };
            if (hasRepoSettings)
                return TypedResults.BadRequest(
                    "Agent labels, secrets, setup steps, steering and the commit blacklist are set on the pipeline job template.");
        }

        // Spec 053 req 7.13: the agent config is built from the profile and its route; a previous-release tab
        // must fail rather than store one.
        if (config.Kind == ProviderKind.Agent)
            return TypedResults.BadRequest(AgentProviderConfigsRetired);
        return await SaveAsync(() => store.SaveProviderConfigAsync(config, ct));
    }

    /// <summary>
    /// Deletes a connection, unless a template, an epic tracker, or a queued or running job uses it. An unknown ID answers
    /// 200, as before.
    /// </summary>
    internal static async Task<IResult> DeleteProviderConfig(
        string id,
        ProviderKind kind,
        IConfigurationStore store,
        OpenWorkReader openWork,
        Ui.IUserAccess access,
        ConnectionLog log,
        CancellationToken ct)
    {
        var connection = await store.GetProviderConfigByIdAsync(id, kind, ct);
        var uses = ConnectionReferences.Find(id, await store.LoadAllTemplatesAsync(ct), await store.LoadProjectsAsync(ct));
        if (uses.Count > 0)
            return TypedResults.BadRequest(ConnectionReferences.RefusalText(connection?.DisplayName ?? id, uses));
        if (connection is null)
            return TypedResults.Ok();
        if ((await openWork.ReadAsync(ct)).DeleteRefusal(connection) is { } refused)
            return TypedResults.BadRequest(refused);

        await store.DeleteProviderConfigAsync(id, kind, ct);
        log.Change(connection, ConnectionLog.Deleted, Ui.UiNotificationEndpoints.CurrentUser(access), connection.OwnerProjectId);
        return TypedResults.Ok();
    }

    // ── Agent profiles ─────────────────────────────────────────────────────

    /// <summary>
    /// Spec 053 req 1.3: the 400 for a profile body without tool settings, which only a form of the previous release
    /// (match labels and a provider config) sends.
    /// </summary>
    internal const string StaleProfileForm = "This page is out of date; reload";

    /// <summary>
    /// Saves a profile (spec 053 req 1.3, 1.5): it needs tool settings, a display name no other profile has and a job
    /// template the Helm values define with a tool; it cannot be disabled while routes name it, nor moved to a job
    /// template whose tool refuses the effort of a route that names it (req 2.5).
    /// </summary>
    internal static async Task<IResult> SaveAgentProfile(
        [FromBody] AgentProfile profile,
        IAgentProfileStore store,
        JobTemplateStore templates,
        AgentRoutingStore routing,
        IProjectStore projects,
        CancellationToken ct)
    {
        if (profile.Settings is null)
            return TypedResults.BadRequest(StaleProfileForm);

        var profiles = await store.LoadAgentProfilesAsync(ct);
        if (ValidateAgentProfile(profile, profiles, templates.ToolsByKey()) is { } error)
            return TypedResults.BadRequest(error);

        var stored = profiles.FirstOrDefault(p => p.Id == profile.Id);

        if (stored is not null && stored.JobTemplateKey() != profile.JobTemplateKey()
            && await RefusedEffortsAsync(profile, templates, routing, projects, ct) is { } refused)
            return TypedResults.BadRequest(refused);

        return await SaveAsync(() => store.SaveAgentProfileAsync(profile, ct));
    }

    /// <summary>The refusal of a profile's move to another job template while routes name it with an effort its tool refuses.</summary>
    private static async Task<string?> RefusedEffortsAsync(
        AgentProfile profile, JobTemplateStore templates, AgentRoutingStore routing, IProjectStore projects, CancellationToken ct)
    {
        var rows = AgentRouteReferences.EffortsItsToolRefuses(
            profile, await routing.LoadAsync(ct), await projects.LoadAllTemplatesAsync(ct), templates.ToolsByKey());
        return rows.Count == 0
            ? null
            : $"Agent profile '{profile.DisplayName}' cannot move to job template {profile.JobTemplateKey()} while routes name it " +
              $"with an effort its tool does not accept: {string.Join("; ", rows)}. Change those routes first.";
    }

    /// <summary>Deletes a profile, unless routes name it (spec 053 req 1.5).</summary>
    internal static async Task<IResult> DeleteAgentProfile(
        string id,
        IAgentProfileStore store,
        AgentRoutingStore routing,
        IProjectStore projects,
        CancellationToken ct)
    {
        var routes = await RoutesNamingAsync(id, routing, projects, ct);
        if (routes.Count > 0)
        {
            var name = (await store.LoadAgentProfilesAsync(ct)).FirstOrDefault(p => p.Id == id)?.DisplayName ?? id;
            return TypedResults.BadRequest(AgentRouteReferences.RefusalText(name, "deleted", routes));
        }

        await store.DeleteAgentProfileAsync(id, ct);
        return TypedResults.Ok();
    }

    /// <summary>Why <paramref name="profile"/> cannot be saved, or null. Job templates are checked when the Helm values define any.</summary>
    private static string? ValidateAgentProfile(
        AgentProfile profile, IReadOnlyList<AgentProfile> profiles, IReadOnlyDictionary<string, string> toolsByKey)
    {
        if (string.IsNullOrWhiteSpace(profile.DisplayName))
            return "A display name is required.";
        var name = profile.DisplayName.Trim();
        var duplicate = profiles.FirstOrDefault(p => p.Id != profile.Id
            && string.Equals(p.DisplayName?.Trim(), name, StringComparison.OrdinalIgnoreCase));
        if (duplicate is not null)
            return $"Another agent profile is named '{duplicate.DisplayName}'.";
        if (string.IsNullOrWhiteSpace(profile.JobTemplate))
            return "A job template is required.";
        var duplicateServer = profile.McpServers
            .GroupBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicateServer is not null)
            return $"Two MCP servers are named '{duplicateServer.Key}'. Give each server its own name.";
        if (toolsByKey.Count == 0)
            return null;

        var key = profile.JobTemplateKey();
        if (!toolsByKey.TryGetValue(key, out var providerType))
            return $"Job template [{key}] does not exist in the Helm values (jobTemplates).";
        var tool = AgentToolCatalog.Find(providerType);
        if (tool is null)
            return AgentRouteResolver.NoToolText(key, profile);
        // Spec 056 DD16: Claude Code runs with exactly the named credential; auto is gone.
        if (ReferenceEquals(tool, AgentToolCatalog.ClaudeCode)
            && !ClaudeCodeAuthModes.IsKnown(profile.Settings?.GetValueOrDefault(ProviderSettingKeys.AuthMode)))
            return $"Auth mode must be {ClaudeCodeAuthModes.Subscription} or {ClaudeCodeAuthModes.ApiKey}.";
        return null;
    }

    private static async Task<IReadOnlyList<string>> RoutesNamingAsync(
        string profileId, AgentRoutingStore routing, IProjectStore projects, CancellationToken ct) =>
        AgentRouteReferences.Find(profileId, await routing.LoadAsync(ct), await projects.LoadAllTemplatesAsync(ct));

    // ── Quality gate configs ───────────────────────────────────────────────

    internal static async Task<IResult> GetQualityGateConfigs(
        IQualityGateConfigStore store, CancellationToken ct)
    {
        var configs = await store.LoadQualityGateConfigsAsync(ct);
        return TypedResults.Ok(configs);
    }

    internal static async Task<IResult> SaveQualityGateConfig(
        [FromBody] QualityGateConfiguration config,
        IQualityGateConfigStore store,
        CancellationToken ct)
    {
        if (QualityGateConfigValidator.Validate(config) is { IsValid: false } invalid)
            return TypedResults.BadRequest(invalid.ErrorMessage);

        return await SaveAsync(() => store.SaveQualityGateConfigAsync(config, ct));
    }

    internal static async Task<IResult> DeleteQualityGateConfig(
        string id,
        IQualityGateConfigStore store,
        CancellationToken ct)
    {
        await store.DeleteQualityGateConfigAsync(id, ct);
        return TypedResults.Ok();
    }

    // ── Reviewer configs ───────────────────────────────────────────────────

    internal static async Task<IResult> GetReviewerConfigs(
        IReviewerConfigStore store, CancellationToken ct)
    {
        var configs = await store.LoadReviewerConfigsAsync(ct);
        return TypedResults.Ok(configs);
    }

    internal static async Task<IResult> SaveReviewerConfig(
        [FromBody] ReviewerConfiguration config,
        IReviewerConfigStore store,
        CancellationToken ct)
    {
        if (ReviewerConfigRules.Validate(config) is { } problem)
            return TypedResults.BadRequest(problem);

        return await SaveAsync(() => store.SaveReviewerConfigAsync(config, ct));
    }

    internal static async Task<IResult> DeleteReviewerConfig(
        string id,
        IReviewerConfigStore store,
        CancellationToken ct)
    {
        await store.DeleteReviewerConfigAsync(id, ct);
        return TypedResults.Ok();
    }

    internal static async Task<IResult> ResetReviewerConfigs(
        IReviewerConfigStore store, CancellationToken ct)
    {
        await store.ResetReviewerConfigsToDefaultAsync(ct);
        return TypedResults.Ok();
    }

    // ── Projects ───────────────────────────────────────────────────────────

    /// <summary>
    /// GET /api/config/projects
    /// Returns all projects with their templates joined in (Req 6.3a).
    /// Each project's TemplateIds are filled from its templates' own project, in TemplateOrder.
    /// Returning projects with empty template lists is a bug, not a simplification.
    /// </summary>
    internal static async Task<IResult> GetProjects(
        IProjectStore store, CancellationToken ct)
    {
        var projects = await store.LoadProjectsAsync(ct);
        return TypedResults.Ok(projects);
    }

    /// <summary>
    /// The save behind PUT /api/ui/settings/projects. Rejects overrides outside the range of the setting they override
    /// (400, one sentence per override), so a bad value never reaches the resolver, and a secret name a shell cannot
    /// read (400).
    /// </summary>
    internal static async Task<IResult> SaveProject(
        [FromBody] PipelineProject project,
        IConfigurationStore store,
        Ui.IUserAccess access,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(project.Name))
            return TypedResults.BadRequest("Name is required.");

        var errors = PipelineSettingsValidator.ValidateOverrides(project);
        if (errors.Count > 0)
            return TypedResults.BadRequest(string.Join(" ", errors));

        if (InvalidSecretName(project.Secrets) is { } invalid)
            return TypedResults.BadRequest(invalid);

        if (await ChangedEpicTrackerRefusalAsync(project, store, access, ct) is { } refused)
            return TypedResults.BadRequest(refused);

        return await SaveAsync(() => store.SaveProjectAsync(project, ct));
    }

    /// <summary>
    /// Why the project cannot have the epic tracker it names (spec 062), or null. Checked only when it changes, so an old
    /// missing or duplicate tracker does not block saving the rest of the project.
    /// </summary>
    private static async Task<string?> ChangedEpicTrackerRefusalAsync(
        PipelineProject project, IConfigurationStore store, Ui.IUserAccess access, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(project.EpicIssueProviderId))
            return null;
        var state = await ConnectionState.LoadAsync(store, ct);
        if (string.Equals(state.Project(project.Id)?.EpicIssueProviderId, project.EpicIssueProviderId, StringComparison.OrdinalIgnoreCase))
            return null;
        return ConnectionUseRules.Refusal(
                ConnectionField.EpicTracker, project.EpicIssueProviderId, project.Id, state.Connections, state.NamesFor(access))
            ?? EpicTrackerRules.EpicTrackerRefusal(project.EpicIssueProviderId, project.Id, state.Projects, state.Connections);
    }

    /// <summary>Deletes a project; its templates and its connections move to the Default project in the same save.</summary>
    internal static async Task<IResult> DeleteProject(
        string id,
        IConfigurationStore store,
        Ui.IUserAccess access,
        ConnectionLog log,
        CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        await store.DeleteProjectAsync(id, ct);
        LogMoved(state.Connections.Values.Where(c => ConnectionUseRules.IsOwnedBy(c, id)), WellKnownIds.DefaultProjectId, access, log);
        return TypedResults.Ok();
    }

    // ── Templates ──────────────────────────────────────────────────────────

    internal static Task<IResult> MoveTemplateFlat(
        [FromBody] MoveTemplateFlatRequest request,
        IConfigurationStore store,
        OpenWorkReader openWork,
        Ui.IUserAccess access,
        ConnectionLog log,
        CancellationToken ct)
        => MoveTemplateToProjectAsync(request, store, openWork, access, log, ct);

    internal static async Task<IResult> GetAllTemplates(
        IProjectStore projectStore,
        IDbContextFactory<PipelineDbContext> dbFactory,
        CancellationToken ct)
    {
        // Fetch all project IDs then load templates per project (reuses store deserialization logic)
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var projectIds = await db.Projects.AsNoTracking().Select(p => p.Id).ToListAsync(ct);
        var all = new List<PipelineJobTemplate>();
        foreach (var pid in projectIds)
        {
            var templates = await projectStore.LoadTemplatesForProjectAsync(pid.ToString(), ct);
            all.AddRange(templates);
        }
        return TypedResults.Ok(all);
    }

    internal static async Task<IResult> SaveTemplate(
        string projectId,
        [FromBody] PipelineJobTemplate template,
        IConfigurationStore store,
        TemplateSaveServices services,
        Ui.IUserAccess access,
        CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (state.Project(projectId) is not { } project)
            return TypedResults.NotFound($"Project {projectId} does not exist.");

        // Spec 053 req 10.4: a template of another project is not saved through this one (templates/move moves it).
        var stored = state.Templates.FirstOrDefault(t => t.Id == template.Id);
        if (stored is not null && !project.TemplateIds.Contains(template.Id))
            return TypedResults.NotFound($"Template {template.Id} is not in project {projectId}.");

        // Spec 053 req 3.5: repository rows follow the rules of the global rows.
        var bodyNamesRoutes = template.AgentRoutes is not null;
        var allProfiles = await services.Profiles.LoadAgentProfilesAsync(ct);
        var routeErrors = AgentRouteValidator.ValidateTemplateRoutes(
            template.AgentRoutes, allProfiles, services.JobTemplates.ToolsByKey());
        if (routeErrors.Count > 0)
            return TypedResults.BadRequest(string.Join("\n", routeErrors));

        // Spec 053 req 3.6: a body without routes keeps the stored ones, so a page that does not edit routes cannot drop
        // rows saved after it loaded; an empty dictionary clears them.
        if (template.AgentRoutes is null && stored?.AgentRoutes is not null)
            template = template with { AgentRoutes = stored.AgentRoutes };

        // Spec 062: only connections that exist, fit their field and are global or the project's own.
        var refused = ConnectionUseRules.TemplateRefusal(
                template, stored, projectId, project.Id, state.Connections, state.NamesFor(access))
            ?? TemplateBindingRules.Validate(
                template, project.Id, state.Templates, state.Projects, [.. state.Connections.Values],
                Connections.ProjectConnectionRules.MayName(state, access));
        if (refused is not null)
            return TypedResults.BadRequest(refused);

        if (InvalidSecretOrSetupStep(template) is { } invalid)
            return TypedResults.BadRequest(invalid);

        var result = await SaveAsync(() => store.SaveTemplateAsync(projectId, template, ct));
        // Spec 058 req 4.5: a save that names repository rows logs their models that are not on their tool's list.
        if (bodyNamesRoutes && result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
        {
            var saved = template;
            await services.UnlistedLog.LogAsync(
                (toolOf, lists) => AgentModelLists.Unlisted(saved.AgentRoutes, toolOf, lists), allProfiles, services.JobTemplates,
                saved.Id, ct);
        }
        return result;
    }

    /// <summary>The message for the first name in <paramref name="secrets"/> that <see cref="SecretNameRule"/> refuses, or null.</summary>
    private static string? InvalidSecretName(IReadOnlyDictionary<string, string>? secrets) =>
        secrets?.Keys.FirstOrDefault(name => !SecretNameRule.IsValid(name)) is { } invalid
            ? $"Secret name '{invalid}' is invalid; names must start with a letter or underscore and contain only letters, digits and underscores."
            : null;

    /// <summary>The first invalid secret name or setup step of <paramref name="template"/>, or null.</summary>
    private static string? InvalidSecretOrSetupStep(PipelineJobTemplate template)
    {
        // NOTE: [WARNING] No server-side check for duplicate secret keys. Because Secrets is a
        // Dictionary<string,string>, duplicate keys in the JSON payload are silently resolved by the
        // serializer (last value wins) rather than reported as a validation error. The prior UI guard
        // in RepoProviderSection.razor ("Duplicate key.") was removed and not reintroduced on the
        // template path. If the client-side guard in RepositorySettingsEditor.razor is bypassed,
        // users get no feedback about duplicates. Consider adding a duplicate-key check here.
        if (InvalidSecretName(template.Secrets) is { } invalidName)
            return invalidName;

        // Validate setup steps: each step must have both a name and a command. A JSON body can hold a null step.
        if (template.SetupSteps?.Any(step => step is null || string.IsNullOrWhiteSpace(step.Name) || string.IsNullOrWhiteSpace(step.Command)) == true)
            return "Each setup step must have a name and a command.";

        return null;
    }

    internal static async Task<IResult> DeleteTemplate(
        string projectId,
        string templateId,
        IProjectStore store,
        CancellationToken ct)
    {
        await store.DeleteTemplateAsync(projectId, new TemplateId(templateId), ct);
        return TypedResults.Ok();
    }

    /// <summary>
    /// Moves a template, and with it the connections it uses that belong to its project (<see cref="TemplateMove"/>). A
    /// template that is not stored answers 200 and changes nothing, as before.
    /// </summary>
    private static async Task<IResult> MoveTemplateToProjectAsync(
        MoveTemplateFlatRequest request, IConfigurationStore store, OpenWorkReader openWork, Ui.IUserAccess access, ConnectionLog log,
        CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (state.Project(request.TargetProjectId) is not { } target)
            return TypedResults.NotFound($"Project {request.TargetProjectId} does not exist.");

        var template = state.Templates.FirstOrDefault(t => t.Id == request.TemplateId);
        if (template is null || state.ProjectOf(template.Id) is not { } source || source.Id == target.Id)
            return TypedResults.Ok();

        var move = new TemplateMove(template, source.Id, target.Id, state);
        if (move.Refusal(await openWork.ReadAsync(ct), state.NamesFor(access)) is { } refused)
            return TypedResults.BadRequest(refused);

        await store.MoveTemplateAsync(source.Id, target.Id, new TemplateId(template.Id), ct);
        LogMoved(move.Connections, target.Id, access, log);
        return TypedResults.Ok();
    }

    private static void LogMoved(IEnumerable<ProviderConfig> connections, string projectId, Ui.IUserAccess access, ConnectionLog log)
    {
        foreach (var connection in connections)
            log.Change(connection, ConnectionLog.Moved, Ui.UiNotificationEndpoints.CurrentUser(access), projectId);
    }

    // ── Config import/export ───────────────────────────────────────────────

    /// <summary>
    /// GET /api/config/export
    /// Returns a JSON file download containing all config (providers, profiles, gate configs, etc.).
    /// Requires OperatorApiKey policy (042 Req 6.5, Tier 2) — agent-derived keys receive 403.
    ///
    /// Provider Settings and Secrets are exported UNREDACTED, matching the monolith endpoint this
    /// replaced. Export/import is a backup-and-restore path: <see cref="ImportConfigAsync"/> writes
    /// the bundle verbatim, so a redacted export would restore every credential as a mask string and
    /// silently break every provider. The 042 Req 6.4 redaction applies to the read endpoints
    /// (<c>GET /api/config/providers*</c>), which is where secrets must never surface — see
    /// <see cref="RedactProviderConfig"/>.
    ///
    /// The response therefore contains live credentials. It is guarded by the operator tier and the
    /// UI warns before download; treat the downloaded file as a secret.
    /// </summary>
    internal static async Task<IResult> ExportConfigAsync(
        IDbContextFactory<PipelineDbContext> dbFactory,
        CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        var bundle = new ConfigBundle
        {
            PipelineConfig = await LoadFirstEntityJson(db.PipelineConfig, e => e.Configuration, ct),
            ProviderConfigs = await db.ProviderConfigs.AsNoTracking().Select(e => new ProviderConfigDto
            {
                Id = e.Id,
                Kind = e.Kind,
                DisplayName = e.DisplayName,
                ProviderType = e.ProviderType,
                Enabled = e.Enabled,
                ProjectId = e.ProjectId,
                Configuration = e.Configuration
            }).ToListAsync(ct),
            AgentProfiles = await db.AgentProfiles.AsNoTracking().Select(e => new NamedConfigDto
            {
                Id = e.Id,
                Name = e.Name,
                Configuration = e.Configuration
            }).ToListAsync(ct),
            QualityGateConfigs = await db.QualityGateConfigs.AsNoTracking().Select(e => new NamedConfigDto
            {
                Id = e.Id,
                Name = e.Name,
                Configuration = e.Configuration
            }).ToListAsync(ct),
            ReviewerConfigs = await db.ReviewerConfigs.AsNoTracking().Select(e => new NamedConfigDto
            {
                Id = e.Id,
                Name = e.Name,
                Configuration = e.Configuration
            }).ToListAsync(ct),
            Projects = await db.Projects.AsNoTracking().Select(e => new ProjectDto
            {
                Id = e.Id,
                Name = e.Name,
                Enabled = e.Enabled,
                Description = e.Description,
                Settings = e.Settings
            }).ToListAsync(ct),
            JobTemplates = await db.PipelineJobTemplates.AsNoTracking().Select(e => new JobTemplateDto
            {
                Id = e.Id,
                ProjectId = e.ProjectId,
                Name = e.Name,
                Configuration = e.Configuration
            }).ToListAsync(ct),
            AgentRouting = await db.KeyValueStore.AsNoTracking()
                .Where(kv => kv.Key == AgentRouting.StorageKey)
                .Select(kv => kv.Value)
                .FirstOrDefaultAsync(ct),
            AgentCapacity = await db.KeyValueStore.AsNoTracking()
                .Where(kv => kv.Key == AgentCapacityLimits.StorageKey)
                .Select(kv => kv.Value)
                .FirstOrDefaultAsync(ct),
            UsageThresholds = await db.KeyValueStore.AsNoTracking()
                .Where(kv => kv.Key == CredentialUsageThresholds.StorageKey)
                .Select(kv => kv.Value)
                .FirstOrDefaultAsync(ct),
            NotificationTemplates = await db.KeyValueStore.AsNoTracking()
                .Where(kv => kv.Key == NotificationTemplateStore.StorageKey)
                .Select(kv => kv.Value)
                .FirstOrDefaultAsync(ct)
        };

        var json = JsonSerializer.Serialize(bundle, ExportOptions);
        return Results.File(
            System.Text.Encoding.UTF8.GetBytes(json),
            "application/json",
            "pipeline-config-export.json");
    }

    /// <summary>
    /// POST /api/config/import
    /// Accepts a JSON file upload (multipart/form-data, field name "file") containing the config
    /// bundle. Clears ALL existing config before inserting — operation is transactional.
    /// Requires OperatorApiKey policy (042 Req 6.5, Tier 2) — agent-derived keys receive 403.
    /// WARNING: This is destructive — run history and work items are preserved, but all config
    /// (providers, profiles, quality gate configs, reviewer configs, projects, templates, agent routing, notification
    /// templates) is erased.
    /// A stored project that the bundle also has is updated in place, so its work items keep it.
    /// An older bundle is converted inside the same transaction: the repository-settings move and the agent routing
    /// move (spec 053) run after the bundle is written, so no reader sees the old shapes, and a failed move rolls the
    /// whole import back. It holds <see cref="DatabaseStartupService.MigrationLockKey"/> throughout, so it cannot
    /// interleave with a replica's startup moves.
    /// </summary>
    internal static async Task<IResult> ImportConfigAsync(
        IFormFile file,
        IDbContextFactory<PipelineDbContext> dbFactory,
        IConfigurationStore configStore,
        IDistributedLockProvider lockProvider,
        JobTemplateStore jobTemplates,
        CancellationToken ct)
    {
        var toolsByKey = jobTemplates.ToolsByKey();
        var (bundle, error) = await ValidateAndDeserializeBundle(file, toolsByKey, ct);
        if (error is not null) return error;

        // The moves' lock is not reentrant, so the import takes it once and runs the moves without their own.
        await using var lockHandle = await lockProvider.AcquireAsync(DatabaseStartupService.MigrationLockKey, ct);
        AgentRoutingMoveSummary? moveSummary = null;

        // Obtain the execution strategy from a short-lived context that is properly disposed.
        // CreateDbContext() checks out a pooled slot — callers must dispose it to return the slot.
        // The lambda re-creates the DbContext on each retry attempt so the change-tracker
        // starts clean even if a previous attempt left partial state.
        // NOTE [WARNING]: If dbFactory.CreateDbContextAsync(ct) itself fails (e.g. pool exhausted or
        // transient error), the ExecuteAsync wrapper is never reached and the caller gets an unhandled
        // exception without benefit of the retry strategy. Because CreateExecutionStrategy() is a pure
        // in-memory call, an alternative is to obtain the strategy from inside the lambda (from the
        // same 'db' context) and remove this outer strategyCtx checkout entirely.
        // See Issue #2576 review findings (Correctness [WARNING], DotNetSpecialist [WARNING]).
        await using var strategyCtx = await dbFactory.CreateDbContextAsync(ct);
        var strategy = strategyCtx.Database.CreateExecutionStrategy();
        // Pass ct as the second argument so the ExecuteAsync overload can forward it to the retry
        // delay between attempts; without it a cancelled request cannot interrupt a retry wait
        // (up to maxRetryDelay:5s × maxRetryCount:3 = 15s of uninterruptible delay).
        await strategy.ExecuteAsync(async cancellationToken =>
        {
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);

            await ClearExistingConfig(db, cancellationToken);
            await ApplyBundle(db, bundle, cancellationToken);

            // Older bundles: repository settings move from the connections onto the templates, then label routing
            // becomes agent routing. Both are idempotent, so a bundle of this release passes through unchanged.
            await DatabaseStartupService.ApplyRepositorySettingsMigrationAsync(db, Log.Logger, cancellationToken);
            moveSummary = await AgentRoutingMove.RunAsync(db, toolsByKey, Log.Logger, cancellationToken);
            // Spec 056: a bundle from an earlier release can carry Claude profiles with authMode auto.
            await ClaudeAuthModeConversion.RunAsync(db, toolsByKey, Log.Logger, cancellationToken);
            await RoutingSwitchesMove.RunAsync(db, Log.Logger, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
        }, ct);

        // Invalidate config store caches after the raw DB write (bypasses the store layer).
        // This must run AFTER the ExecuteAsync wrapper so it fires exactly once on commit,
        // not inside the retry lambda where it could fire on a failed attempt before rollback.
        configStore.InvalidateCaches();
        if (moveSummary is not null)
            AgentRoutingMove.LogSummary(Log.Logger, moveSummary);

        return TypedResults.Ok(new ImportExportResult
        {
            Success = true,
            Message = $"Imported: {bundle.ProviderConfigs?.Count ?? 0} providers, " +
                      $"{bundle.AgentProfiles?.Count ?? 0} profiles, " +
                      $"{bundle.QualityGateConfigs?.Count ?? 0} quality gates, " +
                      $"{bundle.ReviewerConfigs?.Count ?? 0} reviewers, " +
                      $"{bundle.Projects?.Count ?? 0} projects, " +
                      $"{bundle.JobTemplates?.Count ?? 0} templates"
        });
    }

    /// <summary>
    /// Parts that every export has contained since the first release, also when they are empty. A JSON file without
    /// them is not an export. Parts added later (agent routing, capacity, thresholds, notification templates) must not
    /// be listed here: older bundles lack them.
    /// </summary>
    private static readonly string[] ExportParts = ["providerConfigs", "projects", "jobTemplates"];

    private static bool IsConfigExport(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && ExportParts.All(part => root.EnumerateObject().Any(p => string.Equals(p.Name, part, StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Deserializes and validates the uploaded config bundle.
    /// Returns a non-null <see cref="ConfigBundle"/> when successful (error is null),
    /// or a non-null <see cref="IResult"/> error when validation fails (bundle is a stub).
    /// </summary>
    // NOTE [WARNING]: The return type uses non-nullable ConfigBundle but returns a stub new ConfigBundle()
    // on every error path. The type system does not enforce that callers check 'error' before using
    // 'bundle'. If the null-guard at the call site (if (error is not null) return error) is ever removed
    // or bypassed, the import would proceed with an empty bundle, silently clearing all config and
    // inserting nothing. Consider returning (ConfigBundle? bundle, IResult? error) to force a null-check,
    // or using a discriminated union / exception to express the failure state unambiguously.
    // See Issue #3267 review findings (DotNetSpecialist [WARNING], Correctness [SUGGESTION]).
    private static async Task<(ConfigBundle bundle, IResult? error)> ValidateAndDeserializeBundle(
        IFormFile file,
        IReadOnlyDictionary<string, string> toolsByKey,
        CancellationToken ct)
    {
        if (file is null || file.Length == 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = "No file uploaded" }));

        ConfigBundle? bundle;
        try
        {
            using var stream = file.OpenReadStream();
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            // Every member of the bundle is optional, so any other JSON object would read as an empty bundle and erase everything.
            bundle = IsConfigExport(document.RootElement) ? document.Deserialize<ConfigBundle>(ImportOptions) : null;
        }
        // InvalidOperationException: reading a property name that is not valid text (a lone surrogate, non-UTF-8 bytes).
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid JSON: {ex.Message}" }));
        }

        if (bundle is null)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = "This file is not a configuration export. Nothing was changed." }));

        var settingsErrors = ValidateImportedSettings(bundle);
        if (settingsErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid settings: {string.Join(" ", settingsErrors)}" }));

        var routingErrors = ValidateImportedRouting(bundle, toolsByKey);
        if (routingErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid agent routing: {string.Join(" ", routingErrors)}" }));

        var capacityErrors = ValidateImportedCapacity(bundle);
        if (capacityErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid agent capacity: {string.Join(" ", capacityErrors)}" }));

        var thresholdErrors = ValidateImportedUsageThresholds(bundle);
        if (thresholdErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid usage thresholds: {string.Join(" ", thresholdErrors)}" }));

        var notificationTemplateErrors = ValidateImportedNotificationTemplates(bundle);
        if (notificationTemplateErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid notification templates: {string.Join(" ", notificationTemplateErrors)}" }));

        var qualityGateErrors = ValidateImportedQualityGates(bundle);
        if (qualityGateErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid quality gates: {string.Join(" ", qualityGateErrors)}" }));

        var reviewerErrors = ValidateImportedReviewers(bundle);
        if (reviewerErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid reviewers: {string.Join(" ", reviewerErrors)}" }));

        var secretAndSetupStepErrors = ValidateImportedSecretsAndSetupSteps(bundle);
        if (secretAndSetupStepErrors.Count > 0)
            return (new ConfigBundle(), TypedResults.BadRequest(new ImportExportResult { Success = false, Message = $"Invalid secrets or setup steps: {string.Join(" ", secretAndSetupStepErrors)}" }));

        return (bundle, null);
    }

    /// <summary>The problems with the bundle's usage thresholds of the Claude subscription; none when it has none.</summary>
    private static IReadOnlyList<string> ValidateImportedUsageThresholds(ConfigBundle bundle)
    {
        try
        {
            return CredentialUsageStore.ParseThresholds(bundle.UsageThresholds)?.Validate() ?? [];
        }
        catch (JsonException ex)
        {
            return [$"The usage thresholds cannot be read: {ex.Message}"];
        }
    }

    /// <summary>The problems with the bundle's notification template overrides; none when it has none.</summary>
    private static IReadOnlyList<string> ValidateImportedNotificationTemplates(ConfigBundle bundle)
    {
        try
        {
            var templates = NotificationTemplateStore.Deserialize(bundle.NotificationTemplates);
            return templates is null ? [] : Ui.UiNotificationEndpoints.ValidateTemplates(templates);
        }
        catch (JsonException ex)
        {
            return [$"The notification templates cannot be read: {ex.Message}"];
        }
    }

    /// <summary>
    /// The problems with the bundle's agent capacity limits (spec 057 req 6.5). A job template key this cluster does not
    /// have is not refused, so a bundle from another cluster imports; such a limit is ignored at dispatch.
    /// </summary>
    private static IReadOnlyList<string> ValidateImportedCapacity(ConfigBundle bundle)
    {
        try
        {
            return AgentCapacityStore.Deserialize(bundle.AgentCapacity) is { } limits
                ? AgentCapacityLimitsValidator.Validate(limits)
                : [];
        }
        catch (JsonException ex)
        {
            return [$"The agent capacity limits cannot be read: {ex.Message}"];
        }
    }

    /// <summary>
    /// The bundle's quality gates that cannot be read or that a save would refuse, each named. The gate is read with the
    /// options the store loads it with.
    /// </summary>
    private static List<string> ValidateImportedQualityGates(ConfigBundle bundle)
    {
        var errors = new List<string>();
        foreach (var dto in bundle.QualityGateConfigs ?? [])
        {
            if (dto is null)
            {
                errors.Add("A quality gate entry cannot be read: it is null.");
                continue;
            }

            var name = string.IsNullOrWhiteSpace(dto.Name) ? dto.Id.ToString() : dto.Name;
            try
            {
                var gate = string.IsNullOrWhiteSpace(dto.Configuration)
                    ? null
                    : JsonSerializer.Deserialize<QualityGateConfiguration>(dto.Configuration, PipelineJsonOptions.Lenient);
                if (gate is null)
                    errors.Add($"Quality gate '{name}' cannot be read: it has no configuration.");
                else if (QualityGateConfigValidator.Validate(gate) is { IsValid: false } invalid)
                    errors.Add($"Quality gate '{name}': {invalid.ErrorMessage}");
            }
            catch (JsonException ex)
            {
                errors.Add($"Quality gate '{name}' cannot be read: {ex.Message}");
            }
        }
        return errors;
    }

    /// <summary>
    /// The bundle's reviewers that cannot be read or that a save would refuse, each named. The reviewer is read with
    /// the options the store loads it with.
    /// </summary>
    private static List<string> ValidateImportedReviewers(ConfigBundle bundle)
    {
        var errors = new List<string>();
        foreach (var dto in bundle.ReviewerConfigs ?? [])
        {
            if (dto is null)
            {
                errors.Add("A reviewer entry cannot be read: it is null.");
                continue;
            }

            var name = string.IsNullOrWhiteSpace(dto.Name) ? dto.Id.ToString() : dto.Name;
            try
            {
                var reviewer = string.IsNullOrWhiteSpace(dto.Configuration)
                    ? null
                    : JsonSerializer.Deserialize<ReviewerConfiguration>(dto.Configuration, PipelineJsonOptions.Lenient);
                if (reviewer is null)
                    errors.Add($"Reviewer '{name}' cannot be read: it has no configuration.");
                else if (ReviewerConfigRules.Validate(reviewer) is { } problem)
                    errors.Add($"Reviewer '{name}': {problem}");
            }
            catch (JsonException ex)
            {
                errors.Add($"Reviewer '{name}' cannot be read: {ex.Message}");
            }
        }
        return errors;
    }

    /// <summary>
    /// The bundle's projects and templates that hold a secret name or a setup step which a save would refuse, each
    /// named. Each is read with the options the store loads it with. It runs after the settings and routing checks,
    /// which refuse project settings and template configurations that cannot be read.
    /// </summary>
    private static List<string> ValidateImportedSecretsAndSetupSteps(ConfigBundle bundle)
    {
        var errors = new List<string>();
        foreach (var project in bundle.Projects ?? [])
        {
            var settings = project.Settings is null
                ? null
                : JsonSerializer.Deserialize<PipelineProject>(project.Settings, PipelineJsonOptions.Default);
            if (InvalidSecretName(settings?.Secrets) is { } invalid)
                errors.Add($"Project '{project.Name}': {invalid}");
        }

        foreach (var dto in bundle.JobTemplates ?? [])
        {
            var template = string.IsNullOrWhiteSpace(dto.Configuration)
                ? null
                : JsonSerializer.Deserialize<PipelineJobTemplate>(dto.Configuration, PipelineJsonOptions.Lenient);
            if (template is not null && InvalidSecretOrSetupStep(template) is { } invalid)
                errors.Add($"Template '{dto.Name}': {invalid}");
        }

        return errors;
    }

    /// <summary>
    /// The routing problems in an import bundle (spec 053 req 7.12): its global table and its templates' repository rows.
    /// Only their shape is checked: task types, models, efforts when the tool is known, and that each route's profile is
    /// in the bundle. A job template this cluster does not have is not refused, so a bundle from another cluster imports;
    /// the Agent Profiles page flags it.
    /// </summary>
    private static List<string> ValidateImportedRouting(ConfigBundle bundle, IReadOnlyDictionary<string, string> toolsByKey)
    {
        AgentRouting? routing;
        try
        {
            routing = AgentRoutingStore.Deserialize(bundle.AgentRouting);
        }
        catch (JsonException ex)
        {
            return [$"The agent routing cannot be read: {ex.Message}"];
        }

        var errors = new List<string>();
        var templateRows = ImportedTemplateRows(bundle, errors);
        if (routing is null && templateRows.Count == 0)
            return errors;

        var profiles = ImportedProfiles(bundle);
        if (routing is not null)
            errors.AddRange(AgentRouteValidator.ValidateImport(routing, profiles, toolsByKey));
        foreach (var (name, rows) in templateRows)
        {
            errors.AddRange(AgentRouteValidator.ValidateImport(new AgentRouting { ByTaskType = rows }, profiles, toolsByKey)
                .Select(error => $"Template {name}: {error}"));
        }
        return errors;
    }

    /// <summary>The repository rows of the bundle's templates; a template whose configuration cannot be read adds an error.</summary>
    private static List<(string Name, IReadOnlyDictionary<WorkItemTaskType, AgentRoute> Rows)> ImportedTemplateRows(
        ConfigBundle bundle, List<string> errors)
    {
        var rows = new List<(string, IReadOnlyDictionary<WorkItemTaskType, AgentRoute>)>();
        foreach (var dto in bundle.JobTemplates ?? [])
        {
            if (string.IsNullOrWhiteSpace(dto.Configuration))
                continue;
            try
            {
                if (JsonSerializer.Deserialize<PipelineJobTemplate>(dto.Configuration, PipelineJsonOptions.Lenient)?.AgentRoutes is { Count: > 0 } routes)
                    rows.Add((dto.Name, routes));
            }
            catch (JsonException ex)
            {
                errors.Add($"Template {dto.Name} cannot be read: {ex.Message}");
            }
        }
        return rows;
    }

    /// <summary>The bundle's agent profiles that can be read.</summary>
    private static List<AgentProfile> ImportedProfiles(ConfigBundle bundle)
    {
        var profiles = new List<AgentProfile>();
        foreach (var configuration in (bundle.AgentProfiles ?? []).Select(dto => dto.Configuration))
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(configuration)
                    && JsonSerializer.Deserialize<AgentProfile>(configuration, PipelineJsonOptions.Lenient) is { } profile)
                    profiles.Add(profile);
            }
            catch (JsonException)
            {
                // A profile that cannot be read is not in the bundle for a route that names it.
            }
        }
        return profiles;
    }

    /// <summary>
    /// Removes the config rows that are written anew (providers, profiles, quality gates, reviewers,
    /// templates, and pipeline config) then flushes the deletes.
    /// Must be called inside the retry execution strategy lambda — <paramref name="ct"/> is the
    /// per-attempt cancellation token, not the outer request token.
    /// </summary>
    private static async Task ClearExistingConfig(PipelineDbContext db, CancellationToken ct)
    {
        // Clear existing config (not runs, consolidation data, or work items — those are preserved).
        // NOTE [WARNING]: db.PipelineConfig on a freshly created DbContext returns the change-tracker's
        // local cache, which is empty. RemoveRange(db.PipelineConfig) is therefore a no-op against
        // tracked state. Verify that EF Core translates RemoveRange(DbSet<T>) into a bulk DELETE SQL
        // statement rather than relying on tracked entities — if the delete only fires via tracked
        // state, rows are silently not deleted on retry attempts where the cache starts clean.
        // See Issue #2576 review findings (Correctness [WARNING], DotNetSpecialist [WARNING]).
        db.PipelineConfig.RemoveRange(db.PipelineConfig);
        db.ProviderConfigs.RemoveRange(db.ProviderConfigs);
        db.AgentProfiles.RemoveRange(db.AgentProfiles);
        db.QualityGateConfigs.RemoveRange(db.QualityGateConfigs);
        db.ReviewerConfigs.RemoveRange(db.ReviewerConfigs);
        // Projects stay: ApplyProjectsAsync updates them, because deleting a project clears it on its work items.
        db.PipelineJobTemplates.RemoveRange(db.PipelineJobTemplates);
        // Of the key-value rows only the routing table, the agent capacity limits, the usage thresholds and the
        // notification templates are configuration; loop state, credential pauses, usage readings and the rest stay.
        db.KeyValueStore.RemoveRange(db.KeyValueStore.Where(kv =>
            kv.Key == AgentRouting.StorageKey || kv.Key == AgentCapacityLimits.StorageKey
            || kv.Key == CredentialUsageThresholds.StorageKey || kv.Key == NotificationTemplateStore.StorageKey));
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Writes all entities from <paramref name="bundle"/> into <paramref name="db"/> then flushes
    /// them. Does not commit — the caller owns the transaction boundary.
    /// Must be called inside the retry execution strategy lambda — <paramref name="ct"/> is the
    /// per-attempt cancellation token, not the outer request token.
    /// </summary>
    private static async Task ApplyBundle(PipelineDbContext db, ConfigBundle bundle, CancellationToken ct)
    {
        if (bundle.PipelineConfig is not null)
        {
            db.PipelineConfig.Add(new PipelineConfigEntity
            {
                Id = Guid.NewGuid(),
                Configuration = bundle.PipelineConfig
            });
        }

        foreach (var p in bundle.ProviderConfigs ?? [])
        {
            db.ProviderConfigs.Add(new ProviderConfigEntity
            {
                Id = p.Id,
                Kind = p.Kind,
                DisplayName = p.DisplayName,
                ProviderType = p.ProviderType,
                Enabled = p.Enabled,
                ProjectId = p.ProjectId,
                Configuration = p.Configuration
            });
        }

        foreach (var a in bundle.AgentProfiles ?? [])
        {
            db.AgentProfiles.Add(new AgentProfileEntity
            {
                Id = a.Id,
                Name = a.Name,
                Configuration = a.Configuration
            });
        }

        foreach (var q in bundle.QualityGateConfigs ?? [])
        {
            db.QualityGateConfigs.Add(new QualityGateConfigEntity
            {
                Id = q.Id,
                Name = q.Name,
                Configuration = q.Configuration
            });
        }

        foreach (var r in bundle.ReviewerConfigs ?? [])
        {
            db.ReviewerConfigs.Add(new ReviewerConfigEntity
            {
                Id = r.Id,
                Name = r.Name,
                Configuration = r.Configuration
            });
        }

        await ApplyProjectsAsync(db, bundle.Projects ?? [], ct);

        foreach (var t in bundle.JobTemplates ?? [])
        {
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity
            {
                Id = t.Id,
                ProjectId = t.ProjectId,
                Name = t.Name,
                Configuration = t.Configuration
            });
        }

        // Validated before anything was cleared (ValidateImportedRouting); stored in this release's shape.
        if (AgentRoutingStore.Deserialize(bundle.AgentRouting) is { } routing)
        {
            var value = AgentRoutingStore.Serialize(routing);
            // Spec 061 req 1.3: a bundle from an earlier release has no switches; the move below sets them.
            if (!RoutingSwitchesMove.HasSwitches(bundle.AgentRouting))
                value = RoutingSwitchesMove.WithoutSwitches(value);
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentRouting.StorageKey, Value = value });
        }

        // Validated before anything was cleared (ValidateImportedCapacity). Keys this cluster does not deploy are kept.
        if (AgentCapacityStore.Deserialize(bundle.AgentCapacity) is { } capacity)
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentCapacityLimits.StorageKey, Value = AgentCapacityStore.Serialize(capacity) });

        // Validated before anything was cleared (ValidateImportedUsageThresholds). A bundle without them leaves the
        // defaults in force.
        if (CredentialUsageStore.ParseThresholds(bundle.UsageThresholds) is { } thresholds)
            db.KeyValueStore.Add(new KeyValueEntity { Key = CredentialUsageThresholds.StorageKey, Value = CredentialUsageStore.SerializeThresholds(thresholds) });

        // Validated before anything was cleared (ValidateImportedNotificationTemplates). A bundle without them leaves
        // no overrides.
        if (NotificationTemplateStore.Deserialize(bundle.NotificationTemplates) is { } notificationTemplates)
            db.KeyValueStore.Add(new KeyValueEntity { Key = NotificationTemplateStore.StorageKey, Value = NotificationTemplateStore.Serialize(notificationTemplates) });

        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// Writes the projects of the bundle: updates the stored ones in place, adds the new ones and deletes those the
    /// bundle does not have. A project that stays must not be deleted and inserted again: the foreign key of the work
    /// items is ON DELETE SET NULL, so every work item would lose its project. The caller saves.
    /// </summary>
    private static async Task ApplyProjectsAsync(PipelineDbContext db, IReadOnlyList<ProjectDto> projects, CancellationToken ct)
    {
        var missing = await db.Projects.ToDictionaryAsync(p => p.Id, ct);
        foreach (var project in projects)
        {
            if (!missing.Remove(project.Id, out var entity))
            {
                entity = new ProjectEntity { Id = project.Id };
                db.Projects.Add(entity);
            }

            entity.Name = project.Name;
            entity.Enabled = project.Enabled;
            entity.Description = project.Description;
            entity.Settings = project.Settings;
        }

        db.Projects.RemoveRange(missing.Values);
    }

    /// <summary>
    /// Runs a configuration save. The stores refuse an argument they cannot store, such as an ID that is not a GUID, with
    /// an ArgumentException: that is the caller's mistake, so it becomes a 400 with the store's message instead of a 500.
    /// </summary>
    private static async Task<IResult> SaveAsync(Func<Task> save)
    {
        try
        {
            await save();
            return TypedResults.Ok();
        }
        catch (ArgumentException ex)
        {
            return TypedResults.BadRequest(ex.Message);
        }
    }

    /// <summary>
    /// The settings problems in an import bundle: global settings or project overrides outside their range, or settings
    /// that cannot be read. An import replaces all configuration at once, so any problem rejects the whole bundle.
    /// </summary>
    private static List<string> ValidateImportedSettings(ConfigBundle bundle)
    {
        var errors = new List<string>();
        if (bundle.PipelineConfig is not null)
        {
            try
            {
                var config = JsonSerializer.Deserialize<PipelineConfiguration>(bundle.PipelineConfig, PipelineJsonOptions.Default);
                if (config is not null)
                    errors.AddRange(PipelineSettingsValidator.Validate(config));
            }
            catch (JsonException ex)
            {
                errors.Add($"The pipeline settings cannot be read: {ex.Message}");
            }
        }

        foreach (var project in bundle.Projects ?? [])
        {
            if (project.Settings is null)
                continue;
            try
            {
                var settings = JsonSerializer.Deserialize<PipelineProject>(project.Settings, PipelineJsonOptions.Default);
                if (settings is not null)
                    errors.AddRange(PipelineSettingsValidator.ValidateOverrides(settings).Select(error => $"Project '{project.Name}': {error}"));
            }
            catch (JsonException ex)
            {
                errors.Add($"Project '{project.Name}': its settings cannot be read: {ex.Message}");
            }
        }

        return errors;
    }

    private static async Task<string?> LoadFirstEntityJson<T>(
        Microsoft.EntityFrameworkCore.DbSet<T> dbSet,
        Func<T, string?> selector,
        CancellationToken ct) where T : class
    {
        var entity = await dbSet.AsNoTracking().FirstOrDefaultAsync(ct);
        return entity is null ? null : selector(entity);
    }

    // ── Secret redaction helper (Req 6.4a) ────────────────────────────────

    /// <summary>
    /// Returns a copy of the ProviderConfig with all Settings values replaced by "****".
    /// Key names are preserved; values are always masked.
    /// PUT accepts real values; GET never returns them.
    /// </summary>
    internal static ProviderConfig RedactProviderConfig(ProviderConfig config)
    {
        var redactedSettings = config.Settings is { Count: > 0 }
            ? config.Settings.ToDictionary(kv => kv.Key, _ => "****")
            : config.Settings;

        var redactedSecrets = config.Secrets is { Count: > 0 }
            ? config.Secrets.ToDictionary(kv => kv.Key, _ => "****")
            : config.Secrets;

        // ProviderConfig is a class (not a record), so manually construct the redacted copy.
        return new ProviderConfig
        {
            BlacklistedPaths = config.BlacklistedPaths,
            DisplayName = config.DisplayName,
            Id = config.Id,
            Kind = config.Kind,
            ProviderType = config.ProviderType,
            RepositoryRole = config.RepositoryRole,
            RequiredLabels = config.RequiredLabels,
            Secrets = redactedSecrets,
            Settings = redactedSettings,
            SetupSteps = config.SetupSteps,
            SteeringContent = config.SteeringContent,
            OwnerProjectId = config.OwnerProjectId
        };
    }
}

/// <summary>
/// Response shape for GET /api/config/projects — project plus its templates.

// ── DTOs for config import/export bundle ──────────────────────────────────────

/// <summary>
/// The full config bundle — serialized to/from JSON for export/import.
/// Same schema as the monolith's ConfigBundle so existing exports remain importable.
/// </summary>
public sealed class ConfigBundle
{
    public string? PipelineConfig { get; set; }
    public List<ProviderConfigDto>? ProviderConfigs { get; set; }
    public List<NamedConfigDto>? AgentProfiles { get; set; }
    public List<NamedConfigDto>? QualityGateConfigs { get; set; }
    public List<NamedConfigDto>? ReviewerConfigs { get; set; }
    public List<ProjectDto>? Projects { get; set; }
    public List<JobTemplateDto>? JobTemplates { get; set; }

    /// <summary>The global routing table as its stored JSON (spec 053); absent in older bundles, which the move converts.</summary>
    public string? AgentRouting { get; set; }

    /// <summary>The UI agent capacity limits as their stored JSON (spec 057); absent in older bundles (no UI limits).</summary>
    public string? AgentCapacity { get; set; }

    /// <summary>The usage thresholds of the Claude subscription as their stored JSON; absent in older bundles (defaults).</summary>
    public string? UsageThresholds { get; set; }

    /// <summary>The global notification template overrides as their stored JSON (spec 059); absent in older bundles (no overrides).</summary>
    public string? NotificationTemplates { get; set; }
}

/// <summary>Provider config row — Configuration is a serialized ProviderConfig JSON blob.</summary>
public sealed record ProviderConfigDto
{
    public Guid Id { get; init; }
    public ProviderKind Kind { get; init; }
    public string DisplayName { get; init; } = "";
    public string ProviderType { get; init; } = "";
    public bool Enabled { get; init; }

    /// <summary>The project that owns the connection (spec 062); null, or missing in an older bundle, means a global one.</summary>
    public Guid? ProjectId { get; init; }
    public string? Configuration { get; init; }
}

/// <summary>Generic named config row (agent profiles, quality gate configs, reviewer configs).</summary>
public sealed class NamedConfigDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public string? Configuration { get; set; }
}

/// <summary>Project row. Its templates are the job templates whose ProjectId points to it; a templateIds list in older bundles is ignored.</summary>
public sealed class ProjectDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
    public bool Enabled { get; set; }
    public string? Description { get; set; }
    public string? Settings { get; set; }
}

/// <summary>Pipeline job template row.</summary>
public sealed class JobTemplateDto
{
    public Guid Id { get; set; }
    public Guid ProjectId { get; set; }
    public string Name { get; set; } = "";
    public string? Configuration { get; set; }
}

/// <summary>Response body for POST /api/config/import.</summary>
public sealed class ImportExportResult
{
    public bool Success { get; init; }
    public required string Message { get; init; }
}

/// <summary>What a template save needs besides the store, as one service.</summary>
internal sealed record TemplateSaveServices(IAgentProfileStore Profiles, JobTemplateStore JobTemplates, Ui.UnlistedModelLog UnlistedLog);

/// <summary>Request body for POST /api/ui/settings/templates/move.</summary>
public sealed class MoveTemplateFlatRequest
{
    public required string SourceProjectId { get; init; }
    public required string TargetProjectId { get; init; }
    public required string TemplateId { get; init; }
}
