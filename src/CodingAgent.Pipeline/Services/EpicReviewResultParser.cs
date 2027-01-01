using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Reads the result file of an epic review leniently (decisions.md: agent-produced JSON is read leniently). What cannot be
/// read never makes the result better: an unknown state counts as missing, and an entry of "goals" that is not an
/// object stays as a missing goal.
/// </summary>
public static class EpicReviewResultParser
{
    private static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonDocumentOptions DocumentOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip
    };

    /// <summary>The result, or null and the reason when the file holds no JSON object with a "goals" list.</summary>
    public static (EpicReviewResult? Result, string? Error) Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);

        // Agents wrap JSON in a code fence or add a sentence around it
        var start = json.IndexOf('{');
        var end = json.LastIndexOf('}');
        if (start < 0 || end <= start)
            return (null, "the file holds no JSON object");

        try
        {
            return Read((JsonObject)JsonNode.Parse(json[start..(end + 1)], NodeOptions, DocumentOptions)!);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            // ArgumentException: a name twice in one object. InvalidOperationException: a string or name with half a
            // surrogate pair. Both show only when the object is read
            return (null, $"the file is not valid JSON: {ex.Message}");
        }
    }

    private static (EpicReviewResult? Result, string? Error) Read(JsonObject root)
    {
        if (root["goals"] is not JsonArray goals)
            return (null, "the result has no \"goals\" list");

        return (new EpicReviewResult
        {
            Summary = Text(root["summary"]),
            Goals = goals.Select(ParseGoal).ToList(),
            MissingParts = (root["missingParts"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Where(p => Text(p["title"]).Length > 0)
                .Select(p => new EpicReviewPart(
                    Text(p["title"]), Text(p["scope"]), Text(p["dependencies"]), Text(p["verification"]), Text(p["repository"])))
                .ToList()
        }, null);
    }

    private static EpicReviewGoal ParseGoal(JsonNode? node)
    {
        if (node is not JsonObject goal)
            return new EpicReviewGoal(Text(node), EpicReviewGoalState.Missing, "The review's entry for this goal could not be read.", "");

        var state = Text(goal["state"]).ToLowerInvariant() switch
        {
            "met" => EpicReviewGoalState.Met,
            "partly" => EpicReviewGoalState.Partly,
            _ => EpicReviewGoalState.Missing
        };
        return new EpicReviewGoal(Text(goal["goal"]), state, Text(goal["explanation"]), Text(goal["evidence"]));
    }

    /// <summary>A value as text: a list joined with commas, anything else that is not a plain value as nothing.</summary>
    private static string Text(JsonNode? node) => node switch
    {
        JsonValue value => value.ToString().Trim(),
        JsonArray list => string.Join(", ", list.Select(Text).Where(t => t.Length > 0)),
        _ => ""
    };
}
