using System.Diagnostics;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Extension methods for <see cref="WorkItemTaskType"/>.
/// </summary>
public static class WorkItemTaskTypeExtensions
{
    /// <summary>
    /// Maps a <see cref="WorkItemTaskType"/> to its canonical <see cref="PipelineRunType"/>.
    /// Pending items are always Phase 1 (analysis) for decomposition jobs.
    /// This is the single authoritative mapping in the codebase — all callers must use this
    /// rather than maintaining independent switch expressions or ternaries.
    /// </summary>
    /// <exception cref="UnreachableException">
    /// Thrown for any unrecognised <see cref="WorkItemTaskType"/> value to prevent silent
    /// fallback to a wrong run type when a new enum member is added in future.
    /// </exception>
    public static PipelineRunType ToDefaultRunType(this WorkItemTaskType taskType) => taskType switch
    {
        WorkItemTaskType.Implementation => PipelineRunType.Implementation,
        WorkItemTaskType.Review => PipelineRunType.Review,
        WorkItemTaskType.Decomposition => PipelineRunType.DecompositionAnalysis,
        WorkItemTaskType.Consolidation => PipelineRunType.Consolidation,
        WorkItemTaskType.Triage => PipelineRunType.Triage,
        WorkItemTaskType.Rework => PipelineRunType.Rework,
        _ => throw new UnreachableException($"Unhandled WorkItemTaskType: {taskType}")
    };

    /// <summary>
    /// Maps a <see cref="WorkItemTaskType"/> to its canonical <see cref="PipelineRunType"/>,
    /// returning <c>null</c> for any unrecognised value instead of throwing.
    /// Use this on paths where a graceful unknown-fallback is preferable to a hard failure
    /// (e.g. telemetry paths where <c>null</c> should produce an <c>"unknown"</c> tag).
    /// </summary>
    public static PipelineRunType? ToDefaultRunTypeOrNull(this WorkItemTaskType taskType) => taskType switch
    {
        WorkItemTaskType.Implementation => PipelineRunType.Implementation,
        WorkItemTaskType.Review => PipelineRunType.Review,
        WorkItemTaskType.Decomposition => PipelineRunType.DecompositionAnalysis,
        WorkItemTaskType.Consolidation => PipelineRunType.Consolidation,
        WorkItemTaskType.Triage => PipelineRunType.Triage,
        WorkItemTaskType.Rework => PipelineRunType.Rework,
        _ => null
    };

    /// <summary>
    /// True when the work item's subject is a pull request, so it is keyed by the repository and its labels are on the
    /// pull request. Do not use it inside an EF query.
    /// </summary>
    public static bool IsPullRequestWork(this WorkItemTaskType taskType) => taskType is WorkItemTaskType.Review or WorkItemTaskType.Rework;
}
