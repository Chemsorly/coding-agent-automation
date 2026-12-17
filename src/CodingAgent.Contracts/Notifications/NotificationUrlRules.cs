using System.Text.RegularExpressions;

namespace CodingAgent.Contracts.Notifications;

/// <summary>The result of <see cref="NotificationUrlRules.Check"/>. Error never contains the URL.</summary>
public sealed record NotificationUrlCheck(bool Valid, string? Error, string Host, string? PostUrl);

/// <summary>Spec 059: validates Teams Workflows and Discord webhook URLs.</summary>
public static partial class NotificationUrlRules
{
    public const int MaxLength = 2048;

    private const string DiscordError = "the URL is not a Discord webhook URL (https://discord.com/api/webhooks/…).";
    private const string TeamsError =
        "the URL is not a Teams Workflows webhook URL (https://….api.powerplatform.com/…/workflows/…/triggers/…?…sig=…).";
    private const string RetiredTeamsError =
        "this is an old Workflows URL (retired 2025-11-30). Copy the current URL from the workflow's trigger.";

    public static NotificationUrlCheck Check(string type, string url)
    {
        ArgumentNullException.ThrowIfNull(type);
        url = (url ?? "").Trim();

        if (!NotificationTargets.All.Contains(type, StringComparer.Ordinal))
            return Invalid($"unknown type '{type}'.");
        if (url.Length > MaxLength)
            return Invalid($"the URL is longer than {MaxLength} characters.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return Invalid(type == NotificationTargets.Discord ? DiscordError : TeamsError);

        return type == NotificationTargets.Discord ? CheckDiscord(uri) : CheckTeams(uri);
    }

    private static NotificationUrlCheck CheckDiscord(Uri uri)
    {
        var host = uri.Host;
        var knownHost = host is "discord.com" or "discordapp.com" or "ptb.discord.com" or "canary.discord.com";

        if (uri.Scheme != "https" || !knownHost || !uri.IsDefaultPort
            || uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "")
            return Invalid(DiscordError);

        var match = DiscordPathPattern().Match(uri.AbsolutePath);
        if (!match.Success)
            return Invalid(DiscordError);

        var id = match.Groups["id"].Value;
        var token = match.Groups["token"].Value;
        return new NotificationUrlCheck(
            true,
            null,
            host,
            $"https://discord.com/api/v10/webhooks/{id}/{token}?wait=true");
    }

    private static NotificationUrlCheck CheckTeams(Uri uri)
    {
        var host = uri.Host;
        if (host == "logic.azure.com" || host.EndsWith(".logic.azure.com", StringComparison.Ordinal))
            return Invalid(RetiredTeamsError);

        if (uri.Scheme != "https" || !host.EndsWith(".api.powerplatform.com", StringComparison.Ordinal)
            || !uri.IsDefaultPort || uri.UserInfo != "" || uri.Fragment != ""
            || !uri.AbsolutePath.Contains("/workflows/", StringComparison.Ordinal)
            || !uri.AbsolutePath.Contains("/triggers/", StringComparison.Ordinal)
            || !HasSignature(uri.Query))
            return Invalid(TeamsError);

        return new NotificationUrlCheck(true, null, host, uri.AbsoluteUri);
    }

    private static bool HasSignature(string query)
    {
        foreach (var part in query.TrimStart('?').Split('&'))
        {
            if (part.StartsWith("sig=", StringComparison.Ordinal) && part.Length > 4)
                return true;
        }
        return false;
    }

    private static NotificationUrlCheck Invalid(string error) => new(false, error, "", null);

    [GeneratedRegex(@"^/api(?:/v[0-9]{1,2})?/webhooks/(?<id>[0-9]{17,20})/(?<token>[A-Za-z0-9_-]+)\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex DiscordPathPattern();
}
