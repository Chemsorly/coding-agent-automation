using System.Diagnostics;
using System.Text.Json;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api.Dispatch;

/// <summary>What <see cref="DispatchRouter.RouteAsync"/> found for a Pending item.</summary>
public enum DispatchRouteStatus
{
    /// <summary>The route resolved, its job template exists and its credential is available.</summary>
    Routed,

    /// <summary>The item cannot start now; the hold is recorded on it.</summary>
    Held,

    /// <summary>The item is not Pending (any more).</summary>
    NotPending,

    /// <summary>No such work item.</summary>
    NotFound,
}

/// <summary>The outcome of <see cref="DispatchRouter.RouteAsync"/>.</summary>
/// <param name="Status">What the router found.</param>
/// <param name="TemplateKey">The resolved job template key (normalized); null when no route resolved.</param>
/// <param name="Credential">The resolved credential; null when no route resolved or no tool is known.</param>
/// <param name="Template">The job template to dispatch under; set for <see cref="DispatchRouteStatus.Routed"/>.</param>
/// <param name="HoldReason">The hold reason (<see cref="HoldReasons"/>); set for <see cref="DispatchRouteStatus.Held"/>.</param>
/// <param name="HoldText">The hold text; set for <see cref="DispatchRouteStatus.Held"/>.</param>
/// <param name="FallbackCredential">Spec 061: the other route's first credential: the fallback's when the item stays on its main route (routed or
/// held), the main route's when it is routed to its fallback; null when the row has no usable fallback.</param>
/// <param name="Request">The item's stored request; set for <see cref="DispatchRouteStatus.Routed"/>.</param>
public sealed record DispatchRouteOutcome(
    DispatchRouteStatus Status,
    string? TemplateKey = null,
    string? Credential = null,
    JobTemplate? Template = null,
    string? HoldReason = null,
    string? HoldText = null,
    string? FallbackCredential = null,
    JobDistributionRequest? Request = null);

