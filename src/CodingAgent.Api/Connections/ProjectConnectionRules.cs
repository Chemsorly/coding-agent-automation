using CodingAgent.Api.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Connections;

/// <summary>
/// The rules for connections that a project owns, on the rows read under the connection lock (spec 062 DD4). A text never
/// names what the user cannot read.
/// </summary>
internal sealed record ProjectConnectionRules(ConnectionState State, PipelineProject Project, IUserAccess Access)
{
    /// <summary>For <see cref="TemplateBindingRules.Validate"/>: whether a refusal may name this template.</summary>
    public static Func<string, bool> MayName(ConnectionState state, IUserAccess access) =>
        templateId => access.CanRead(state.ProjectOf(templateId)?.Id);

    /// <summary>
    /// Why the project cannot own a second connection to the same target, or null. Compared with its own connections of the
    /// same kind and role and with those its templates name.
    /// </summary>
    public string? DuplicateRefusal(ProviderConfig connection)
    {
        var target = ConnectionTarget.KeyOf(connection);
        var named = State.Templates.Where(IsOwn)
            .SelectMany(t => new[] { t.RepoProviderId, t.IssueProviderId, t.BrainProviderId, t.PipelineProviderId })
            .OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var first = State.Connections.Values
            .Where(c => c.Kind == connection.Kind && c.RepositoryRole == connection.RepositoryRole && !IsSame(c.Id, connection.Id))
            .Where(c => ConnectionUseRules.IsOwnedBy(c, Project.Id) || named.Contains(c.Id))
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(c => target is not null && ConnectionTarget.KeyOf(c) == target);
        return first is null ? null : $"The project already has a connection to this repository: \"{first.DisplayName}\".";
    }

    /// <summary>
    /// Why an owned connection cannot be changed or deleted, or null: another project uses it, which only a move on an
    /// earlier release can leave behind.
    /// </summary>
    public string? ForeignUseRefusal(ProviderConfig connection)
    {
        var uses = ConnectionUseRules.BlockingUses(connection.Id, Project.Id, State.Templates, State.Projects);
        if (uses.Count == 0)
            return null;
        return Access.IsGlobalAdmin
            ? $"\"{connection.DisplayName}\" is also used by {string.Join(", ", uses)}."
            : $"\"{connection.DisplayName}\" is also used in another project. Ask a global admin.";
    }

    /// <summary>
    /// Why <paramref name="stored"/> cannot become <paramref name="changed"/>, or null. Pointing a connection in use at
    /// another repository or tracker must not reach what another project already has.
    /// </summary>
    public string? ChangeRefusal(ProviderConfig stored, ProviderConfig changed)
    {
        if (ForeignUseRefusal(stored) is { } foreign)
            return foreign;
        var isAnotherRole = stored.RepositoryRole != changed.RepositoryRole;
        if (isAnotherRole && ConnectionReferences.Find(stored.Id, State.Templates, State.Projects) is { Count: > 0 } uses)
            return ConnectionReferences.RoleRefusalText(stored.DisplayName, uses);

        var isAnotherTarget = ConnectionTarget.KeyOf(stored) != ConnectionTarget.KeyOf(changed);
        if (!isAnotherTarget && !isAnotherRole)
            return null;
        return DuplicateRefusal(changed) ?? (isAnotherTarget ? NewTargetRefusal(changed) : null);
    }

    private string? NewTargetRefusal(ProviderConfig changed)
    {
        var after = State.With(changed);
        var users = after.Templates.Where(IsOwn).Where(t => IsSame(t.RepoProviderId, changed.Id) || IsSame(t.IssueProviderId, changed.Id));
        foreach (var template in users)
        {
            var refusal = TemplateBindingRules.Validate(
                    template, Project.Id, after.Templates, after.Projects, [.. after.Connections.Values], MayName(after, Access))
                ?? EpicsRefusal(template);
            if (refusal is not null)
                return refusal;
        }
        if (!IsSame(Project.EpicIssueProviderId, changed.Id))
            return null;
        return EpicTrackerRules.EpicTrackerRefusal(
            changed.Id, Project.Id, after.Projects, after.Connections, Access.IsGlobalAdmin ? null : after.Templates);

        string? EpicsRefusal(PipelineJobTemplate template) => Access.IsGlobalAdmin || !IsSame(template.IssueProviderId, changed.Id)
            ? null
            : EpicTrackerRules.RepositoryTrackerRefusal(changed.Id, Project.Id, after.Projects, after.Connections);
    }

    private bool IsOwn(PipelineJobTemplate template) => Project.TemplateIds.Contains(template.Id, StringComparer.OrdinalIgnoreCase);

    private static bool IsSame(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
