namespace CodingAgent.Pipeline.Models;

/// <summary>
/// The rules a template must meet when it is saved or moved into a project. Among enabled templates:
/// <list type="bullet">
/// <item>a repository belongs to one template, whichever connection names it;</item>
/// <item>an issue tracker belongs to one template, whichever connection names it;</item>
/// <item>a name is unique within its project, because the name is how a project epic routes its sub-issues.</item>
/// </list>
/// Disabled templates are not checked, so one of two conflicting templates can always be switched off.
/// A saved template also keeps its repository and issue tracker: everything else about it can be edited, but another
/// repository or tracker is another template.
/// A project's epic tracker may also be the tracker of one of its templates; that is not a template binding.
/// </summary>
public static class TemplateBindingRules
{
    /// <summary>
    /// Returns why <paramref name="template"/> cannot be saved into <paramref name="projectId"/>,
    /// or <c>null</c> when it can.
    /// </summary>
    /// <param name="allTemplates">Every saved template, in any project. May contain the template itself.</param>
    /// <param name="projects">Every project, with its <see cref="PipelineProject.TemplateIds"/>.</param>
    /// <param name="connections">
    /// The issue and repository connections the templates name. A template whose connection is missing here is compared by
    /// the connection's ID.
    /// </param>
    /// <param name="mayNameTemplate">
    /// Whether the reason may name the template with this ID. The rules hold across projects, but a project admin does not
    /// learn what another project is called or connects. Null: every template.
    /// </param>
    public static string? Validate(
        PipelineJobTemplate template,
        string projectId,
        IReadOnlyCollection<PipelineJobTemplate> allTemplates,
        IReadOnlyCollection<PipelineProject> projects,
        IReadOnlyCollection<ProviderConfig> connections,
        Func<string, bool>? mayNameTemplate = null)
    {
        ArgumentNullException.ThrowIfNull(connections);
        if (string.IsNullOrWhiteSpace(template.Name))
            return "A template needs a name.";

        var saved = allTemplates.FirstOrDefault(t => t.Id == template.Id);
        if (saved is not null
            && (!string.Equals(saved.RepoProviderId, template.RepoProviderId, StringComparison.Ordinal)
                || !string.Equals(saved.IssueProviderId, template.IssueProviderId, StringComparison.Ordinal)))
            return "A template keeps its repository and issue tracker. To use another one, add a new template.";

        if (!template.Enabled)
            return null;

        var others = allTemplates.Where(t => t.Enabled && t.Id != template.Id).ToList();
        var targets = TargetsById(connections);

        var sameRepo = others.FirstOrDefault(t => SameTarget(t.RepoProviderId, template.RepoProviderId, targets));
        if (sameRepo is not null)
            return mayNameTemplate?.Invoke(sameRepo.Id) == false
                ? "This repository is already connected in another project. Ask a global admin."
                : $"The repository is already used by the enabled template \"{sameRepo.Name}\". " +
                    "A repository belongs to one enabled template.";

        var sameTracker = others.FirstOrDefault(t => SameTarget(t.IssueProviderId, template.IssueProviderId, targets));
        if (sameTracker is not null)
            return mayNameTemplate?.Invoke(sameTracker.Id) == false
                ? "This issue tracker is already connected in another project. Ask a global admin."
                : $"The issue tracker is already used by the enabled template \"{sameTracker.Name}\". " +
                    "An issue tracker belongs to one enabled template.";

        var memberIds = projects.FirstOrDefault(p => p.Id == projectId)?.TemplateIds ?? [];
        var sameName = others.FirstOrDefault(t => memberIds.Contains(t.Id) && SameName(t.Name, template.Name));
        if (sameName is not null)
            return $"The project already has an enabled template named \"{sameName.Name}\". " +
                "Template names are unique within a project.";

        return null;
    }

    /// <summary>
    /// Returns one message per group of enabled templates that break the rules, for templates saved
    /// before the rules were enforced.
    /// </summary>
    /// <param name="connections">
    /// The issue and repository connections the templates name. A template whose connection is missing here is compared by
    /// the connection's ID.
    /// </param>
    public static IReadOnlyList<string> FindConflicts(
        IReadOnlyCollection<PipelineJobTemplate> allTemplates,
        IReadOnlyCollection<PipelineProject> projects,
        IReadOnlyCollection<ProviderConfig> connections)
    {
        ArgumentNullException.ThrowIfNull(connections);
        var enabled = allTemplates.Where(t => t.Enabled).ToList();
        var targets = TargetsById(connections);
        var conflicts = new List<string>();

        AddConflicts(conflicts,
            enabled.Where(t => !string.IsNullOrEmpty(t.RepoProviderId)).GroupBy(t => Target(t.RepoProviderId, targets), StringComparer.Ordinal),
            "use the same repository");
        AddConflicts(conflicts,
            enabled.Where(t => !string.IsNullOrEmpty(t.IssueProviderId)).GroupBy(t => Target(t.IssueProviderId, targets), StringComparer.Ordinal),
            "use the same issue tracker");

        foreach (var project in projects)
        {
            var members = enabled.Where(t => project.TemplateIds.Contains(t.Id));
            AddConflicts(conflicts,
                members.GroupBy(t => t.Name.Trim(), StringComparer.OrdinalIgnoreCase),
                $"have the same name in project \"{project.Name}\"");
        }

        return conflicts;
    }

    private static void AddConflicts(
        List<string> conflicts, IEnumerable<IGrouping<string, PipelineJobTemplate>> groups, string reason)
    {
        foreach (var group in groups)
        {
            var names = group.Select(t => $"\"{t.Name}\"").ToList();
            if (names.Count > 1)
                conflicts.Add($"Templates {string.Join(", ", names)} {reason}.");
        }
    }

    private static Dictionary<string, string> TargetsById(IReadOnlyCollection<ProviderConfig> connections)
    {
        var targets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var connection in connections)
        {
            if (ConnectionTarget.KeyOf(connection) is { } key)
                targets[connection.Id] = key;
        }
        return targets;
    }

    private static string Target(string connectionId, Dictionary<string, string> targets) =>
        targets.GetValueOrDefault(connectionId, connectionId);

    private static bool SameTarget(string? existing, string? candidate, Dictionary<string, string> targets) =>
        !string.IsNullOrEmpty(existing) && !string.IsNullOrEmpty(candidate)
        && string.Equals(Target(existing, targets), Target(candidate, targets), StringComparison.Ordinal);

    private static bool SameName(string existing, string candidate) =>
        string.Equals(existing.Trim(), candidate.Trim(), StringComparison.OrdinalIgnoreCase);
}
