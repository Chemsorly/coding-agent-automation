using System.Diagnostics;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Api.Notifications;

/// <summary>Spec 059: resolves destinations, renders templates and sends notifications through the sender.</summary>
internal sealed class NotificationDeliveryService(
    GlobalNotificationDestinations globals,
    IProjectStore projects,
    INotificationTemplateStore templates,
    INotificationDeliveryStatusStore statuses,
    NotificationSender sender,
    TimeProvider time,
    Serilog.ILogger logger)
{
    public static readonly TimeSpan TemplateCacheDuration = TimeSpan.FromSeconds(30);

    private readonly Serilog.ILogger _log = logger.ForContext<NotificationDeliveryService>();
    private readonly object _templateLock = new();
    private CachedTemplates? _templateCache;
    private int _templateVersion;

    public async Task DeliverAsync(NotificationEvent notification, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notification);

        var targets = await ResolveTargetsAsync(notification, ct);
        if (targets.Count == 0)
            return;

        var cockpitUrl = CockpitUrl(notification);
        var values = BuildValues(notification, cockpitUrl);
        var links = BuildLinks(notification.Kind, values, cockpitUrl);

        foreach (var target in targets)
        {
            var template = await ResolveTemplateAsync(notification.Kind, target, ct);
            var rendered = NotificationTemplateRenderer.Render(template, values);
            var context = new SendContext(
                notification.Kind,
                target.Destination,
                target.Scope,
                target.Key,
                notification.ProjectId,
                notification.TriageId,
                notification.RunId,
                notification.Credential,
                values.GetValueOrDefault("project"),
                rendered,
                links,
                notification.OccurredAt,
                notification.ParentContext,
                SingleAttempt: false);
            await SendAndRecordAsync(context, ct);
        }
    }

    public Task<NotificationSendResult> SendTestAsync(NotificationDestination destination, string scope, Guid? projectId, string sentBy, CancellationToken ct)
        => SendTestCoreAsync(destination, scope, projectId, sentBy, ct);

    public void InvalidateTemplateCache()
    {
        lock (_templateLock)
        {
            _templateVersion++;
            _templateCache = null;
        }
    }

    private async Task<NotificationSendResult> SendTestCoreAsync(
        NotificationDestination destination,
        string scope,
        Guid? projectId,
        string sentBy,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destination);

        var check = NotificationUrlRules.Check(destination.Type, destination.Url);
        if (!check.Valid || check.PostUrl is null)
            return new NotificationSendResult(NotificationOutcomes.Rejected, null, 0, check.Error ?? "invalid URL");

        var template = new NotificationTemplate(
            "Test notification from Coding Agent",
            $"Sent by {sentBy} from the notification settings. If you can read this, the destination works.");
        var context = new SendContext(
            NotificationEventKinds.Test,
            destination,
            scope,
            TestKey(destination, scope, projectId),
            projectId,
            null,
            null,
            null,
            null,
            template,
            [],
            time.GetUtcNow(),
            Activity.Current?.Context ?? default,
            SingleAttempt: true);
        return await SendAndRecordAsync(context, ct);
    }

    private async Task<List<DeliveryTarget>> ResolveTargetsAsync(NotificationEvent notification, CancellationToken ct)
    {
        var targets = new List<DeliveryTarget>();
        foreach (var destination in globals.Valid)
        {
            if (destination.Events.Count == 0 || destination.Events.Contains(notification.Kind, StringComparer.Ordinal))
            {
                targets.Add(new DeliveryTarget(
                    destination,
                    NotificationScopes.Global,
                    NotificationDeliveryKeys.Global(destination.Name),
                    null));
            }
        }

        if (notification.ProjectId is not { } projectId
            || !NotificationEventKinds.ProjectEvents.Contains(notification.Kind, StringComparer.Ordinal))
            return targets;

        var project = await ReadProjectAsync(projectId, notification.Kind, ct);
        if (project?.Notifications is not { } projectNotifications)
            return targets;

        var projectTemplates = projectNotifications.Templates ?? new Dictionary<string, NotificationTemplate>();
        foreach (var destination in projectNotifications.Destinations ?? [])
        {
            if (!destination.Enabled || !destination.Events.Contains(notification.Kind, StringComparer.Ordinal))
                continue;
            targets.Add(new DeliveryTarget(
                destination,
                NotificationScopes.Project,
                NotificationDeliveryKeys.Project(projectId, destination.Id),
                projectTemplates));
        }
        return targets;
    }

    private async Task<PipelineProject?> ReadProjectAsync(Guid projectId, string kind, CancellationToken ct)
    {
        try
        {
            return await projects.GetProjectByIdAsync(new ProjectId(projectId.ToString("D")), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(
                ex,
                "Notification {NotificationEvent}: project {ProjectId} could not be read; only global destinations get it",
                kind,
                projectId);
            return null;
        }
    }

    private string CockpitUrl(NotificationEvent notification) =>
        globals.PublicUrl is { Length: > 0 } publicUrl && notification.CockpitPath is { Length: > 0 } path
            ? publicUrl + path
            : "";

    private static Dictionary<string, string> BuildValues(NotificationEvent notification, string cockpitUrl)
    {
        var values = new Dictionary<string, string>(notification.Values, StringComparer.Ordinal);
        switch (notification.Kind)
        {
            case NotificationEventKinds.RunFailed:
            case NotificationEventKinds.RunNeedsRefinement:
            case NotificationEventKinds.RunPrReady:
            case NotificationEventKinds.PlanReady:
                values["run.url"] = cockpitUrl;
                break;
            case NotificationEventKinds.TriageNeedsYou:
                values["triage.url"] = cockpitUrl;
                break;
        }
        return values;
    }

    private static List<NotificationLink> BuildLinks(
        string kind,
        IReadOnlyDictionary<string, string> values,
        string cockpitUrl)
    {
        var links = new List<NotificationLink>();
        switch (kind)
        {
            case NotificationEventKinds.RunFailed:
            case NotificationEventKinds.RunNeedsRefinement:
            case NotificationEventKinds.RunPrReady:
            case NotificationEventKinds.PlanReady:
                AddLink(links, "Open issue", values.GetValueOrDefault("issue.url"));
                AddLink(links, "Open PR", values.GetValueOrDefault("pr.url"));
                AddLink(links, "Open run", cockpitUrl);
                break;
            case NotificationEventKinds.TriageNeedsYou:
                AddLink(links, "Open triage", cockpitUrl);
                AddLink(links, "Open issue", values.GetValueOrDefault("issue.url"));
                break;
            case NotificationEventKinds.CredentialPaused:
            case NotificationEventKinds.CredentialResumed:
                AddLink(links, "Open credentials", cockpitUrl);
                break;
        }
        return links;
    }

    private static void AddLink(List<NotificationLink> links, string label, string? url)
    {
        if (!string.IsNullOrEmpty(url)
            && Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            links.Add(new NotificationLink(label, url));
    }

    private async Task<NotificationTemplate> ResolveTemplateAsync(string kind, DeliveryTarget target, CancellationToken ct)
    {
        if (target.Scope == NotificationScopes.Project
            && target.ProjectTemplates is not null
            && target.ProjectTemplates.TryGetValue(kind, out var projectTemplate))
            return projectTemplate;

        var overrides = await GetGlobalOverridesAsync(ct);
        if (overrides.TryGetValue(kind, out var globalTemplate))
            return globalTemplate;

        return NotificationTemplateCatalog.Defaults[kind];
    }

    private async Task<IReadOnlyDictionary<string, NotificationTemplate>> GetGlobalOverridesAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        int version;
        lock (_templateLock)
        {
            version = _templateVersion;
            if (_templateCache is { } cached && cached.ExpiresAt > now)
                return cached.Templates;
        }

        try
        {
            var loaded = await templates.GetAsync(ct);
            lock (_templateLock)
            {
                if (_templateVersion == version)
                    _templateCache = new CachedTemplates(loaded, time.GetUtcNow() + TemplateCacheDuration);
            }
            return loaded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Notification templates could not be read; the built-in templates are used");
            return new Dictionary<string, NotificationTemplate>(StringComparer.Ordinal);
        }
    }

    private static string? TestKey(NotificationDestination destination, string scope, Guid? projectId)
    {
        if (scope == NotificationScopes.Global)
            return NotificationDeliveryKeys.Global(destination.Name);
        if (scope == NotificationScopes.Project && projectId is { } id && destination.Id != Guid.Empty)
            return NotificationDeliveryKeys.Project(id, destination.Id);
        return null;
    }

    private async Task<NotificationSendResult> SendAndRecordAsync(SendContext context, CancellationToken ct)
    {
        var destination = context.Destination;
        var check = NotificationUrlRules.Check(destination.Type, destination.Url);
        if (!check.Valid || check.PostUrl is null)
        {
            var error = check.Error ?? "invalid URL";
            _log.Warning(
                "Notification destination {NotificationDestination} skipped: {Reason}",
                LogSanitizer.SanitizeForLog(destination.Name),
                error);
            return new NotificationSendResult(NotificationOutcomes.Rejected, null, 0, error);
        }

        var json = destination.Type == NotificationTargets.Discord
            ? DiscordPayloadBuilder.Build(context.Rendered, context.Kind, context.Links, context.OccurredAt)
            : TeamsPayloadBuilder.Build(context.Rendered, context.Kind, context.Links);

        using var activity = PipelineTelemetry.ActivitySource.StartActivity(
            "Notification.Deliver", ActivityKind.Internal, context.ParentContext);
        SetStartTags(activity, context);

        var sanitizedName = LogSanitizer.SanitizeForLog(destination.Name);
        NotificationSendResult result;
        try
        {
            result = await sender.SendAsync(
                context.Key ?? $"draft:{destination.Name}",
                destination.Type,
                check.PostUrl,
                json,
                context.SingleAttempt,
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = new NotificationSendResult(NotificationOutcomes.Failed, null, 0, "send error");
            _log.Warning( // NOSONAR S6667 — the exception text can contain the webhook URL, a secret; only its type is logged
                "Notification {NotificationEvent} to {NotificationDestination} failed: {ErrorType}",
                context.Kind,
                sanitizedName,
                ex.GetType().Name);
        }

        SetOutcomeTags(activity, result);
        PipelineTelemetry.RecordNotificationDelivery(context.Kind, destination.Type, context.Scope, result.Outcome);
        LogOutcome(context, result, sanitizedName);
        await StoreStatusAsync(context, result, sanitizedName, ct);
        return result;
    }

    private static void SetStartTags(Activity? activity, SendContext context)
    {
        if (activity is null)
            return;
        activity.SetTag(PipelineTelemetry.NotificationAttributes.Event, context.Kind);
        activity.SetTag(PipelineTelemetry.NotificationAttributes.Target, context.Destination.Type);
        activity.SetTag(PipelineTelemetry.NotificationAttributes.Scope, context.Scope);
        activity.SetTag(PipelineTelemetry.NotificationAttributes.Destination, context.Destination.Name);
        if (context.ProjectId is not null && !string.IsNullOrEmpty(context.ProjectName))
            activity.SetTag("pipeline.project_name", context.ProjectName);
    }

    private static void SetOutcomeTags(Activity? activity, NotificationSendResult result)
    {
        if (activity is null)
            return;
        activity.SetTag(PipelineTelemetry.NotificationAttributes.Outcome, result.Outcome);
        activity.SetTag(PipelineTelemetry.NotificationAttributes.Attempts, result.Attempts);
        if (result.StatusCode is { } statusCode)
            activity.SetTag("http.response.status_code", statusCode);
        if (result.Outcome != NotificationOutcomes.Delivered)
            activity.SetStatus(ActivityStatusCode.Error, result.Outcome);
    }

    private void LogOutcome(SendContext context, NotificationSendResult result, string sanitizedDestination)
    {
        var log = _log;
        if (context.ProjectId is { } projectId)
            log = log.ForContext("ProjectId", projectId);
        if (!string.IsNullOrEmpty(context.RunId))
            log = log.ForContext("RunId", context.RunId);
        if (context.TriageId is { } triageId)
            log = log.ForContext("TriageId", triageId);
        if (!string.IsNullOrEmpty(context.Credential))
            log = log.ForContext("Credential", context.Credential);

        if (result.Outcome == NotificationOutcomes.Delivered)
        {
            log.Information(
                "Notification {NotificationEvent} to {NotificationDestination} ({NotificationTarget}, {NotificationScope}): {NotificationOutcome} after {Attempts} attempt(s)",
                context.Kind,
                sanitizedDestination,
                context.Destination.Type,
                context.Scope,
                result.Outcome,
                result.Attempts);
            return;
        }

        log.Warning(
            "Notification {NotificationEvent} to {NotificationDestination} ({NotificationTarget}, {NotificationScope}): {NotificationOutcome} {StatusCode} {Reason} after {Attempts} attempt(s)",
            context.Kind,
            sanitizedDestination,
            context.Destination.Type,
            context.Scope,
            result.Outcome,
            result.StatusCode,
            result.Error,
            result.Attempts);
    }

    private async Task StoreStatusAsync(
        SendContext context,
        NotificationSendResult result,
        string sanitizedDestination,
        CancellationToken ct)
    {
        if (context.Key is null)
            return;
        try
        {
            await statuses.UpsertAsync(
                new NotificationDeliveryResult(
                    context.Key,
                    time.GetUtcNow(),
                    result.Outcome,
                    result.StatusCode,
                    result.Error),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(
                ex,
                "Last delivery of notification destination {NotificationDestination} could not be stored",
                sanitizedDestination);
        }
    }

    private sealed record DeliveryTarget(
        NotificationDestination Destination,
        string Scope,
        string? Key,
        IReadOnlyDictionary<string, NotificationTemplate>? ProjectTemplates);

    private sealed record CachedTemplates(
        IReadOnlyDictionary<string, NotificationTemplate> Templates,
        DateTimeOffset ExpiresAt);

    private sealed record SendContext(
        string Kind,
        NotificationDestination Destination,
        string Scope,
        string? Key,
        Guid? ProjectId,
        Guid? TriageId,
        string? RunId,
        string? Credential,
        string? ProjectName,
        NotificationTemplate Rendered,
        IReadOnlyList<NotificationLink> Links,
        DateTimeOffset OccurredAt,
        ActivityContext ParentContext,
        bool SingleAttempt);
}
