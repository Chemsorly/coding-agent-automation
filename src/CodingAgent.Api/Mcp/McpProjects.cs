using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Auth;
using CodingAgent.Pipeline.Interfaces;
using ModelContextProtocol;

namespace CodingAgent.Api.Mcp;

/// <summary>Which project a tool call is about.</summary>
internal static class McpProjects
{
    /// <summary>The description of the <c>project</c> argument, the same on every tool.</summary>
    internal const string ArgumentDescription =
        "Project name or ID; get_status lists yours. Leave it out for all projects. Required when you can read several projects but not all.";

    /// <summary>The projects the caller can read, by name.</summary>
    public static async Task<IReadOnlyList<McpProject>> ReadableAsync(IUserAccess access, IProjectStore projects, CancellationToken ct) =>
        [.. (await projects.LoadProjectsAsync(ct))
            .Where(p => access.CanRead(p.Id))
            .Select(p => new McpProject(p.Id, p.Name))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)];

    /// <summary>
    /// The project ID to ask the UI handlers for: the named project, else null (every project) for a global reader, else the
    /// caller's only project. The handlers check the access again. A refusal names the caller's own projects, so a model can
    /// correct the call; a project the caller cannot read is refused like one that does not exist.
    /// </summary>
    public static async Task<string?> ResolveAsync(string? project, IUserAccess access, IProjectStore projects, CancellationToken ct)
    {
        var named = string.IsNullOrWhiteSpace(project) ? null : project.Trim();
        if (named is null && access.CanRead(null))
            return null;

        var readable = await ReadableAsync(access, projects, ct);
        if (named is null)
        {
            return readable.Count == 1
                ? readable[0].Id
                : throw new McpException($"Name a project. {Listed(readable)}");
        }

        if (readable.FirstOrDefault(p => ProjectIds.Normalize(p.Id) == ProjectIds.Normalize(named)) is { } byId)
            return byId.Id;

        var byName = readable.Where(p => string.Equals(p.Name, named, StringComparison.OrdinalIgnoreCase)).ToList();
        return byName.Count switch
        {
            1 => byName[0].Id,
            0 => throw new McpException($"You can read no project with that name or ID. {Listed(readable)}"),
            _ => throw new McpException($"Several projects have that name; use the ID. {Listed(byName)}"),
        };
    }

    private static string Listed(IReadOnlyList<McpProject> projects) => projects.Count == 0
        ? "You can read no project."
        : "Your projects: " + string.Join(", ", projects.Select(p => $"{p.Name} ({p.Id})")) + ".";
}
