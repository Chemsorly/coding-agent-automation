using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline;

/// <summary>
/// Stateless utility for merging profile-level and project-level MCP server configurations.
/// Project servers override profile servers with the same Name (case-insensitive);
/// new project server names are appended. Null or empty project servers = passthrough.
/// When one list has two servers with the same name, the last one wins.
/// </summary>
public static class McpServerMerge
{
    /// <summary>
    /// Merges <paramref name="profileServers"/> and <paramref name="projectServers"/> into a
    /// single list using project-wins-on-collision semantics.
    /// <para>
    /// When <paramref name="projectServers"/> is <c>null</c> or empty, returns
    /// <paramref name="profileServers"/> unchanged (short-circuit passthrough).
    /// Otherwise, seeds a case-insensitive dictionary from the profile list, then overwrites
    /// matching entries with project entries and appends any new names.
    /// </para>
    /// </summary>
    /// <param name="profileServers">The agent-profile-level MCP server list (base config).</param>
    /// <param name="projectServers">The project-level MCP server list (overrides), or <c>null</c>.</param>
    /// <returns>
    /// The merged <see cref="IReadOnlyList{T}"/> of <see cref="McpServerConfig"/> entries.
    /// </returns>
    public static IReadOnlyList<McpServerConfig> Merge(
        IReadOnlyList<McpServerConfig> profileServers,
        IReadOnlyList<McpServerConfig>? projectServers)
    {
        if (projectServers is null or { Count: 0 })
            return profileServers;

        // Not ToDictionary: it throws on two servers with the same name, and then no run of the project can start.
        var merged = new Dictionary<string, McpServerConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in profileServers.Concat(projectServers))
            merged[server.Name] = server;

        return merged.Values.ToList();
    }
}
