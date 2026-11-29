using System.Diagnostics.Metrics;

namespace CodingAgent.Pipeline.Telemetry;

public static partial class PipelineTelemetry
{
    // ── Model lists (spec 058) ───────────────────────────────────────────────────

    /// <summary>
    /// Counter: model list updates per tool (spec 058 req 8.1, DD9), recorded by the API's update service once per
    /// update request that reaches the tool's Job logic (a 409 is not counted). Tags: <c>tool</c> (<c>kiro</c>,
    /// <c>claude</c>, <c>opencode</c>), <c>outcome</c> (<c>updated</c>, <c>failed</c>), <c>reason</c> (empty on success).
    /// </summary>
    public static readonly Counter<long> ModelListUpdates;

    /// <summary>Records one model list update.</summary>
    public static void RecordModelListUpdate(string tool, string outcome, string? reason) =>
        ModelListUpdates.Add(1,
            new KeyValuePair<string, object?>("tool", tool),
            new KeyValuePair<string, object?>("outcome", outcome),
            new KeyValuePair<string, object?>("reason", reason ?? ""));

    /// <summary>Span attributes of the <c>ModelList.Update</c> span (spec 058 req 8.2, DD9).</summary>
    public static class ModelListAttributes
    {
        public const string Count = "model_list.count";
        public const string Dropped = "model_list.dropped";
        public const string Outcome = "model_list.outcome";
        public const string Reason = "model_list.reason";
    }
}
