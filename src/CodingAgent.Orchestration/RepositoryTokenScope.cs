using CodingAgent.Pipeline.Models;

namespace CodingAgent.Orchestration;

/// <summary>
/// The permission set of a GitHub App installation token vended to an agent. The server picks it from the run's stored
/// work item with <see cref="RepositoryTokenScopes"/>, never from what the agent asks for; anything it cannot place
/// gets <see cref="Read"/>.
/// </summary>
public enum RepositoryTokenScope
{
    /// <summary><c>contents: read</c>: clone and fetch only.</summary>
    Read,

    /// <summary><c>contents: read</c>, <c>pull_requests: write</c>: a code review posts its review on the pull request.</summary>
    Review,

    /// <summary><c>contents: read</c>, <c>issues: write</c>: a refactoring scan lists and creates issues.</summary>
    ReadAndIssues,

    /// <summary><c>contents: read</c>, <c>actions: read</c>: reads workflow runs and job logs (the CI token).</summary>
    CiRead,

    /// <summary>
    /// <c>contents: write</c>, <c>pull_requests: write</c>, <c>actions: read</c>: pushes the run's branch, opens and
    /// updates its pull request and reads CI. The repository token of an implementation or a rework run, and a
    /// writable brain's.
    /// </summary>
    Push
}

/// <summary>
/// Which token scope a run gets, by what the run does with its repository.
/// </summary>
public static class RepositoryTokenScopes
{
    /// <summary>
    /// The scope of the run's own repository token. Only a run that writes code pushes: an implementation run (rework of
    /// its own pull request included) its branch, and a rework run the branch of the pull request it was asked to change.
    /// A review only posts its review; a decomposition, a triage and a brain consolidation only clone; a refactoring
    /// scan keeps issue write for agents of an earlier release. An unknown run type gets <see cref="RepositoryTokenScope.Read"/>.
    /// </summary>
    public static RepositoryTokenScope ForRun(PipelineRunType runType, ConsolidationRunType? consolidationType) =>
        runType switch
        {
            PipelineRunType.Implementation or PipelineRunType.Rework => RepositoryTokenScope.Push,
            PipelineRunType.Review => RepositoryTokenScope.Review,
            PipelineRunType.DecompositionAnalysis or PipelineRunType.Decomposition or PipelineRunType.EpicReview
                or PipelineRunType.Triage => RepositoryTokenScope.Read,
            PipelineRunType.Consolidation when consolidationType == ConsolidationRunType.RefactoringDetection
                => RepositoryTokenScope.ReadAndIssues,
            _ => RepositoryTokenScope.Read
        };

    /// <summary>
    /// <see cref="ForRun"/> for a stored work item, whose task type stands for its run type. An unknown task type
    /// gets <see cref="RepositoryTokenScope.Read"/>.
    /// </summary>
    public static RepositoryTokenScope ForWorkItem(WorkItemTaskType taskType, ConsolidationRunType? consolidationType) =>
        taskType.ToDefaultRunTypeOrNull() is { } runType
            ? ForRun(runType, consolidationType)
            : RepositoryTokenScope.Read;

    /// <summary>
    /// The scope of the run's CI token: only a run that pushes waits on CI, so only it reads workflow runs.
    /// </summary>
    public static RepositoryTokenScope ForPipeline(RepositoryTokenScope runScope) =>
        runScope == RepositoryTokenScope.Push ? RepositoryTokenScope.CiRead : RepositoryTokenScope.Read;

    /// <summary>
    /// The scope of an issue tracker config handed to the run: issue write only for a run whose repository token has it.
    /// </summary>
    public static RepositoryTokenScope ForIssueTracker(RepositoryTokenScope runScope) =>
        runScope == RepositoryTokenScope.ReadAndIssues ? RepositoryTokenScope.ReadAndIssues : RepositoryTokenScope.Read;
}
