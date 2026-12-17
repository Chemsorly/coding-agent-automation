namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: the outcome values of one notification delivery attempt.</summary>
public static class NotificationOutcomes
{
    public const string Delivered = "delivered";
    public const string Failed = "failed";
    public const string Rejected = "rejected";
    public const string RateLimited = "rate_limited";
}
