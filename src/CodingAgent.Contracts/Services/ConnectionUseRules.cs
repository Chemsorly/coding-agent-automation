using CodingAgent.Contracts.Auth;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>A place that names a connection: the four bindings of a template, and the epic tracker of a project.</summary>
public enum ConnectionField { Repository, IssueTracker, Brain, Ci, EpicTracker }

/// <summary>
/// Which connection a project may use (spec 062): one that exists, has the kind and role of the field, and is global or
/// owned by the same project. Pure.
/// </summary>
public static class ConnectionUseRules
{
    /// <summary>The connections by ID, the way the rules look them up.</summary>
    public static IReadOnlyDictionary<string, ProviderConfig> ById(params IEnumerable<ProviderConfig>[] connections)
    {
        ArgumentNullException.ThrowIfNull(connections);
        var byId = new Dictionary<string, ProviderConfig>(StringComparer.OrdinalIgnoreCase);
        foreach (var connection in connections.SelectMany(c => c))
            byId[connection.Id] = connection;
        return byId;
    }

    /// <summary>
    /// Null when the project may use the connection in this field, else the reason. With <paramref name="projectNames"/>
    /// (project ID to name, only for a global admin) the reason names the owner. Without them the reader is a project
    /// admin: an unknown connection, one of another project and a global one that does not fit give the same text, so the
    /// answer does not say which IDs exist.
    /// </summary>
    public static string? Refusal(
        ConnectionField field, string? connectionId, string projectId,
        IReadOnlyDictionary<string, ProviderConfig> connections, IReadOnlyDictionary<string, string>? projectNames = null)
    {
        ArgumentNullException.ThrowIfNull(connections);
        var unknown = $"The connection chosen for {NameOf(field)} does not exist.";
        if (string.IsNullOrEmpty(connectionId) || !connections.TryGetValue(connectionId, out var connection))
            return unknown;

        var isOwn = IsOwnedBy(connection, projectId);
        if (connection.OwnerProjectId is { } owner && !isOwn)
        {
            if (projectNames is null)
                return unknown;
            return projectNames.TryGetValue(ProjectIds.Normalize(owner)!, out var name)
                ? $"\"{connection.DisplayName}\" belongs to the project \"{name}\"."
                : $"\"{connection.DisplayName}\" belongs to a project that no longer exists.";
        }

        if (Fits(field, connection))
            return null;
        return projectNames is null && !isOwn ? unknown : $"\"{connection.DisplayName}\" cannot be used for {NameOf(field)}.";
    }

    /// <summary>
    /// The first refusal among the bindings of <paramref name="template"/>, or null. Checks only the fields whose value
    /// differs from <paramref name="stored"/>, so a template that already names a broken connection can still be switched
    /// off or repaired; all of them when <paramref name="stored"/> is null, sits in another project, or is disabled while
    /// <paramref name="template"/> is enabled.
    /// </summary>
    public static string? TemplateRefusal(
        PipelineJobTemplate template, PipelineJobTemplate? stored, string projectId, string? storedProjectId,
        IReadOnlyDictionary<string, ProviderConfig> connections, IReadOnlyDictionary<string, string>? projectNames = null)
    {
        ArgumentNullException.ThrowIfNull(template);
        var checkAll = stored is null || !SameProject(projectId, storedProjectId) || (template.Enabled && !stored.Enabled);

        string? Check(ConnectionField field, string? id, string? storedId, bool optional)
        {
            if ((optional && string.IsNullOrEmpty(id)) || (!checkAll && string.Equals(id, storedId, StringComparison.OrdinalIgnoreCase)))
                return null;
            return Refusal(field, id, projectId, connections, projectNames);
        }

        return Check(ConnectionField.Repository, template.RepoProviderId, stored?.RepoProviderId, optional: false)
            ?? Check(ConnectionField.IssueTracker, template.IssueProviderId, stored?.IssueProviderId, optional: false)
            ?? Check(ConnectionField.Brain, template.BrainProviderId, stored?.BrainProviderId, optional: true)
            ?? Check(ConnectionField.Ci, template.PipelineProviderId, stored?.PipelineProviderId, optional: true);
    }

    /// <summary>
    /// The uses that would break if the connection belonged to <paramref name="newOwnerId"/>: those by templates and epic
    /// trackers of other projects, disabled ones included.
    /// </summary>
    public static IReadOnlyList<string> BlockingUses(
        string connectionId, string newOwnerId, IEnumerable<PipelineJobTemplate> templates, IEnumerable<PipelineProject> projects)
    {
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(projects);
        var (own, others) = Split(projects, newOwnerId);
        var ownTemplates = own.SelectMany(p => p.TemplateIds).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return ConnectionReferences.Find(connectionId, templates.Where(t => !ownTemplates.Contains(t.Id)), others);
    }

    /// <summary>Whether the project owns the connection. A global connection is owned by none.</summary>
    public static bool IsOwnedBy(ProviderConfig? connection, string? projectId) =>
        connection?.OwnerProjectId is { } owner && SameProject(owner, projectId);

    /// <summary>Project IDs are GUIDs that may be spelled differently.</summary>
    public static bool SameProject(string? a, string? b) =>
        ProjectIds.Normalize(a) is { } id && string.Equals(id, ProjectIds.Normalize(b), StringComparison.Ordinal);

    private static (IReadOnlyList<PipelineProject> Own, IReadOnlyList<PipelineProject> Others) Split(
        IEnumerable<PipelineProject> projects, string projectId)
    {
        var byOwn = projects.ToLookup(p => SameProject(p.Id, projectId));
        return ([.. byOwn[true]], [.. byOwn[false]]);
    }

    private static bool Fits(ConnectionField field, ProviderConfig connection) => field switch
    {
        ConnectionField.Repository => connection is { Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Work },
        ConnectionField.Brain => connection is { Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Brain },
        ConnectionField.Ci => connection.Kind == ProviderKind.Pipeline,
        _ => connection.Kind == ProviderKind.Issue,
    };

    private static string NameOf(ConnectionField field) => field switch
    {
        ConnectionField.Repository => "repository",
        ConnectionField.IssueTracker => "issue tracker",
        ConnectionField.Brain => "brain",
        ConnectionField.Ci => "CI",
        _ => "epic tracker",
    };
}
