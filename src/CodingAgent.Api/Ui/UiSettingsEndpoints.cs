using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 051 2.1b: Settings on the UI surface, global admin only, except what a project admin edits on their project
/// page and repository pages (#3577): those handlers check admin on the project and keep the operator's fields
/// (<see cref="ProjectAdminEdits"/>). The handlers are the service surface's
/// (<see cref="ConfigEndpoints"/>), so validation is identical. Projects, templates and agent profiles go through
/// <see cref="UiSecretMask"/> (D4). Provider configs and their operations are in <see cref="UiProviderEndpoints"/>.
/// The config export stays unredacted (spec 051 Q1): it is the admin's backup and restore file.
/// </summary>
internal static class UiSettingsEndpoints
{
    internal const string FirstRunBannerDismissedKey = "first_run_banner_dismissed";

    public static RouteGroupBuilder MapUiSettingsEndpoints(this RouteGroupBuilder ui)
    {
        var group = ui.MapGroup("/settings").RequireAuthorization(UiPolicies.Admin);

        group.MapPut("/pipeline", SavePipelineConfig);

        group.MapGet("/agent-routing", GetAgentRouting);
        group.MapPut("/agent-routing", SaveAgentRouting);

        // Spec 057: Settings → Agents → Capacity.
        group.MapGet("/agent-capacity", GetAgentCapacity);
        group.MapPut("/agent-capacity", SaveAgentCapacity);

        group.MapGet("/agent-profiles", GetAgentProfiles);
        group.MapPut("/agent-profiles", SaveAgentProfile);
        group.MapDelete("/agent-profiles/{id}", ConfigEndpoints.DeleteAgentProfile);

        group.MapGet("/quality-gate-configs", ConfigEndpoints.GetQualityGateConfigs);
        group.MapPut("/quality-gate-configs", ConfigEndpoints.SaveQualityGateConfig);
        group.MapDelete("/quality-gate-configs/{id}", ConfigEndpoints.DeleteQualityGateConfig);

        group.MapGet("/reviewer-configs", ConfigEndpoints.GetReviewerConfigs);
        group.MapPut("/reviewer-configs", ConfigEndpoints.SaveReviewerConfig);
        group.MapDelete("/reviewer-configs/{id}", ConfigEndpoints.DeleteReviewerConfig);
        group.MapPost("/reviewer-configs/reset-to-defaults", ConfigEndpoints.ResetReviewerConfigs);

        group.MapGet("/projects", GetProjects);
        group.MapDelete("/projects/{id}", ConfigEndpoints.DeleteProject).RequireConnectionLock();

        group.MapGet("/templates", GetTemplates);
        group.MapPost("/templates/move", ConfigEndpoints.MoveTemplateFlat).RequireConnectionLock();
        group.MapDelete("/projects/{projectId}/templates/{templateId}", ConfigEndpoints.DeleteTemplate).RequireConnectionLock();

        group.MapGet("/export", ConfigEndpoints.ExportConfigAsync);
        group.MapPost("/import", ConfigEndpoints.ImportConfigAsync).RequireConnectionLock().DisableAntiforgery();

        group.MapGet("/first-run", GetFirstRun);
        group.MapPost("/first-run/dismiss", DismissFirstRunBanner);

        group.MapUiProviderEndpoints();

        // Spec 058: Settings → Agents → Routing → Model lists.
        group.MapUiModelListEndpoints();

        // Spec 059: Settings → System → Notifications.
        group.MapUiNotificationEndpoints();

        // #3577: the project page and the Behaviour card. The policy lets in any admin; the handler demands admin on
        // the project, and the global defaults are what the project page shows next to each override.
        var projectAdmin = ui.MapGroup("/settings").RequireAuthorization(UiPolicies.AnyAdmin);
        projectAdmin.MapGet("/pipeline", ConfigEndpoints.GetPipelineConfig);
        projectAdmin.MapGet("/projects/{id}", GetProjectById);
        projectAdmin.MapPut("/projects", SaveProject).RequireConnectionLock();
        projectAdmin.MapPut("/projects/{projectId}/templates", SaveTemplate).RequireConnectionLock();
        projectAdmin.MapUiProjectNotificationEndpoints();
        projectAdmin.MapUiProjectConnectionEndpoints();

        return group;
    }

    /// <summary>
    /// PUT /api/ui/settings/pipeline — saves the settings but keeps the stored loop fields: they are
    /// loop commands (spec 051 D11), and a settings page loaded before a Start or Stop would undo it.
    /// </summary>
    internal static async Task<IResult> SavePipelineConfig([FromBody] PipelineConfiguration config, IPipelineConfigStore store, CancellationToken ct)
    {
        var errors = PipelineSettingsValidator.Validate(config);
        if (errors.Count > 0)
            return TypedResults.BadRequest(string.Join(" ", errors));

        await store.UpdatePipelineConfigAsync(
            current => config with
            {
                ClosedLoopAutoStart = current.ClosedLoopAutoStart,
                LoopResumeRequestedAt = current.LoopResumeRequestedAt,
            },
            ct);
        return TypedResults.Ok();
    }

