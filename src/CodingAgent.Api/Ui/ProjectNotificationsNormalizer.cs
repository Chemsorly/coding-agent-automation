using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Api.Ui;

/// <summary>Spec 059 req 3.1: the server, not the page, sets each destination's Id and Host.</summary>
internal static class ProjectNotificationsNormalizer
{
    /// <summary>
    /// A new Guid for an empty or repeated Id; Host from the URL (<see cref="NotificationUrlRules.Check"/>).
    /// Call it only on validated notifications.
    /// </summary>
    public static ProjectNotifications Normalize(ProjectNotifications notifications)
    {
        ArgumentNullException.ThrowIfNull(notifications);
        var used = new HashSet<Guid>();
        var destinations = new List<NotificationDestination>();
        foreach (var item in notifications.Destinations ?? [])
        {
            var destination = item ?? new NotificationDestination();
            var id = destination.Id;
            if (id == Guid.Empty || !used.Add(id))
            {
                do
                {
                    id = Guid.NewGuid();
                }
                while (!used.Add(id));
            }
            var host = NotificationUrlRules.Check(destination.Type, destination.Url).Host;
            destinations.Add(destination with { Id = id, Host = host });
        }
        return notifications with { Destinations = destinations };
    }
}
