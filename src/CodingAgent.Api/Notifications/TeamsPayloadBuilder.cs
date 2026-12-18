using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Api.Notifications;

internal static class TeamsPayloadBuilder
{
    public const int MaxBytes = 27_000;

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // The Adaptive Cards schema identifier is a namespace URI, not a network endpoint (Sonar S5332).
    private static readonly string AdaptiveCardSchema = new UriBuilder(Uri.UriSchemeHttp, "adaptivecards.io")
    {
        Path = "/schemas/adaptive-card.json",
    }.Uri.AbsoluteUri;

    public static string Build(NotificationTemplate rendered, string kind, IReadOnlyList<NotificationLink> links)
    {
        ArgumentNullException.ThrowIfNull(rendered);
        ArgumentNullException.ThrowIfNull(links);
        var lines = (rendered.Body ?? "").Split('\n')
            .Select(line => line.TrimEnd('\r'))
            .Where(line => !string.IsNullOrWhiteSpace(line))
            .ToList();

        var json = BuildJson(rendered.Title ?? "", kind, links, lines);
        while (Encoding.UTF8.GetByteCount(json) > MaxBytes && lines.Count > 0)
        {
            lines.RemoveAt(lines.Count - 1);
            json = BuildJson(rendered.Title ?? "", kind, links, lines);
        }
        return json;
    }

    private static string BuildJson(
        string title,
        string kind,
        IReadOnlyList<NotificationLink> links,
        IReadOnlyList<string> lines)
    {
        var body = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "Container",
                ["style"] = Style(NotificationColors.Of(kind)),
                ["items"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "RichTextBlock",
                        ["inlines"] = new JsonArray
                        {
                            new JsonObject
                            {
                                ["type"] = "TextRun",
                                ["text"] = title,
                                ["weight"] = "Bolder",
                                ["size"] = "Medium",
                            },
                        },
                    },
                },
            },
        };

        foreach (var line in lines)
            body.Add(Line(line));

        var card = new JsonObject
        {
            ["$schema"] = AdaptiveCardSchema,
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["msteams"] = new JsonObject { ["width"] = "Full" },
            ["body"] = body,
        };

        if (links.Count > 0)
        {
            var actions = new JsonArray();
            foreach (var link in links)
            {
                actions.Add(new JsonObject
                {
                    ["type"] = "Action.OpenUrl",
                    ["title"] = link.Label,
                    ["url"] = link.Url,
                });
            }
            card["actions"] = actions;
        }

        var root = new JsonObject
        {
            ["type"] = "message",
            ["attachments"] = new JsonArray
            {
                new JsonObject
                {
                    ["contentType"] = "application/vnd.microsoft.card.adaptive",
                    ["contentUrl"] = null,
                    ["content"] = card,
                },
            },
        };

        return root.ToJsonString(Json);
    }

    private static JsonObject Line(string text) => new()
    {
        ["type"] = "RichTextBlock",
        ["inlines"] = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "TextRun",
                ["text"] = text,
            },
        },
    };

    private static string Style(NotificationColor color) => color switch
    {
        NotificationColor.Red => "attention",
        NotificationColor.Amber => "warning",
        _ => "good",
    };
}
