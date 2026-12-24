namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: validates a project's notification destinations and template overrides.</summary>
public static class NotificationDestinationRules
{
    public const int MaxPerProject = 10, MaxNameLength = 50;

    /// <summary>The masked URL the UI sends back for a stored destination (same value as the API's UiSecretMask.Mask).</summary>
    public const string MaskedUrl = "****";

    /// <summary>The error texts for a project's notifications; empty when valid. Texts name destinations, never URLs.</summary>
    public static IReadOnlyList<string> Validate(ProjectNotifications notifications)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        var errors = new List<string>();
        IReadOnlyList<NotificationDestination> destinations = notifications.Destinations ?? [];
        IReadOnlyDictionary<string, NotificationTemplate> templates =
            notifications.Templates ?? new Dictionary<string, NotificationTemplate>();

        if (destinations.Count > MaxPerProject)
            errors.Add($"A project can have at most {MaxPerProject} destinations.");

        foreach (var destination in destinations)
            AddDestinationErrors(destination ?? new NotificationDestination(), errors);

        AddDuplicateNameErrors(destinations, errors);

        foreach (var (kind, template) in templates)
        {
            if (!NotificationEventKinds.ProjectEvents.Contains(kind, StringComparer.Ordinal))
                errors.Add($"Unknown event '{kind}'.");
            else
                errors.AddRange(NotificationTemplateRenderer.Validate(kind, template ?? new NotificationTemplate("", "")));
        }

        return errors;
    }

    private static void AddDestinationErrors(NotificationDestination destination, List<string> errors)
    {
        var name = destination.Name ?? "";
        if (string.IsNullOrWhiteSpace(name) || name.Length > MaxNameLength)
            errors.Add($"Destination '{name}': the name must be 1 to {MaxNameLength} characters.");

        if (!NotificationTargets.All.Contains(destination.Type, StringComparer.Ordinal))
            errors.Add($"Destination '{name}': unknown type '{destination.Type}'.");
        else if (destination.Url != MaskedUrl)
        {
            var check = NotificationUrlRules.Check(destination.Type, destination.Url);
            if (!check.Valid)
                errors.Add($"Destination '{name}': {check.Error}");
        }

        IReadOnlyList<string> events = destination.Events ?? [];
        if (events.Count == 0)
            errors.Add($"Destination '{name}': choose at least one event.");
        errors.AddRange(events
            .Where(evt => !NotificationEventKinds.ProjectEvents.Contains(evt, StringComparer.Ordinal))
            .Select(evt => $"Destination '{name}': unknown event '{evt}'."));
    }

    private static void AddDuplicateNameErrors(
        IReadOnlyList<NotificationDestination> destinations,
        List<string> errors)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var destinationItem in destinations)
        {
            var destination = destinationItem ?? new NotificationDestination();
            var name = destination.Name ?? "";
            var normalized = name.Trim();
            if (!seen.Add(normalized) && reported.Add(normalized))
                errors.Add($"Destination names must be unique: '{name}'.");
        }
    }
}
