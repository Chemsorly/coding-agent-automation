namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: one webhook target of a project (or, built from Helm values, a global one).</summary>
public sealed record NotificationDestination
{
    public Guid Id { get; init; }
    public string Name { get; init; } = "";
    /// <summary>One of <see cref="NotificationTargets.All"/>.</summary>
    public string Type { get; init; } = "";
    /// <summary>The webhook URL. A secret: the token or signature is part of it.</summary>
    public string Url { get; init; } = "";
    /// <summary>The URL's host, derived on save; not secret.</summary>
    public string Host { get; init; } = "";
    public IReadOnlyList<string> Events { get; init; } = [];
    public bool Enabled { get; init; } = true;
}
