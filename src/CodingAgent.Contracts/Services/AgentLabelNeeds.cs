using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Which agent labels a tracker or a code repository needs: only those of the features its enabled templates switch
/// on, so a repository is not filled with labels nobody uses there. Pure.
/// </summary>
public static class AgentLabelNeeds
{
    /// <summary>Every run leaves one of these, on an issue and on a pull request.</summary>
    private static readonly string[] RunStates =
        [AgentLabels.InProgress, AgentLabels.Done, AgentLabels.Error, AgentLabels.Cancelled];

    /// <summary>Issues created by the pipeline carry the first; the second queues them.</summary>
    private static readonly string[] CreatedIssues = [AgentLabels.Generated, AgentLabels.Next];

    // A refactoring scan creates issues too, whatever the template's switches say.
    private static readonly string[] Implementation =
        [.. RunStates, .. CreatedIssues, AgentLabels.NeedsRefinement, AgentLabels.WontDo];

    private static readonly string[] Decomposition =
        [.. RunStates, .. CreatedIssues, AgentLabels.Epic, AgentLabels.EpicApproved, AgentLabels.EpicInProgress, AgentLabels.Review];

    private static readonly string[] Triage =
        [.. RunStates, .. CreatedIssues, AgentLabels.Triage, AgentLabels.Review, AgentLabels.WontDo];

    private static readonly string[] PullRequestReview = [.. RunStates, AgentLabels.Next];

    private static readonly string[] PullRequestRework = [.. RunStates, AgentLabels.Rework];

    /// <summary>What a tracker gets that no enabled template uses yet: the labels to have an issue implemented.</summary>
    public static IReadOnlySet<string> ForNewTracker { get; } = ToSet(Implementation);

    /// <summary>
    /// The labels of issue tracker <paramref name="trackerId"/>: those of the enabled templates that poll it, and, when
    /// it is a project's epic tracker, those of the epics and triages the project's templates run there. Empty when
    /// nothing uses it.
    /// </summary>
    public static IReadOnlySet<string> ForTracker(
        string trackerId, IEnumerable<PipelineJobTemplate> templates, IEnumerable<PipelineProject> projects)
    {
        ArgumentNullException.ThrowIfNull(templates);
        ArgumentNullException.ThrowIfNull(projects);

        var enabled = templates.Where(t => t.Enabled).ToList();
        var own = enabled.Where(t => SameId(t.IssueProviderId, trackerId)).ToList();
        var epicExecutors = projects
            .Where(p => p.Enabled && SameId(p.EpicIssueProviderId, trackerId))
            .SelectMany(p => enabled.Where(t => p.TemplateIds.Contains(t.Id, StringComparer.OrdinalIgnoreCase)))
            .ToList();

        var needed = new List<string>();
        if (own.Exists(t => t.ImplementationEnabled))
            needed.AddRange(Implementation);
        if (own.Concat(epicExecutors).Any(t => t.DecompositionEnabled))
            needed.AddRange(Decomposition);
        if (own.Concat(epicExecutors).Any(t => t.TriageEnabled))
            needed.AddRange(Triage);
        return ToSet(needed);
    }

    /// <summary>
    /// The labels for the pull requests of repository <paramref name="repositoryId"/>. On GitHub and GitLab they share
    /// one list with the issues of the same repository. Empty when no enabled template works on pull requests there.
    /// </summary>
    public static IReadOnlySet<string> ForRepository(string repositoryId, IEnumerable<PipelineJobTemplate> templates)
    {
        ArgumentNullException.ThrowIfNull(templates);

        var own = templates.Where(t => t.Enabled && SameId(t.RepoProviderId, repositoryId)).ToList();
        var needed = new List<string>();
        if (own.Exists(t => t.ReviewEnabled))
            needed.AddRange(PullRequestReview);
        if (own.Exists(t => t.ImplementationEnabled))
            needed.AddRange(PullRequestRework);
        return ToSet(needed);
    }

    private static bool SameId(string? id, string other) => string.Equals(id, other, StringComparison.OrdinalIgnoreCase);

    private static HashSet<string> ToSet(IEnumerable<string> labels) => new(labels, StringComparer.OrdinalIgnoreCase);
}
