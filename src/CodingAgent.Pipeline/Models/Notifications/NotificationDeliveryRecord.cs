namespace CodingAgent.Pipeline.Models.Notifications;

/// <summary>Spec 059: the stored last delivery of one destination.</summary>
public sealed record NotificationDeliveryRecord(string Key, DateTimeOffset AttemptedAt, string Outcome, int? StatusCode, string? Error, DateTimeOffset? LastDeliveredAt);
