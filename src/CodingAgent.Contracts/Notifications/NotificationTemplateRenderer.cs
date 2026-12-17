using System.Text.RegularExpressions;

namespace CodingAgent.Contracts.Notifications;

/// <summary>Spec 059: validates and renders notification templates with {{placeholders}}.</summary>
public static partial class NotificationTemplateRenderer
{
    public const int MaxTitleTemplate = 200, MaxBodyTemplate = 2000, MaxTitle = 200, MaxBody = 1500;

    /// <summary>The error texts for a template of <paramref name="kind"/>; empty when it is valid.</summary>
    public static IReadOnlyList<string> Validate(string kind, NotificationTemplate template)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(template);
        if (!NotificationEventKinds.All.Contains(kind, StringComparer.Ordinal))
            return [$"Unknown event '{kind}'."];

        var title = template.Title ?? "";
        var body = template.Body ?? "";
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleTemplate)
            errors.Add($"Template '{kind}': the title must be 1 to 200 characters.");
        if (body.Length > MaxBodyTemplate)
            errors.Add($"Template '{kind}': the body must be at most 2000 characters.");

        var allowed = new HashSet<string>(NotificationTemplateCatalog.PlaceholdersFor(kind), StringComparer.Ordinal);
        var reported = new HashSet<string>(StringComparer.Ordinal);

        foreach (Match match in PlaceholderPattern().Matches(title))
            AddUnknownPlaceholder(kind, match.Groups[1].Value, allowed, reported, errors);
        foreach (Match match in PlaceholderPattern().Matches(body))
            AddUnknownPlaceholder(kind, match.Groups[1].Value, allowed, reported, errors);

        return errors;
    }

    /// <summary>The template with every placeholder replaced, trimmed at the end and cut to MaxTitle / MaxBody.</summary>
    public static NotificationTemplate Render(NotificationTemplate template, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(template);
        ArgumentNullException.ThrowIfNull(values);
        var title = RenderPart(template.Title ?? "", values);
        var body = RenderPart(template.Body ?? "", values);
        return new NotificationTemplate(Cut(title, MaxTitle), Cut(body, MaxBody));
    }

    /// <summary><paramref name="text"/> unchanged when it fits, else its start and "…", <paramref name="maxLength"/> characters at most.</summary>
    public static string Cut(string text, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (text.Length <= maxLength)
            return text;
        if (maxLength < 1)
            return "";

        var prefix = text[..(maxLength - 1)];
        if (prefix.Length > 0 && char.IsHighSurrogate(prefix[^1]))
            prefix = prefix[..^1];
        return prefix + "…";
    }

    private static void AddUnknownPlaceholder(
        string kind,
        string name,
        HashSet<string> allowed,
        HashSet<string> reported,
        List<string> errors)
    {
        if (!allowed.Contains(name) && reported.Add(name))
            errors.Add($"Template '{kind}': unknown placeholder {{{{{name}}}}}.");
    }

    private static string RenderPart(string text, IReadOnlyDictionary<string, string> values)
    {
        text = text.Replace("\r\n", "\n");
        text = PlaceholderPattern().Replace(text, match =>
        {
            var name = match.Groups[1].Value;
            return values.TryGetValue(name, out var value) ? value ?? "" : "";
        });
        return text.TrimEnd();
    }

    [GeneratedRegex(@"\{\{\s*([a-z][a-z0-9_.]*)\s*\}\}", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex PlaceholderPattern();
}