    /// <summary>GET /api/ui/settings/agent-routing — the global routing table, the profiles a route can name and their job templates.</summary>
    internal static async Task<IResult> GetAgentRouting(
        AgentRoutingStore routing, IAgentProfileStore profiles, JobTemplateStore templates, CredentialPauseStore pauses,
        AgentModelListStore modelLists, CancellationToken ct)
    {
        var toolsByKey = templates.ToolsByKey();
        // Spec 061 DD10: the page carries the pause text of every paused credential.
        var paused = (await pauses.LoadAllAsync(ct)).ToDictionary(p => p.Credential, StringComparer.Ordinal);
        var routingProfiles = (await profiles.LoadAgentProfilesAsync(ct))
            .OrderBy(p => p.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(p => new UiRoutingProfile(p.Id, p.DisplayName, ToolOf(p, toolsByKey), p.JobTemplateKey())
            {
                BaseCredential = AgentCredentials.For(p, toolsByKey),
            })
            .ToList();
        return TypedResults.Ok(new UiAgentRoutingPage(
            await routing.LoadAsync(ct) ?? AgentRouting.Empty, routingProfiles, JobTemplates(toolsByKey))
        {
            // Spec 058 req 1.5: the stored model list of each tool, for the pickers and the Model lists card.
            ModelLists = await modelLists.LoadAllAsync(ct),
            PausedCredentials = paused.ToDictionary(kv => kv.Key, kv => HoldTexts.CredentialPaused(kv.Value), StringComparer.Ordinal),
        });
    }

    /// <summary>
    /// PUT /api/ui/settings/agent-routing — replaces the global routing table (spec 053 req 2.6): every row is checked,
    /// and an invalid table is refused with one line per invalid row.
    /// </summary>
    internal static async Task<IResult> SaveAgentRouting( // NOSONAR S107 — minimal API handler; the parameters are bound by the framework
        [FromBody] AgentRouting? routing, AgentRoutingStore store, IAgentProfileStore profiles, JobTemplateStore templates,
        IDbContextFactory<PipelineDbContext> dbFactory, CredentialPauseStore pauses, UnlistedModelLog unlistedLog,
        CancellationToken ct)
    {
        var allProfiles = await profiles.LoadAgentProfilesAsync(ct);
        var errors = AgentRouteValidator.ValidateRouting(routing, allProfiles, templates.ToolsByKey());
        if (errors.Count > 0)
            return TypedResults.BadRequest(string.Join("\n", errors));

        await store.SaveAsync(routing!, ct);
        await ClearOperatorHoldsAsync(dbFactory, pauses, ct);
        // Spec 058 req 4.5: the API refuses no route for its model (D6); it logs the unlisted ones.
        await unlistedLog.LogAsync(
            (toolOf, lists) => AgentModelLists.Unlisted(routing!, toolOf, lists), allProfiles, templates, null, ct);
        return TypedResults.Ok();
    }

    /// <summary>
    /// GET /api/ui/settings/agent-capacity — spec 057 req 6.1: the running agents and the Helm, UI and effective limits,
    /// for all agents and per deployed job template.
    /// </summary>
    internal static async Task<IResult> GetAgentCapacity(Dispatch.AgentCapacityReader reader, CancellationToken ct) =>
        TypedResults.Ok(await reader.ReadPageAsync(ct));

    /// <summary>
    /// PUT /api/ui/settings/agent-capacity — spec 057 req 1.7, 6.3, 7.5, 8.3: replaces the UI limits. Invalid input is
    /// refused with one line per problem; keys of templates that are not deployed and 0 values are dropped; each
    /// changed value is logged with the user.
    /// </summary>
    internal static async Task<IResult> SaveAgentCapacity(
        [FromBody] AgentCapacityLimits? limits, AgentCapacityStore store, JobTemplateStore templates, IUserAccess access,
        CancellationToken ct)
    {
        if (limits is null)
            return TypedResults.BadRequest("The agent capacity limits are missing.");

        var errors = AgentCapacityLimitsValidator.Validate(limits);
        if (errors.Count > 0)
            return TypedResults.BadRequest(string.Join("\n", errors));

        var deployed = templates.ToolsByKey();
        var byTemplate = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var (key, value) in limits.MaxConcurrentByJobTemplate)
        {
            var normalized = AgentCapacityLimitsValidator.NormalizeKey(key);
            if (value > 0 && deployed.ContainsKey(normalized))
                byTemplate[normalized] = value;
        }
        var saved = new AgentCapacityLimits { MaxConcurrentAgents = limits.MaxConcurrentAgents, MaxConcurrentByJobTemplate = byTemplate };

        var old = await store.LoadAsync(ct);
        await store.SaveAsync(saved, ct);
        LogChanges(old, saved, access);
        return TypedResults.NoContent();
    }

