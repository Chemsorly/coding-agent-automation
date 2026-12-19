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
