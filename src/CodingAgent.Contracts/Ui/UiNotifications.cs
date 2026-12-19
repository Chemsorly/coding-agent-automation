using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Contracts.Ui;

/// <summary>Spec 059 req 7.1: Settings → System → Notifications.</summary>
/// <param name="PublicUrl">The value of web.publicUrl (the cockpit's address for "Open run" links); null when not set.</param>
/// <param name="Templates">The global template overrides only, by event key; an event without an entry uses the built-in default.</param>
public sealed record UiNotificationSettings(
    string? PublicUrl,
    IReadOnlyList<UiGlobalDestination> Destinations,
    IReadOnlyDictionary<string, NotificationTemplate> Templates);

/// <summary>A destination from the Helm values. Never carries the URL.</summary>
/// <param name="Valid">False when the API skipped it at startup because its URL broke the rules (shown as "invalid URL").</param>
public sealed record UiGlobalDestination(
    string Name, string Type, string Host, IReadOnlyList<string> Events, bool Valid, UiDeliveryStatus? LastDelivery);

/// <summary>The last delivery to one destination (spec 059 req 7.3). Error is at most 300 characters and never holds a URL.</summary>
public sealed record UiDeliveryStatus(
    Guid? DestinationId, string? DestinationName, DateTimeOffset AttemptedAt, string Outcome, int? StatusCode,
    string? Error, DateTimeOffset? LastDeliveredAt);

public sealed record UiNotificationTestRequest(string DestinationName);

/// <summary>The answer of "Send test": whether it was delivered, and the sentence to show either way.</summary>
public sealed record UiNotificationTestResult(bool Success, int? StatusCode, string Message);