    private static void LogChanges(AgentCapacityLimits old, AgentCapacityLimits saved, IUserAccess access)
    {
        var user = CodingAgent.Infrastructure.Common.LogSanitizer.SanitizeForLog(access.Username ?? access.Subject ?? "unknown");
        if (old.MaxConcurrentAgents != saved.MaxConcurrentAgents)
            LogChange("all", old.MaxConcurrentAgents, saved.MaxConcurrentAgents, user);
        foreach (var key in old.MaxConcurrentByJobTemplate.Keys.Union(saved.MaxConcurrentByJobTemplate.Keys, StringComparer.Ordinal))
        {
            var before = old.MaxConcurrentByJobTemplate.GetValueOrDefault(key);
            var after = saved.MaxConcurrentByJobTemplate.GetValueOrDefault(key);
            if (before != after)
                LogChange(CodingAgent.Infrastructure.Common.LogSanitizer.SanitizeForLog(key), before, after, user);
        }
    }

    private static void LogChange(string key, int before, int after, string user) =>
        Serilog.Log.Information("Agent capacity limit {Key} changed from {Old} to {New} by {User}", key, before, after, user);

    /// <summary>GET /api/ui/settings/agent-profiles — the profiles, MCP secrets masked, and the job templates they can run on.</summary>
    internal static async Task<IResult> GetAgentProfiles(IAgentProfileStore store, JobTemplateStore templates, CancellationToken ct) =>
        TypedResults.Ok(new UiAgentProfilesPage(
            (await store.LoadAgentProfilesAsync(ct)).Select(UiSecretMask.Redact).ToList(),
            JobTemplates(templates.ToolsByKey())));

    internal static async Task<IResult> SaveAgentProfile(
        [FromBody] AgentProfile profile, IAgentProfileStore store, JobTemplateStore templates, AgentRoutingStore routing,
        IProjectStore projects, CancellationToken ct)
    {
        var stored = (await store.LoadAgentProfilesAsync(ct)).FirstOrDefault(p => p.Id == profile.Id);
        var (restored, error) = UiSecretMask.Restore(profile, stored);
        return restored is null
            ? TypedResults.BadRequest(error)
            : await ConfigEndpoints.SaveAgentProfile(restored, store, templates, routing, projects, ct);
    }

    private static List<UiJobTemplate> JobTemplates(IReadOnlyDictionary<string, string> toolsByKey) =>
        toolsByKey
            .OrderBy(t => t.Key, StringComparer.Ordinal)
            .Select(t => new UiJobTemplate(t.Key, AgentToolCatalog.Find(t.Value)?.Id ?? ""))
            .ToList();

    private static string ToolOf(AgentProfile profile, IReadOnlyDictionary<string, string> toolsByKey) =>
        toolsByKey.TryGetValue(profile.JobTemplateKey(), out var providerType) ? AgentToolCatalog.Find(providerType)?.Id ?? "" : "";

    internal static async Task<IResult> GetProjects(IProjectStore store, CancellationToken ct) =>
        TypedResults.Ok((await store.LoadProjectsAsync(ct)).Select(UiSecretMask.Redact).ToList());

    /// <summary>GET /api/ui/settings/templates — the templates of every project by name, secrets masked.</summary>
    internal static async Task<IResult> GetTemplates(IProjectStore store, CancellationToken ct) =>
        TypedResults.Ok(TemplateOrder.ByName(await store.LoadAllTemplatesAsync(ct), t => t.Name, t => t.Id).Select(UiSecretMask.Redact).ToList());

    /// <summary>GET /api/ui/settings/projects/{id} — the project, secrets masked, for admin on it (#3577).</summary>
    internal static async Task<IResult> GetProjectById(string id, IUserAccess access, IProjectStore store, CancellationToken ct)
    {
        access.DemandAdminister(id);
        return await store.GetProjectByIdAsync(id, ct) is { } project
            ? TypedResults.Ok(UiSecretMask.Redact(project))
            : TypedResults.NotFound();
    }

