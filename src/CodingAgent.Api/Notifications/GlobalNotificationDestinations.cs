using System.Text.RegularExpressions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Common;

namespace CodingAgent.Api.Notifications;

/// <summary>Spec 059: validates the global destinations from configuration and the cockpit public URL.</summary>
internal sealed partial class GlobalNotificationDestinations
{
    private readonly Serilog.ILogger _log;

    public IReadOnlyList<NotificationDestination> Valid { get; }
    public IReadOnlyList<string> InvalidNames { get; }
    public string? PublicUrl { get; }

    public GlobalNotificationDestinations(NotificationOptions options, Serilog.ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);
        _log = logger.ForContext<GlobalNotificationDestinations>();

        var valid = new List<NotificationDestination>();
        var invalid = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        var entries = options.Destinations ?? [];
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i] ?? new GlobalDestinationOptions();
            var name = entry.Name ?? "";
            var displayName = name.Length == 0 ? $"#{i}" : name;
            var reason = Validate(entry, name, seen, out var destination);
            if (reason is not null)
            {
                _log.Error(
                    "Notification destination {NotificationDestination} skipped: {Reason}",
                    LogSanitizer.SanitizeForLog(displayName),
                    reason);
                invalid.Add(displayName);
                continue;
            }
            valid.Add(destination!);
        }

        Valid = valid;
        InvalidNames = invalid;
        PublicUrl = ResolvePublicUrl(options.PublicUrl);
    }

    private static string? Validate(
        GlobalDestinationOptions entry,
        string name,
        HashSet<string> seen,
        out NotificationDestination? destination)
    {
        destination = null;
        if (!NamePattern().IsMatch(name))
            return "the name must be 1 to 40 characters of a-z, 0-9 and -";
        if (!seen.Add(name))
            return "the name is used twice";

        var type = entry.Type ?? "";
        if (!NotificationTargets.All.Contains(type, StringComparer.Ordinal))
            return $"unknown type '{type}'";

        var events = entry.Events ?? [];
        foreach (var evt in events)
        {
            if (!NotificationEventKinds.All.Contains(evt, StringComparer.Ordinal))
                return $"unknown event '{evt}'";
        }

        var url = (entry.Url ?? "").Trim();
        if (url.Length == 0)
            return "the URL is missing";

        var check = NotificationUrlRules.Check(type, url);
        if (!check.Valid)
            return check.Error ?? "invalid URL";

        destination = new NotificationDestination
        {
            Id = Guid.Empty,
            Name = name,
            Type = type,
            Url = url,
            Host = check.Host,
            Events = events.ToArray(),
            Enabled = true,
        };
        return null;
    }

    private string? ResolvePublicUrl(string? raw)
    {
        var value = raw?.Trim();
        if (string.IsNullOrEmpty(value))
            return null;
        value = value.TrimEnd('/');
        if (value.Length == 0)
            return null;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            return value;

        _log.Warning("WebUI:PublicUrl is not an absolute http(s) URL; notifications carry no cockpit links");
        return null;
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,39}\\z", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex NamePattern();
}
