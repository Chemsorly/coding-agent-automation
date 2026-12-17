using CodingAgent.Pipeline.Models.Notifications;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Spec 059: hands a notification to the sender. Must return at once and never throw: a fire point calls it after
/// it has won the state change, and the change must not depend on the notification.
/// </summary>
public interface INotificationPublisher
{
    void Publish(NotificationEvent notification);
}
