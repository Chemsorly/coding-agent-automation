namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: a project's destinations and template overrides (project events only).</summary>
public sealed record ProjectNotifications
{
    public IReadOnlyList<NotificationDestination> Destinations { get; init; } = [];
    public IReadOnlyDictionary<string, NotificationTemplate> Templates { get; init; } =
        new Dictionary<string, NotificationTemplate>();
}
