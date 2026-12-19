using System.Globalization;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline.Interfaces;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace CodingAgent.Api.Ui;

/// <summary>
/// Spec 059 req 7: Settings → System → Notifications. Global destinations come from the Helm values; the global
/// admin can read them, send a test message and edit the global template overrides. No response carries a destination
/// URL.
/// </summary>
internal static class UiNotificationEndpoints
{
    public static RouteGroupBuilder MapUiNotificationEndpoints(this RouteGroupBuilder settings)
    {
        settings.MapGet("/notifications", GetNotifications);
        settings.MapPut("/notifications/templates", SaveTemplates);
        settings.MapPost("/notifications/test", SendTest);
        return settings;
    }

    /// <summary>Spec 059 req 7.2–7.4: the project page's Notifications tab; admin on the project.</summary>
    public static RouteGroupBuilder MapUiProjectNotificationEndpoints(this RouteGroupBuilder projectAdmin)
    {
        projectAdmin.MapGet("/projects/{projectId}/notifications/status", GetProjectStatus);
        projectAdmin.MapPost("/projects/{projectId}/notifications/test", SendProjectTest);
        return projectAdmin;
    }

    /// <summary>
    /// GET /api/ui/settings/notifications — the public URL, the global destinations of the Helm values (name, type,
    /// host, events, validity and last delivery; never the URL) and the stored global template overrides.
    /// </summary>
    internal static async Task<IResult> GetNotifications(
        GlobalNotificationDestinations globals,
        IOptions<NotificationOptions> options,
        INotificationTemplateStore templates,
        INotificationDeliveryStatusStore statuses,
        CancellationToken ct)
    {
        var validByName = globals.Valid.ToDictionary(d => d.Name, StringComparer.Ordinal);
        var keys = globals.Valid.Select(d => NotificationDeliveryKeys.Global(d.Name)).ToList();
        var records = (await statuses.GetAsync(keys, ct)).ToDictionary(r => r.Key, StringComparer.Ordinal);

        var destinations = new List<UiGlobalDestination>();
        foreach (var rawEntry in options.Value.Destinations ?? [])
        {
            var entry = rawEntry ?? new GlobalDestinationOptions();
            var name = entry.Name ?? "";
            var valid = validByName.TryGetValue(name, out var destination);
            var lastDelivery = valid && records.TryGetValue(NotificationDeliveryKeys.Global(name), out var record)
                ? new UiDeliveryStatus(null, name, record.AttemptedAt, record.Outcome, record.StatusCode, record.Error, record.LastDeliveredAt)
                : null;
            destinations.Add(new UiGlobalDestination(
                name,
                entry.Type ?? "",
                valid ? destination!.Host : "",
                (entry.Events ?? []).ToArray(),
                valid,
                lastDelivery));
        }

        var stored = await templates.GetAsync(ct);
        return TypedResults.Ok(new UiNotificationSettings(globals.PublicUrl, destinations, stored));
    }

    /// <summary>
    /// PUT /api/ui/settings/notifications/templates — replaces the global template overrides. Invalid templates are
    /// refused with one line per problem; an empty body removes every override.
    /// </summary>
    internal static async Task<IResult> SaveTemplates(
        [FromBody] Dictionary<string, NotificationTemplate>? body,
        INotificationTemplateStore templates,
        NotificationDeliveryService delivery,
        IUserAccess access,
        CancellationToken ct)
    {
        if (body is null)
            return TypedResults.BadRequest("The notification templates are missing.");

        var errors = ValidateTemplates(body);
        if (errors.Count > 0)
            return TypedResults.BadRequest(string.Join("\n", errors));

        await templates.SaveAsync(body, ct);
        delivery.InvalidateTemplateCache();
        Serilog.Log.Information(
            "Notification templates saved by {User}: {Count} overrides", CurrentUser(access), body.Count);
        return TypedResults.NoContent();
    }

    /// <summary>
    /// POST /api/ui/settings/notifications/test — sends the fixed test message to one valid global destination.
    /// An unknown or invalid destination is 404.
    /// </summary>
    internal static async Task<IResult> SendTest(
        [FromBody] UiNotificationTestRequest? body,
        GlobalNotificationDestinations globals,
        NotificationDeliveryService delivery,
        IUserAccess access,
        CancellationToken ct)
    {
        var name = body?.DestinationName;
        if (string.IsNullOrEmpty(name))
            return TypedResults.NotFound();

        var destination = globals.Valid.FirstOrDefault(d => string.Equals(d.Name, name, StringComparison.Ordinal));
        if (destination is null)
            return TypedResults.NotFound();

        var result = await delivery.SendTestAsync(destination, NotificationScopes.Global, null, CurrentUser(access), ct);
        return TypedResults.Ok(ToTestResult(result));
    }

