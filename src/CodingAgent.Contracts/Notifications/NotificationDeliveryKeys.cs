namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: the destination keys of notification delivery records.</summary>
public static class NotificationDeliveryKeys
{
    /// <summary>The last-delivery key of a global destination.</summary>
    public static string Global(string name) => $"global:{name}";

    /// <summary>The last-delivery key of a project destination.</summary>
    public static string Project(Guid projectId, Guid destinationId) => $"project:{projectId:D}:{destinationId:D}";
}
