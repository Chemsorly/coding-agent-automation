namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: a title template and a body template with {{placeholders}}.</summary>
public sealed record NotificationTemplate(string Title, string Body);