    /// <summary>
    /// GET /api/ui/settings/projects/{projectId}/notifications/status — the stored destinations' last deliveries,
    /// in stored order; admin on the project. A missing project or a non-Guid id is 404.
    /// </summary>
    internal static async Task<IResult> GetProjectStatus(
        string projectId,
        IUserAccess access,
        IProjectStore store,
        INotificationDeliveryStatusStore statuses,
        CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        if (!Guid.TryParse(projectId, out var projectGuid))
            return TypedResults.NotFound();
        var project = await store.GetProjectByIdAsync(projectId, ct);
        if (project is null)
            return TypedResults.NotFound();

        var destinations = (project.Notifications?.Destinations ?? [])
            .Where(d => d is not null)
            .ToList();
        var keys = destinations.Select(d => NotificationDeliveryKeys.Project(projectGuid, d.Id)).ToList();
        var records = (await statuses.GetAsync(keys, ct)).ToDictionary(r => r.Key, StringComparer.Ordinal);
        var result = new List<UiDeliveryStatus>();
        foreach (var destination in destinations)
        {
            var key = NotificationDeliveryKeys.Project(projectGuid, destination.Id);
            if (records.TryGetValue(key, out var record))
                result.Add(new UiDeliveryStatus(
                    destination.Id,
                    destination.Name,
                    record.AttemptedAt,
                    record.Outcome,
                    record.StatusCode,
                    record.Error,
                    record.LastDeliveredAt));
        }
        return TypedResults.Ok<IReadOnlyList<UiDeliveryStatus>>(result);
    }

    /// <summary>
    /// POST /api/ui/settings/projects/{projectId}/notifications/test — sends the test message to the form's
    /// destination, resolving a masked URL only from this project's stored destination with the same Id.
    /// </summary>
    internal static async Task<IResult> SendProjectTest(
        string projectId,
        [FromBody] NotificationDestination draft,
        IUserAccess access,
        IProjectStore store,
        NotificationDeliveryService delivery,
        CancellationToken ct)
    {
        access.DemandAdminister(projectId);
        if (!Guid.TryParse(projectId, out var projectGuid))
            return TypedResults.NotFound();
        var project = await store.GetProjectByIdAsync(projectId, ct);
        if (project is null)
            return TypedResults.NotFound();
        if (draft is null)
            return TypedResults.BadRequest("The destination is missing.");

        var stored = draft.Id == Guid.Empty
            ? null
            : project.Notifications?.Destinations?.FirstOrDefault(d => d is not null && d.Id == draft.Id);
        var url = draft.Url == UiSecretMask.Mask ? stored?.Url : draft.Url;
        if (url is null)
            return TypedResults.BadRequest($"Destination '{draft.Name}': the URL must be entered again.");

        var errors = NotificationDestinationRules.Validate(new ProjectNotifications
        {
            Destinations = [draft with { Url = url, Events = NotificationEventKinds.ProjectEvents }],
        });
        if (errors.Count > 0)
            return TypedResults.BadRequest(string.Join(" ", errors));

        var destination = draft with { Url = url, Id = stored?.Id ?? Guid.Empty };
        var result = await delivery.SendTestAsync(destination, NotificationScopes.Project, projectGuid, CurrentUser(access), ct);
        return TypedResults.Ok(ToTestResult(result));
    }

    /// <summary>The problems with the global template overrides; none when all keys and texts are valid.</summary>
    internal static IReadOnlyList<string> ValidateTemplates(IReadOnlyDictionary<string, NotificationTemplate> templates)
    {
        var errors = new List<string>();
        foreach (var (kind, template) in templates.OrderBy(e => e.Key, StringComparer.Ordinal))
        {
            if (!NotificationEventKinds.All.Contains(kind, StringComparer.Ordinal))
            {
                errors.Add($"Unknown event '{kind}'.");
                continue;
            }
            errors.AddRange(NotificationTemplateRenderer.Validate(kind, template ?? new NotificationTemplate("", "")));
        }
        return errors;
    }

    /// <summary>Spec 059 req 7.4: the answer of "Send test". The message never contains the URL.</summary>
    internal static UiNotificationTestResult ToTestResult(NotificationSendResult result)
    {
        if (result.Outcome == NotificationOutcomes.Delivered)
            return new UiNotificationTestResult(true, result.StatusCode, "Test notification delivered.");

        var text = result.Outcome;
        if (result.StatusCode is { } statusCode)
            text += " " + statusCode.ToString(CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(result.Error))
            text += $" ({result.Error})";
        return new UiNotificationTestResult(false, result.StatusCode, $"Not delivered: {text}");
    }

    /// <summary>The signed-in user's sanitized name for logs and the "sent by" text.</summary>
    internal static string CurrentUser(IUserAccess access)
    {
        ArgumentNullException.ThrowIfNull(access);
        return LogSanitizer.SanitizeForLog(access.Username ?? access.Subject ?? "unknown");
    }
}
