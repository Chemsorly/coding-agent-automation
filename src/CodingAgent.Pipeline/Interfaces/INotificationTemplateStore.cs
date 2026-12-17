using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>Spec 059: stores the global notification template overrides.</summary>
public interface INotificationTemplateStore
{
    /// <summary>The global template overrides by event kind; empty when none are stored.</summary>
    Task<IReadOnlyDictionary<string, NotificationTemplate>> GetAsync(CancellationToken ct);

    /// <summary>Replaces all global template overrides.</summary>
    Task SaveAsync(IReadOnlyDictionary<string, NotificationTemplate> templates, CancellationToken ct);
}
