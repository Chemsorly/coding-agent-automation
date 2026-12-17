using CodingAgent.Pipeline.Models.Notifications;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>Spec 059: stores the last delivery result of each notification destination.</summary>
public interface INotificationDeliveryStatusStore
{
    /// <summary>Stores the result as the destination's last delivery; keeps the previous LastDeliveredAt unless this one was delivered.</summary>
    Task UpsertAsync(NotificationDeliveryResult result, CancellationToken ct);

    /// <summary>The stored last deliveries for <paramref name="destinationKeys"/>; keys without a readable row are left out.</summary>
    Task<IReadOnlyList<NotificationDeliveryRecord>> GetAsync(IReadOnlyCollection<string> destinationKeys, CancellationToken ct);
}