    /// <summary>
    /// PUT /api/ui/settings/projects — admin on the project (#3577). A project admin only changes a stored project, and
    /// the operator's fields keep their stored values (<see cref="ProjectAdminEdits"/>). Project notification
    /// destinations and template overrides are validated on every save; destination Ids and Hosts are server-set.
    /// </summary>
    internal static async Task<IResult> SaveProject([FromBody] PipelineProject project, IUserAccess access, IConfigurationStore store, CancellationToken ct)
    {
        access.DemandAdminister(project.Id);
        var stored = await store.GetProjectByIdAsync(project.Id, ct);
        if (!access.IsGlobalAdmin)
        {
            if (stored is null)
                return TypedResults.NotFound();
            project = ProjectAdminEdits.Apply(stored, project);
        }

        var (restored, error) = UiSecretMask.Restore(project, stored);
        if (restored is null)
            return TypedResults.BadRequest(error);

        // Spec 059 req 3.3: destinations and template overrides are checked on every save; the server sets Id and Host.
        if (restored.Notifications is { } notifications)
        {
            var errors = NotificationDestinationRules.Validate(notifications);
            if (errors.Count > 0)
                return TypedResults.BadRequest(string.Join(" ", errors));
            restored = restored with { Notifications = ProjectNotificationsNormalizer.Normalize(notifications) };
        }

        return await ConfigEndpoints.SaveProject(restored, store, access, ct);
    }

    /// <summary>
    /// PUT /api/ui/settings/projects/{projectId}/templates — admin on the project (#3577). A project admin saves the
    /// Behaviour of a template already in that project (<see cref="ProjectAdminEdits"/>); a new template, or another
    /// project's (saving it here would move it here), is 404.
    /// </summary>
    internal static async Task<IResult> SaveTemplate( // NOSONAR S107 — minimal API handler; the parameters are bound by the framework
        string projectId, [FromBody] PipelineJobTemplate template, IUserAccess access, IConfigurationStore store,
        TemplateSaveServices services, IDbContextFactory<PipelineDbContext> dbFactory, CredentialPauseStore pauses, CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        var stored = (await store.LoadTemplatesForProjectAsync(projectId, ct)).FirstOrDefault(t => t.Id == template.Id);
        if (!access.IsGlobalAdmin)
        {
            if (stored is null)
                return TypedResults.NotFound();
            template = ProjectAdminEdits.Apply(stored, template,
                Connections.ProjectBindingService.OwnsRepositoryAndTracker(stored, projectId, await ConnectionState.LoadAsync(store, ct)));
        }

        // The pages send back the masked template they loaded: every **** keeps the stored value.
        var (restored, error) = UiSecretMask.Restore(template, stored);
        if (restored is null)
            return TypedResults.BadRequest(error);

        var result = await ConfigEndpoints.SaveTemplate(projectId, restored, store, services, access, ct);
        if (result is IStatusCodeHttpResult { StatusCode: >= 200 and < 300 })
            await ClearOperatorHoldsAsync(dbFactory, pauses, ct);
        return result;
    }

    /// <summary>
    /// Spec 056 DD7, req 3.8: a saved routing table (global, or a repository's rows on its template) applies to queued work
    /// at its next dispatch; held items lose their operator hold so they regain their place in the queue. Best effort: a
    /// failure leaves the holds, which the next dispatch attempt replaces.
    /// </summary>
    private static async Task ClearOperatorHoldsAsync(
        IDbContextFactory<PipelineDbContext> dbFactory, CredentialPauseStore pauses, CancellationToken ct)
    {
        try
        {
            // Spec 056 req 3.5(a): a credential that is still paused keeps its items waiting at the back.
            var paused = await pauses.PausedCredentialsAsync(ct);
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            var cleared = await PendingHoldResets.ClearOperatorHoldsAsync(db, ct, paused);
            if (cleared > 0)
                Serilog.Log.Information("Routing saved: cleared the holds of {HeldItems} waiting work items", cleared);
            // The saved table can move any queued item to another job template.
            await PendingHoldResets.ResetJobTemplatesAsync(db, onlyWithFallback: false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Serilog.Log.Warning(ex, "Routing saved, but the holds of waiting work items could not be cleared");
        }
    }

    /// <summary>GET /api/ui/settings/first-run — what the first-run banner needs.</summary>
    internal static async Task<IResult> GetFirstRun(IProjectStore projects, IKeyValueStore keyValues, CancellationToken ct) =>
        TypedResults.Ok(new UiFirstRunState(
            await projects.HasEnabledTemplatesAsync(ct),
            await keyValues.GetAsync(FirstRunBannerDismissedKey, ct) == "true"));

    internal static async Task<IResult> DismissFirstRunBanner(IKeyValueStore keyValues, CancellationToken ct)
    {
        await keyValues.SetAsync(FirstRunBannerDismissedKey, "true", ct);
        return TypedResults.Ok();
    }
}