/// <summary>
/// Spec 056 DD2, DD12 (replaces spec 053's creation-time router and its D7): routes a Pending work item when it is
/// dispatched, before the agent start gate (D14). Resolution order is spec 053's (repository row, global task row,
/// global default); nothing picks a profile no route names (D4: no automatic fallback). An item that cannot start now is
/// held with its reason and text: <c>no_route</c> (also for an unreadable stored request), <c>profile_unavailable</c>,
/// <c>no_tool</c>, <c>no_template</c>, <c>credential_paused</c>. A resolved route is pinned on the item (selector,
/// credential, payload route and profile), also when the credential is paused, so the Scheduler's loop can skip by it.
/// </summary>
public sealed class DispatchRouter( // NOSONAR S107 — a DI singleton; each dependency is one store or clock the routing reads
    IDbContextFactory<PipelineDbContext> dbFactory,
    IAgentProfileStore profiles,
    AgentRoutingStore routing,
    IProjectStore templates,
    JobTemplateStore jobTemplates,
    CredentialPauseStore pauses,
    IOrchestratorRunService runs,
    TimeProvider time,
    Serilog.ILogger logger)
{
    private readonly Serilog.ILogger _log = LogStartup(logger.ForContext<DispatchRouter>(), jobTemplates);

    /// <summary>N14: a host without job templates knows no tools, so no credential is derived and no pause applies.</summary>
    private static Serilog.ILogger LogStartup(Serilog.ILogger log, JobTemplateStore jobTemplates)
    {
        if (jobTemplates.ToolsByKey().Count == 0)
            log.Warning("No job templates are configured: credentials cannot be derived, so credential pauses do not hold work");
        return log;
    }

    /// <summary>
    /// Routes the Pending item <paramref name="id"/> and records the result on it in one save: the pinned route, or the
    /// hold. Only values that changed are written, so a held item costs no write per cycle.
    /// </summary>
    public async Task<DispatchRouteOutcome> RouteAsync(Guid id, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var entity = await db.WorkItems.FirstOrDefaultAsync(w => w.Id == id, ct);
        if (entity is null)
            return new DispatchRouteOutcome(DispatchRouteStatus.NotFound);
        if (entity.Status != WorkItemStatus.Pending)
            return new DispatchRouteOutcome(DispatchRouteStatus.NotPending);

        var now = time.GetUtcNow();
        DispatchRouteOutcome outcome;
        Resolution? resolution = null;
        var newFallback = false;
        if (!WorkItemPayload.TryDeserialize(entity.Payload, out var request) || request is null)
        {
            outcome = new DispatchRouteOutcome(DispatchRouteStatus.Held,
                HoldReason: HoldReasons.NoRoute, HoldText: HoldTexts.UnreadableRequest);
        }
        else
        {
            resolution = await ResolveAsync(request, id, ct);
            if (resolution.Snapshot is not null)
                newFallback = PinRoute(entity, request, resolution);
            TagFallback(resolution);
            outcome = resolution.Outcome with { Request = request };
            // A hold text can carry configured names (a job template key, a profile name): no raw line breaks.
            if (outcome.HoldText is { } text)
                outcome = outcome with { HoldText = LogSanitizer.SanitizeForLog(text) };
        }

        if (outcome.Status == DispatchRouteStatus.Held)
            WorkItemHolds.Set(entity, outcome.HoldReason!, outcome.HoldText!, now);

        try
        {
            if (db.ChangeTracker.HasChanges())
                await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another dispatcher moved the item meanwhile; the next cycle reads it again.
            return new DispatchRouteOutcome(DispatchRouteStatus.NotPending);
        }

        CountFallback(newFallback, entity.TaskType, resolution);
        Annotate(outcome);
        if (outcome.Status == DispatchRouteStatus.Held)
        {
            _log.Debug("Work item {WorkItemId} ({IssueIdentifier}) held: {HoldReason} — {HoldText}",
                id, LogSanitizer.SanitizeForLog(entity.IssueIdentifier), outcome.HoldReason, outcome.HoldText);
        }
        return outcome;
    }

    /// <summary>
    /// Spec 056 DD12: what dispatch would do with <paramref name="request"/> now, without writing anything: the hold
    /// text, or null when it would start (limits aside).
    /// </summary>
    public async Task<string?> PreviewAsync(JobDistributionRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var resolution = await ResolveAsync(request, null, ct);
        return resolution.Outcome.Status == DispatchRouteStatus.Held
            ? LogSanitizer.SanitizeForLog(resolution.Outcome.HoldText)
            : null;
    }

    /// <summary>
    /// Sets the run's start to now. The run exists since its item was queued, so without this its duration contains the
    /// wait in the queue. Called directly before the agent Job is created: no agent writes to the run yet. A failure is
    /// logged and never stops the dispatch.
    /// </summary>
    public void MarkRunStarted(Guid id)
    {
        try
        {
            if (runs.GetRun(new RunId(id.ToString())) is not { } run)
                return;
            run.ResetStartedAt(time.GetUtcNow());
            runs.ReplaceRun(run);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not set the start time of run {RunId}: its duration will contain the wait in the queue", id);
        }
    }

    /// <summary>The result of resolving a request: the outcome, and the chosen route to pin when one resolved.</summary>
    /// <param name="FallbackFrom">The paused main credential when the item is routed to its fallback; null otherwise.</param>
    private sealed record Resolution(
        DispatchRouteOutcome Outcome,
        AgentRouteSnapshot? Snapshot,
        AgentProfile? Profile,
        string? TemplateKey,
        string? Credential,
        string? FallbackCredential,
        string? FallbackFrom = null);

    /// <summary>A resolved route (the main route or the row's fallback) and its credentials, main model first.</summary>
    private sealed record RouteCandidate(AgentRouteSnapshot Snapshot, AgentProfile Profile, IReadOnlyList<string> Credentials)
    {
        public string? Credential => Credentials.FirstOrDefault();
        public string TemplateKey => Profile.JobTemplateKey();
    }

    private async Task<Resolution> ResolveAsync(JobDistributionRequest request, Guid? workItemId, CancellationToken ct)
    {
        var template = await OwningTemplateAsync(request, ct);
        var table = await routing.LoadAsync(ct) ?? AgentRouting.Empty;
        var allProfiles = await profiles.LoadAgentProfilesAsync(ct);
        var toolsByKey = jobTemplates.ToolsByKey();

        var result = AgentRouteResolver.Resolve(request.TaskType, template, table, allProfiles, toolsByKey);
        if (result.IsRefused)
        {
            var text = result.RefusalReason == AgentRouteRefusalReason.NoRoute
                ? HoldTexts.NoRoute(request.TaskType)
                : result.RefusalText!;
            return new Resolution(
                new DispatchRouteOutcome(DispatchRouteStatus.Held, HoldReason: result.RefusalReason, HoldText: text),
                null, null, null, null, null);
        }

        if (workItemId is { } itemId && result.FallbackProblem is { } problem)
            _log.Debug("Fallback of {TaskType} work item {WorkItemId} cannot be used: {FallbackProblem}",
                request.TaskType, itemId, LogSanitizer.SanitizeForLog(problem));

        var toolsKnown = toolsByKey.Count > 0;
        var main = Candidate(result.Snapshot!, result.Profile!, toolsKnown);
        var fallback = result.Fallback is { } fb && result.FallbackProfile is { } fbProfile
            ? Candidate(fb, fbProfile, toolsKnown)
            : null;
        return await ChooseRouteAsync(main, fallback, ct);
    }

    /// <summary>
    /// Spec 061 req 3.1–3.3: the main route unless one of its credentials is paused; then the row's fallback when fallback
    /// routes are on and its credentials are available; else the item waits and the text names both pauses.
    /// </summary>
    private async Task<Resolution> ChooseRouteAsync(RouteCandidate main, RouteCandidate? fallback, CancellationToken ct)
    {
        var mainTemplate = jobTemplates.Resolve(JobTemplateStore.NormalizeLabels(main.TemplateKey));
        if (mainTemplate is null)
            return NoTemplate(main, fallback?.Credential);
        if (main.Credentials.Count == 0)
            return Routed(main, mainTemplate, fallback?.Credential);

        var paused = (await pauses.LoadAllAsync(ct)).ToDictionary(p => p.Credential, StringComparer.Ordinal);
        var mainPause = FirstPause(main, paused);
        if (mainPause is null)
            return Routed(main, mainTemplate, fallback?.Credential);
        if (fallback is null)
            return CredentialPaused(main, HoldTexts.CredentialPaused(mainPause), null);
        var fallbackPause = FirstPause(fallback, paused);
        if (fallbackPause is not null)
            return CredentialPaused(main, HoldTexts.CredentialPausedWithFallback(mainPause, fallbackPause), fallback.Credential);

        var chosen = fallback with
        {
            Snapshot = fallback.Snapshot with { IsFallback = true, FallbackReason = mainPause.Reason, FallbackFrom = mainPause.Credential },
        };
        var fallbackTemplate = jobTemplates.Resolve(JobTemplateStore.NormalizeLabels(chosen.TemplateKey));
        return fallbackTemplate is null
            ? NoTemplate(chosen, main.Credential)
            : Routed(chosen, fallbackTemplate, main.Credential) with { FallbackFrom = mainPause.Credential };
    }

    /// <summary>N14: a host without job templates knows no tools, so no credential is derived and no pause applies.</summary>
    private static RouteCandidate Candidate(AgentRouteSnapshot snapshot, AgentProfile profile, bool toolsKnown) =>
        new(snapshot, profile, toolsKnown ? AgentCredentials.ForSnapshot(snapshot, profile) : []);

    private static AgentCredentialPause? FirstPause(RouteCandidate route, IReadOnlyDictionary<string, AgentCredentialPause> paused)
    {
        foreach (var credential in route.Credentials)
        {
            if (paused.TryGetValue(credential, out var pause))
                return pause;
        }
        return null;
    }

    private static Resolution Routed(RouteCandidate route, JobTemplate jobTemplate, string? fallbackCredential) =>
        new(new DispatchRouteOutcome(DispatchRouteStatus.Routed, route.TemplateKey, route.Credential, jobTemplate,
                FallbackCredential: fallbackCredential),
            route.Snapshot, route.Profile, route.TemplateKey, route.Credential, fallbackCredential);

    private static Resolution NoTemplate(RouteCandidate route, string? fallbackCredential) =>
        new(new DispatchRouteOutcome(DispatchRouteStatus.Held, route.TemplateKey, route.Credential,
                HoldReason: HoldReasons.NoTemplate, HoldText: HoldTexts.NoTemplate(route.TemplateKey, route.Profile.DisplayName),
                FallbackCredential: fallbackCredential),
            route.Snapshot, route.Profile, route.TemplateKey, route.Credential, fallbackCredential);

    private static Resolution CredentialPaused(RouteCandidate route, string text, string? fallbackCredential) =>
        new(new DispatchRouteOutcome(DispatchRouteStatus.Held, route.TemplateKey, route.Credential,
                HoldReason: HoldReasons.CredentialPaused, HoldText: text, FallbackCredential: fallbackCredential),
            route.Snapshot, route.Profile, route.TemplateKey, route.Credential, fallbackCredential);

    /// <summary>
    /// Writes the resolved route on the item when it differs from the stored one (req 3.7: a route pinned by an earlier
    /// release is replaced), and on a new route updates the in-memory run's profile, model and effort (S2).
    /// </summary>
    private bool PinRoute(
        WorkItemEntity entity, JobDistributionRequest request, Resolution resolution)
    {
        var templateKey = resolution.TemplateKey!;
        var credential = resolution.Credential;
        var selector = JobTemplateStore.NormalizeLabels(templateKey);
        if (!string.Equals(entity.AgentSelector, selector, StringComparison.Ordinal))
            entity.AgentSelector = selector;
        if (!string.Equals(entity.Credential, credential, StringComparison.Ordinal))
            entity.Credential = credential;
        if (!string.Equals(entity.FallbackCredential, resolution.FallbackCredential, StringComparison.Ordinal))
            entity.FallbackCredential = resolution.FallbackCredential;

        var snapshot = resolution.Snapshot!;
        if (request.Route == snapshot
            && string.Equals(request.ResolvedProfileId, resolution.Profile!.Id, StringComparison.Ordinal)
            && string.Equals(request.AgentSelector, templateKey, StringComparison.Ordinal))
        {
            return false;
        }

        var routed = request with { Route = snapshot, ResolvedProfileId = resolution.Profile!.Id, AgentSelector = templateKey };
        entity.Payload = JsonSerializer.Serialize(WorkItemEntityBuilder.BuildMinimalPayload(routed), PipelineJsonOptions.Default);

        var routeSource = AgentRouteLabels.Source(snapshot.Source);
        if (snapshot.IsFallback && resolution.FallbackFrom is not null)
        {
            _log.ForContext("FallbackStage", PipelineTelemetry.RouteFallbackStages.Dispatch).Information(
                "Routed {TaskType} work item {WorkItemId} to fallback {AgentProfile} · {Model} · {Effort}: {FallbackFrom} paused ({FallbackReason}), {FallbackTo} available",
                request.TaskType, entity.Id, snapshot.ProfileName, snapshot.Model, snapshot.Effort, resolution.FallbackFrom,
                snapshot.FallbackReason, credential);
        }
        else
        {
            _log.Information(
                "Routed {TaskType} work item {WorkItemId} to {AgentProfile} · {Model} · {Effort} ({RouteSource}; job template {AgentSelector}, credential {Credential})",
                request.TaskType, entity.Id, snapshot.ProfileName, snapshot.Model, snapshot.Effort, routeSource,
                LogSanitizer.SanitizeForLog(selector), credential);
        }
        PipelineTelemetry.SetRouteAttributes(Activity.Current, snapshot.ProfileName, snapshot.Model, snapshot.Effort, routeSource);

        if (runs.GetRun(new RunId(entity.Id.ToString())) is { } run)
        {
            PipelineRunFactory.ApplyRoute(run, snapshot);
            runs.ReplaceRun(run);
        }

        return snapshot.IsFallback && resolution.FallbackFrom is not null;
    }

    /// <summary>Spec 061 req 7.2: marks the current span when the item was routed to its fallback.</summary>
    private static void TagFallback(Resolution resolution)
    {
        if (resolution is { Snapshot: { IsFallback: true } chosen, FallbackFrom: not null })
            PipelineTelemetry.SetRouteFallbackAttributes(Activity.Current, chosen.FallbackReason);
    }

    /// <summary>Spec 061 req 7.1: one count per item pinned to its fallback at dispatch.</summary>
    private static void CountFallback(bool pinnedNow, WorkItemTaskType taskType, Resolution? resolution)
    {
        if (pinnedNow && resolution is { Snapshot: { } route })
            PipelineTelemetry.RecordRouteFallback(taskType, PipelineTelemetry.RouteFallbackStages.Dispatch,
                route.FallbackReason ?? "unknown", resolution.FallbackFrom ?? "unknown", resolution.Credential ?? "unknown");
    }

    private static void Annotate(DispatchRouteOutcome outcome)
    {
        var activity = Activity.Current;
        if (activity is null)
            return;
        if (outcome.Credential is not null)
            activity.SetTag(PipelineTelemetry.CredentialAttributes.Credential, outcome.Credential);
        if (outcome.Status == DispatchRouteStatus.Held)
        {
            activity.SetTag(PipelineTelemetry.CredentialAttributes.HoldReason, outcome.HoldReason);
            activity.SetTag(PipelineTelemetry.CredentialAttributes.HoldText, outcome.HoldText);
        }
    }

    /// <summary>
    /// Spec 053 req 4.3: the template that triggered a consolidation; for every other task type the template that owns
    /// the work item's repository, the enabled one first. Null applies the global rows only.
    /// </summary>
    private async Task<PipelineJobTemplate?> OwningTemplateAsync(JobDistributionRequest request, CancellationToken ct)
    {
        var all = await templates.LoadAllTemplatesAsync(ct);
        return request.TaskType == WorkItemTaskType.Consolidation
            ? all.FirstOrDefault(t => string.Equals(t.Id, request.ConsolidationTemplateId, StringComparison.Ordinal))
            : RepositorySettings.TemplateFor(request.RepoProviderConfigId, all);
    }
}

