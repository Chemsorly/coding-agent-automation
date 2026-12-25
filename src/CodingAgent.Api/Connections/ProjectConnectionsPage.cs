using CodingAgent.Api.Ui;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Connections;

/// <summary>
/// Reads the Connections tab of a project. A global brain shows its ID and name only, and of the quality gates and reviewers
/// only the name and labels, because project admins cannot read what they run.
/// </summary>
internal static class ProjectConnectionsPage
{
    /// <summary>Null when the project does not exist.</summary>
    public static async Task<UiProjectConnections?> LoadAsync(
        string projectId, IConfigurationStore store, IReadOnlyList<string> allowedServers, IUserAccess access, CancellationToken ct)
    {
        var state = await ConnectionState.LoadAsync(store, ct);
        if (state.Project(projectId) is not { } project)
            return null;
        var config = await store.LoadPipelineConfigAsync(ct);
        // All that are switched on, in the order they run: the form shows which of them the entered labels pick.
        var gates = (await store.LoadQualityGateConfigsAsync(ct)).Where(g => g.Enabled)
            .OrderBy(g => g.ExecutionOrder).ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(g => new UiLabelTarget(g.DisplayName, g.MatchLabels)).ToList();
        var reviewers = (await store.LoadReviewerConfigsAsync(ct)).Where(r => r.Enabled)
            .OrderBy(r => r.ExecutionOrder).ThenBy(r => r.DisplayName, StringComparer.OrdinalIgnoreCase)
            .Select(r => new UiLabelTarget(r.DisplayName, r.MatchLabels)).ToList();
        var rules = new ProjectConnectionRules(state, project, access);
        return new UiProjectConnections(
            state.Connections.Values.Where(c => ConnectionUseRules.IsOwnedBy(c, project.Id))
                .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase).ThenBy(c => c.Id, StringComparer.Ordinal)
                .Select(c => Row(c, rules, config)).ToList(),
            state.Connections.Values
                .Where(c => c is { OwnerProjectId: null, Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Brain })
                .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
                .Select(c => new UiConnectionName(c.Id, c.DisplayName)).ToList(),
            EpicTrackerName(project, state),
            allowedServers,
            gates.Concat(reviewers).SelectMany(t => t.Labels)
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Math.Max(0, config.AutoBrainConsolidationAfterRuns))
        {
            QualityGates = gates,
            Reviewers = reviewers,
        };
    }

    private static UiProjectConnection Row(ProviderConfig connection, ProjectConnectionRules rules, PipelineConfiguration config)
    {
        var (state, project) = (rules.State, rules.Project);
        var own = state.Templates.Where(t => project.TemplateIds.Contains(t.Id, StringComparer.OrdinalIgnoreCase)).ToList();
        var uses = ConnectionReferences.Find(connection.Id, own, [project]).ToList();
        if (rules.ForeignUseRefusal(connection) is not null)
            uses.Add("another project");

        var row = new UiProjectConnection(UiSecretMask.Redact(connection), uses);
        if (connection is not { Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Brain })
            return row;
        var (templateId, unavailable) = Review(connection, own, project, config);
        return row with { ReviewTemplateId = templateId, ReviewUnavailable = unavailable };
    }

    /// <summary>A review starts from an enabled repository that uses the brain and may write to it.</summary>
    private static (string? TemplateId, string? Unavailable) Review(
        ProviderConfig brain, IEnumerable<PipelineJobTemplate> own, PipelineProject project, PipelineConfiguration config)
    {
        var users = TemplateOrder.ByName(own, t => t.Name, t => t.Id)
            .Where(t => string.Equals(t.BrainProviderId, brain.Id, StringComparison.OrdinalIgnoreCase)).ToList();
        if (users.Count == 0)
            return (null, "No repository uses this brain.");
        var enabled = users.Where(t => t.Enabled).ToList();
        if (enabled.Count == 0)
            return (null, "Every repository that uses this brain is switched off.");
        var first = enabled.FirstOrDefault(t => !ConsolidationTemplateFilter.IsBrainReadOnly(t, project, config));
        return first is null ? (null, "This brain is read-only for every repository that uses it.") : (first.Id, null);
    }

    private static string? EpicTrackerName(PipelineProject project, ConnectionState state) =>
        string.IsNullOrEmpty(project.EpicIssueProviderId)
            ? null
            : state.Connections.GetValueOrDefault(project.EpicIssueProviderId)?.DisplayName ?? project.EpicIssueProviderId;
}
