using System.Diagnostics.Metrics;

namespace CodingAgent.Pipeline.Telemetry;

public static partial class PipelineTelemetry
{
    // ── MCP server (#4982) ───────────────────────────────────────────────────────

    /// <summary>
    /// Counter: tool calls the read-only MCP server answered. Recorded by: API. Tags: <c>tool</c> (a registered tool name or
    /// <c>unknown</c>), <c>outcome</c> (<see cref="McpToolOutcomes"/>).
    /// </summary>
    public static readonly Counter<long> McpToolCalls;

    /// <summary>Records one tool call; <paramref name="outcome"/> is one of <see cref="McpToolOutcomes"/>.</summary>
    public static void RecordMcpToolCall(string tool, string outcome) =>
        McpToolCalls.Add(1,
            new KeyValuePair<string, object?>("tool", tool),
            new KeyValuePair<string, object?>("outcome", outcome));
}

/// <summary>Closed-set values of the <c>outcome</c> tag of <c>pipeline.mcp.tool_calls</c>.</summary>
public static class McpToolOutcomes
{
    public const string Ok = "ok";

    /// <summary>The call was answered with a reason instead of data: a bad argument, nothing found, or no access.</summary>
    public const string Refused = "refused";

    /// <summary>The call failed on our side.</summary>
    public const string Error = "error";

    /// <summary>The caller went away before the answer.</summary>
    public const string Cancelled = "cancelled";
}
