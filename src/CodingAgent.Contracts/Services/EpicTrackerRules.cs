using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Which trackers two projects may not share (spec 062): the project that polls a tracker for epics would process those of
/// the other one. Trackers are compared by what they point at (<see cref="ConnectionTarget"/>), not by their connection. Pure.
/// </summary>
public static class EpicTrackerRules
{
    public const string IsEpicTrackerElsewhere = "This tracker is already the epic tracker of another project.";
    public const string IsUsedElsewhere = "This tracker is already used in another project.";

    /// <summary>
    /// Why the project cannot have <paramref name="connectionId"/> as its epic tracker, or null. With
    /// <paramref name="templates"/> (for a project admin) the trackers of other projects' enabled templates count too.
    /// </summary>
    public static string? EpicTrackerRefusal(
        string? connectionId, string projectId, IEnumerable<PipelineProject> projects,
        IReadOnlyDictionary<string, ProviderConfig> connections, IEnumerable<PipelineJobTemplate>? templates = null)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(connections);
        if (string.IsNullOrEmpty(connectionId))
            return null;
        var target = Target(connectionId, connections);
        var others = projects.Where(p => !ConnectionUseRules.SameProject(p.Id, projectId)).ToList();
        if (others.Any(p => IsSame(p.EpicIssueProviderId, target, connections)))
            return IsEpicTrackerElsewhere;

        var foreignTemplates = others.SelectMany(p => p.TemplateIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return templates?.Any(t => t.Enabled && foreignTemplates.Contains(t.Id) && IsSame(t.IssueProviderId, target, connections)) == true
            ? IsUsedElsewhere
            : null;
    }

    /// <summary>Why a project admin cannot use <paramref name="connectionId"/> as the tracker of a repository, or null.</summary>
    public static string? RepositoryTrackerRefusal(
        string? connectionId, string projectId, IEnumerable<PipelineProject> projects,
        IReadOnlyDictionary<string, ProviderConfig> connections)
    {
        ArgumentNullException.ThrowIfNull(projects);
        ArgumentNullException.ThrowIfNull(connections);
        if (string.IsNullOrEmpty(connectionId))
            return null;
        var target = Target(connectionId, connections);
        return projects.Any(p => !ConnectionUseRules.SameProject(p.Id, projectId) && IsSame(p.EpicIssueProviderId, target, connections))
            ? IsUsedElsewhere
            : null;
    }

    private static bool IsSame(string? connectionId, string target, IReadOnlyDictionary<string, ProviderConfig> connections) =>
        !string.IsNullOrEmpty(connectionId) && string.Equals(Target(connectionId, connections), target, StringComparison.OrdinalIgnoreCase);

    private static string Target(string connectionId, IReadOnlyDictionary<string, ProviderConfig> connections) =>
        connections.TryGetValue(connectionId, out var connection) ? ConnectionTarget.KeyOf(connection) ?? connectionId : connectionId;
}
