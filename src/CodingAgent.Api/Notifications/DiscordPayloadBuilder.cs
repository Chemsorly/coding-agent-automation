using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Api.Notifications;

internal static class DiscordPayloadBuilder
{
    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string Build(
        NotificationTemplate rendered,
        string kind,
        IReadOnlyList<NotificationLink> links,
        DateTimeOffset occurredAt)
    {
        ArgumentNullException.ThrowIfNull(rendered);
        ArgumentNullException.ThrowIfNull(links);
        var embed = new JsonObject
        {
            ["title"] = Cut(Escape(rendered.Title ?? ""), 256),
        };

        var body = rendered.Body ?? "";
        if (!string.IsNullOrWhiteSpace(body))
            embed["description"] = Cut(Escape(body), 4096);

        embed["color"] = Color(NotificationColors.Of(kind));
        embed["timestamp"] = occurredAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

        if (links.Count > 0)
        {
            var value = LinkFieldValue(links);
            embed["fields"] = new JsonArray
            {
                new JsonObject
                {
                    ["name"] = "Links",
                    ["value"] = value,
                },
            };
        }

        var root = new JsonObject
        {
            ["username"] = "Coding Agent",
            ["allowed_mentions"] = new JsonObject { ["parse"] = new JsonArray() },
            ["embeds"] = new JsonArray { embed },
        };

        return root.ToJsonString(Json);
    }

    public static string Escape(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (IsEscaped(c))
                builder.Append('\\');
            builder.Append(c);
        }
        return builder.ToString();
    }

    private static bool IsEscaped(char c) => c is '\\' or '*' or '_' or '~' or '`' or '|' or '>' or '#'
        or '-' or '[' or ']' or '(' or ')' or '<';

    private static string Cut(string escaped, int max)
    {
        if (escaped.Length <= max)
            return escaped;
        if (max < 1)
            return "";

        var prefix = escaped[..(max - 1)];
        var backslashes = 0;
        for (var i = prefix.Length - 1; i >= 0 && prefix[i] == '\\'; i--)
            backslashes++;
        if (backslashes % 2 == 1)
            prefix = prefix[..^1];
        return prefix + "…";
    }

    private static string LinkFieldValue(IReadOnlyList<NotificationLink> links)
    {
        var remaining = links.ToList();
        var value = JoinLinks(remaining);
        while (value.Length > 1024 && remaining.Count > 0)
        {
            remaining.RemoveAt(remaining.Count - 1);
            value = JoinLinks(remaining);
        }
        return value;
    }

    private static string JoinLinks(IReadOnlyList<NotificationLink> links) =>
        string.Join(" · ", links.Select(link =>
            $"[{link.Label}]({link.Url.Replace(")", "%29", StringComparison.Ordinal).Replace(" ", "%20", StringComparison.Ordinal)})"));

    private static int Color(NotificationColor color) => color switch
    {
        NotificationColor.Red => 0xD9534F,
        NotificationColor.Amber => 0xF0AD4E,
        _ => 0x5CB85C,
    };
}
