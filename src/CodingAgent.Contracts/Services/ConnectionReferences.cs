using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>The templates and projects that use a connection, which keep it from being deleted. Pure.</summary>
public static class ConnectionReferences
{
    /// <summary>
    /// The uses of <paramref name="connectionId"/>, as "template "Api" (repository)" and "project "Shop" (epic tracker)":
    /// templates first, each group by name.
    /// </summary>
    public static IReadOnlyList<string> Find(
        string connectionId, IEnumerable<PipelineJobTemplate> templates, IEnumerable<PipelineProject> projects)
    {
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(projects);
        bool Names(string? id) => string.Equals(id, connectionId, StringComparison.OrdinalIgnoreCase);

        var uses = new List<string>();
        foreach (var template in templates.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase))
        {
            if (Names(template.RepoProviderId)) uses.Add($"template \"{template.Name}\" (repository)");
            if (Names(template.IssueProviderId)) uses.Add($"template \"{template.Name}\" (issue tracker)");
            if (Names(template.BrainProviderId)) uses.Add($"template \"{template.Name}\" (brain)");
            if (Names(template.PipelineProviderId)) uses.Add($"template \"{template.Name}\" (CI)");
        }
        uses.AddRange(projects
            .Where(p => Names(p.EpicIssueProviderId))
            .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(p => $"project \"{p.Name}\" (epic tracker)"));
        return uses;
    }

    /// <summary>The refusal to delete a connection while <paramref name="uses"/> name it.</summary>
    public static string RefusalText(string connectionName, IReadOnlyList<string> uses)
    {
        ArgumentNullException.ThrowIfNull(uses);
        return $"Connection '{connectionName}' cannot be deleted while it is in use: {string.Join(", ", uses)}. Remove these uses first.";
    }

    /// <summary>The refusal to make a repository connection a brain, or the reverse, while <paramref name="uses"/> name it.</summary>
    public static string RoleRefusalText(string connectionName, IReadOnlyList<string> uses)
    {
        ArgumentNullException.ThrowIfNull(uses);
        return $"\"{connectionName}\" keeps its role while it is in use: {string.Join(", ", uses)}.";
    }
}