/// <summary>
/// Spec 056 DD7: the hold record of a Pending work item. Written only when the reason or the text changes;
/// <see cref="WorkItemEntity.HeldAt"/> stays while the same reason repeats.
/// </summary>
internal static class WorkItemHolds
{
    /// <summary>Records the hold on the tracked <paramref name="entity"/>; returns false when nothing changed.</summary>
    public static bool Set(WorkItemEntity entity, string reason, string text, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(entity);
        var cut = HoldTexts.Cut(text);
        if (string.Equals(entity.HoldReason, reason, StringComparison.Ordinal)
            && string.Equals(entity.HoldText, cut, StringComparison.Ordinal))
            return false;
        if (!string.Equals(entity.HoldReason, reason, StringComparison.Ordinal) || entity.HeldAt is null)
            entity.HeldAt = now;
        entity.HoldReason = reason;
        entity.HoldText = cut;
        return true;
    }

    /// <summary>Clears the hold of the tracked <paramref name="entity"/> (it was dispatched).</summary>
    public static void Clear(WorkItemEntity entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        if (entity.HoldReason is null && entity.HoldText is null && entity.HeldAt is null)
            return;
        entity.HoldReason = null;
        entity.HoldText = null;
        entity.HeldAt = null;
    }

    /// <summary>
    /// Records a hold found inside the agent start gate (spec 057 limits, the PVC gate) on item <paramref name="id"/>
    /// through <paramref name="db"/>. A concurrent change of the item is ignored: the next cycle records it again.
    /// </summary>
    /// <returns><c>true</c> when a changed hold was saved; <c>false</c> when nothing changed, the item is gone or not
    /// <c>Pending</c>, or the save met a <see cref="DbUpdateConcurrencyException"/>.</returns>
    public static async Task<bool> SetAsync(PipelineDbContext db, Guid id, string reason, string text, DateTimeOffset now, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var entity = await db.WorkItems.FirstOrDefaultAsync(w => w.Id == id, ct);
        if (entity is null || entity.Status != WorkItemStatus.Pending || !Set(entity, reason, text, now))
            return false;
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            // The item left Pending or was held by another replica; nothing to record.
            return false;
        }
    }
}
