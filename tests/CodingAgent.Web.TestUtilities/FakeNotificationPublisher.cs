using System.Collections.Concurrent;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models.Notifications;

namespace CodingAgent.Web.TestUtilities;

/// <summary>Records every published notification. Thread-safe, for the race tests.</summary>
public sealed class FakeNotificationPublisher : INotificationPublisher
{
    private readonly ConcurrentQueue<NotificationEvent> _events = new();

    /// <summary>The published events, in publish order.</summary>
    public IReadOnlyList<NotificationEvent> Events => _events.ToArray();

    public void Publish(NotificationEvent notification) => _events.Enqueue(notification);
}
