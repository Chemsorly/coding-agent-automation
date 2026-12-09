using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Services;

/// <summary>One MCP server (or "web") in a run: its calls summed over phases, and whether it was unavailable.</summary>
public sealed record ServerToolUsage(
    string Server,
    McpCallCounts Totals,
    string? Unavailable,
    IReadOnlyList<(string Tool, McpCallCounts Counts)> Tools);

public static class ToolUsageDisplay
{
    /// <summary>
    /// Every server of the run: configured (<see cref="PipelineRunSummary.McpServers"/>), called (any phase's
    /// ToolCalls) or unavailable (any phase's UnavailableMcpServers). Includes "web" when it was called.
    /// Sorted by calls, most first, then by name (ordinal, ignore case). Empty for runs without data.
    /// </summary>
    public static IReadOnlyList<ServerToolUsage> ByServer(PipelineRunSummary? run, IReadOnlyCollection<string>? phases = null)
    {
        if (run is null) return [];
        if (!HasAnyData(run)) return [];

        var phaseFilter = phases is not null
            ? new HashSet<string>(phases, StringComparer.OrdinalIgnoreCase)
            : null;

        // Display casing: configured McpServers wins; otherwise first-seen casing from ToolCalls/UnavailableMcpServers.
        var serverCasing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var serverTotals = new Dictionary<string, McpCallCounts>(StringComparer.OrdinalIgnoreCase);
        var serverTools = new Dictionary<string, Dictionary<string, McpCallCounts>>(StringComparer.OrdinalIgnoreCase);
        var serverUnavailable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        SeedConfiguredServers(run, serverCasing, serverTotals, serverTools);

        if (run.PhaseBreakdown is not null)
        {
            foreach (var (phaseKey, phaseUsage) in run.PhaseBreakdown)
                AccumulatePhase(phaseUsage, phaseKey, phaseFilter, serverCasing, serverTotals, serverTools, serverUnavailable);
        }

        return serverCasing.Values
            .Select(displayName => ProjectServer(displayName, serverTotals, serverUnavailable, serverTools))
            .OrderByDescending(s => s.Totals.Calls)
            .ThenBy(s => s.Server, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static bool HasAnyData(PipelineRunSummary run) =>
        run.McpServers is { Count: > 0 }
        || run.PhaseBreakdown?.Values.Any(p => p.ToolCalls?.Count > 0 || p.UnavailableMcpServers?.Count > 0) == true;

    /// <summary>Seeds the casing, totals and tools maps from the run's configured servers.</summary>
    private static void SeedConfiguredServers(
        PipelineRunSummary run,
        Dictionary<string, string> serverCasing,
        Dictionary<string, McpCallCounts> serverTotals,
        Dictionary<string, Dictionary<string, McpCallCounts>> serverTools)
    {
        if (run.McpServers is null) return;

        foreach (var name in run.McpServers)
            EnsureServer(serverCasing, serverTotals, serverTools, name);
    }

    /// <summary>Seeds all three maps for a server name on first encounter.</summary>
    private static void EnsureServer(
        Dictionary<string, string> casing,
        Dictionary<string, McpCallCounts> totals,
        Dictionary<string, Dictionary<string, McpCallCounts>> tools,
        string name)
    {
        if (!casing.ContainsKey(name))
            casing[name] = name;
        totals.TryAdd(name, new McpCallCounts());
        tools.TryAdd(name, new Dictionary<string, McpCallCounts>(StringComparer.OrdinalIgnoreCase));
    }

    /// <summary>Adds one phase's tool calls and unavailability, when the phase is selected.</summary>
    private static void AccumulatePhase(
        PhaseUsage phaseUsage,
        string phaseKey,
        HashSet<string>? phaseFilter,
        Dictionary<string, string> serverCasing,
        Dictionary<string, McpCallCounts> serverTotals,
        Dictionary<string, Dictionary<string, McpCallCounts>> serverTools,
        Dictionary<string, string> serverUnavailable)
    {
        if (phaseFilter is not null && !phaseFilter.Contains(phaseKey))
            return;

        if (phaseUsage.ToolCalls is not null)
            AccumulateToolCalls(phaseUsage.ToolCalls, serverCasing, serverTotals, serverTools);

        if (phaseUsage.UnavailableMcpServers is not null)
            AccumulateUnavailable(phaseUsage.UnavailableMcpServers, serverCasing, serverTotals, serverTools, serverUnavailable);
    }

    /// <summary>Adds each tool call's counts to its server and tool totals.</summary>
    private static void AccumulateToolCalls(
        IReadOnlyDictionary<string, McpCallCounts> toolCalls,
        Dictionary<string, string> serverCasing,
        Dictionary<string, McpCallCounts> serverTotals,
        Dictionary<string, Dictionary<string, McpCallCounts>> serverTools)
    {
        foreach (var (toolKey, counts) in toolCalls)
        {
            var server = McpToolKeys.ServerOf(toolKey);
            var tool = toolKey.Length > server.Length + 1
                ? toolKey[(server.Length + 1)..]
                : toolKey;

            EnsureServer(serverCasing, serverTotals, serverTools, server);

            serverTotals[server] = serverTotals[server].Add(counts);

            var toolMap = serverTools[server];
            toolMap.TryAdd(tool, new McpCallCounts());
            toolMap[tool] = toolMap[tool].Add(counts);
        }
    }

    /// <summary>Records unavailable servers; needs-auth wins over failed when phases disagree.</summary>
    private static void AccumulateUnavailable(
        IReadOnlyDictionary<string, string> unavailable,
        Dictionary<string, string> serverCasing,
        Dictionary<string, McpCallCounts> serverTotals,
        Dictionary<string, Dictionary<string, McpCallCounts>> serverTools,
        Dictionary<string, string> serverUnavailable)
    {
        foreach (var (server, status) in unavailable)
        {
            EnsureServer(serverCasing, serverTotals, serverTools, server);

            if (!serverUnavailable.TryGetValue(server, out var existing)
                || existing != McpServerStatuses.NeedsAuth)
            {
                serverUnavailable[server] = status;
            }
        }
    }

    /// <summary>Builds one server's usage row from the accumulated maps.</summary>
    private static ServerToolUsage ProjectServer(
        string displayName,
        Dictionary<string, McpCallCounts> serverTotals,
        Dictionary<string, string> serverUnavailable,
        Dictionary<string, Dictionary<string, McpCallCounts>> serverTools)
    {
        var totals = serverTotals.TryGetValue(displayName, out var t) ? t : new McpCallCounts();
        var unavailable = serverUnavailable.TryGetValue(displayName, out var u) ? u : null;

        IReadOnlyList<(string Tool, McpCallCounts Counts)> tools = serverTools.TryGetValue(displayName, out var toolMap)
            ? toolMap.OrderByDescending(kv => kv.Value.Calls)
                      .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                      .Select(kv => (Tool: kv.Key, Counts: kv.Value))
                      .ToList()
            : [];

        return new ServerToolUsage(displayName, totals, unavailable, tools);
    }

    /// <summary>"sonarqube 20 · web 2" for one phase's ToolCalls, servers by calls; "" when none.</summary>
    public static string PhaseSummary(PhaseUsage? phase)
    {
        if (phase is null || phase.ToolCalls is null || phase.ToolCalls.Count == 0)
            return "";

        var serverCalls = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var serverCasing = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (key, counts) in phase.ToolCalls)
        {
            var server = McpToolKeys.ServerOf(key);
            if (!serverCasing.ContainsKey(server))
                serverCasing[server] = server;
            serverCalls[server] = serverCalls.GetValueOrDefault(server, 0) + counts.Calls;
        }

        return string.Join(" · ", serverCalls
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
            .Select(kv => $"{serverCasing.GetValueOrDefault(kv.Key, kv.Key)} {kv.Value}"));
    }

    /// <summary>"connection 1, auth 0, other 2, unknown 0" for a tooltip.</summary>
    public static string FailureBreakdown(McpCallCounts counts)
    {
        ArgumentNullException.ThrowIfNull(counts);
        return $"connection {counts.FailedConnection}, auth {counts.FailedAuth}, other {counts.FailedOther}, unknown {counts.FailedUnknown}";
    }
}
