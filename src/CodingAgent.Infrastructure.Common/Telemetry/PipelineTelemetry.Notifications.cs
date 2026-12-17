using System.Diagnostics.Metrics;

namespace CodingAgent.Pipeline.Telemetry;

public static partial class PipelineTelemetry
{
    // ── Notifications (spec 059) ─────────────────────────────────────────────────

    /// <summary>Counter: one per notification delivery to one destination, at its end. Tags: <c>event</c>, <c>target</c>, <c>scope</c>, <c>outcome</c>.</summary>
    public static readonly Counter<long> NotificationDeliveries;

    /// <summary>Counter: notifications not sent. Tags: <c>event</c>, <c>reason</c> (<c>queue_full</c>, <c>shutdown</c>).</summary>
    public static readonly Counter<long> NotificationsDropped;

    public static void RecordNotificationDelivery(string kind, string target, string scope, string outcome) =>
        NotificationDeliveries.Add(1,
            new KeyValuePair<string, object?>("event", kind),
            new KeyValuePair<string, object?>("target", target),
            new KeyValuePair<string, object?>("scope", scope),
            new KeyValuePair<string, object?>("outcome", outcome));

    public static void RecordNotificationDropped(string kind, string reason) =>
        NotificationsDropped.Add(1,
            new KeyValuePair<string, object?>("event", kind),
            new KeyValuePair<string, object?>("reason", reason));

    /// <summary>Span attributes of the <c>Notification.Deliver</c> span (spec 059 req 10.2).</summary>
    public static class NotificationAttributes
    {
        public const string Event = "notification.event";
        public const string Target = "notification.target";
        public const string Scope = "notification.scope";
        public const string Destination = "notification.destination";
        public const string Outcome = "notification.outcome";
        public const string Attempts = "notification.attempts";
    }
}
