namespace CodingAgent.Api.Notifications;

/// <summary>Spec 059: the notification delivery settings (global destinations and the cockpit public URL).</summary>
internal sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    public List<GlobalDestinationOptions> Destinations { get; set; } = [];

    /// <summary>From WebUI:PublicUrl, not from this section (set in AddNotifications).</summary>
    public string? PublicUrl { get; set; }
}

/// <summary>Spec 059: one global destination entry from configuration.</summary>
internal sealed class GlobalDestinationOptions
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";
    public string Url { get; set; } = "";
    public List<string> Events { get; set; } = [];
}
