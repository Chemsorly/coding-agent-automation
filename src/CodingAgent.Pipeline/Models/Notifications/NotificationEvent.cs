using System.Diagnostics;

namespace CodingAgent.Pipeline.Models.Notifications;

/// <summary>Spec 059: one event to send. Values are placeholder values, already masked and cut.</summary>
public sealed record NotificationEvent
{
    /// <summary>One of NotificationEventKinds.</summary>
    public required string Kind { get; init; }
    /// <summary>The run's or triage's project; null for credential events or when unknown.</summary>
    public Guid? ProjectId { get; init; }
    /// <summary>Placeholder name → value, one entry for every placeholder of the kind.</summary>
    public required IReadOnlyDictionary<string, string> Values { get; init; }
    /// <summary>Cockpit path for the "Open …" button: "/runs/{id}", "/triage/{id}", "/settings?section=agent-credentials".</summary>
    public string? CockpitPath { get; init; }
    public DateTimeOffset OccurredAt { get; init; } = DateTimeOffset.UtcNow;
    /// <summary>The trace that published the event (Activity.Current at creation), parent of the delivery span.</summary>
    public ActivityContext ParentContext { get; init; }
    public string? RunId { get; init; }
    public Guid? TriageId { get; init; }
    public string? Credential { get; init; }
}
