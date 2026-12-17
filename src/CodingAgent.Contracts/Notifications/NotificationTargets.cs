namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: the destination types.</summary>
public static class NotificationTargets
{
    public const string Teams = "teams";
    public const string Discord = "discord";
    public static readonly IReadOnlyList<string> All = [Teams, Discord];
}
