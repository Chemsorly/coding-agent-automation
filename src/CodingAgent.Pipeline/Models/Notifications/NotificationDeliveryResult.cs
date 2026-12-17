namespace CodingAgent.Pipeline.Models.Notifications;

/// <summary>Spec 059: the result of one delivery attempt to one destination.</summary>
public sealed record NotificationDeliveryResult(string Key, DateTimeOffset AttemptedAt, string Outcome, int? StatusCode, string? Error);
