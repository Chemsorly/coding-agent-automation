using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodingAgent.Agent;

/// <summary>
/// Read-merge-write access to the pipeline's OpenCode config file (<see cref="Pipeline.AgentDefaults.OpenCodeConfigPath"/>),
/// which both the MCP config writer (<c>mcp</c>) and the steering writer (<c>instructions</c>) fill, so neither
/// overwrites the other's section. OpenCode reads the file when it first serves a workspace below it.
/// </summary>
internal static class OpenCodeConfigFile
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };

    // OpenCode accepts JSONC; an existing file with comments or trailing commas is kept, minus its comments.
    private static readonly JsonDocumentOptions ReadOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    /// <summary>
    /// Applies <paramref name="update"/> to the file's root object and writes it back. Every write also sets
    /// <c>experimental.todo</c>: OpenCode v2 turns the todo tool off by default, and runs used it under v1. It drops
    /// v1's <c>experimental.continue_loop_on_deny</c>, which v2 ignores with a warning: a question the pipeline
    /// cancels no longer ends the turn.
    /// </summary>
    public static void Update(string fullPath, Action<JsonObject> update)
    {
        ArgumentNullException.ThrowIfNull(fullPath);
        ArgumentNullException.ThrowIfNull(update);

        var directory = Path.GetDirectoryName(fullPath);
        if (directory is not null)
            Directory.CreateDirectory(directory);

        var root = Read(fullPath);
        root["$schema"] = "https://opencode.ai/config.json";
        if (root["experimental"] is not JsonObject experimental)
        {
            experimental = new JsonObject();
            root["experimental"] = experimental;
        }
        experimental.Remove("continue_loop_on_deny");
        experimental["todo"] = true;
        update(root);
        File.WriteAllText(fullPath, root.ToJsonString(WriteOptions));
    }

    private static JsonObject Read(string fullPath)
    {
        if (!File.Exists(fullPath))
            return new JsonObject();
        try
        {
            return JsonNode.Parse(File.ReadAllText(fullPath), documentOptions: ReadOptions) as JsonObject ?? new JsonObject();
        }
        catch (JsonException)
        {
            return new JsonObject(); // a broken file is replaced rather than kept
        }
    }
}
