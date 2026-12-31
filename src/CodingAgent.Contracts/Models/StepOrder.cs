namespace CodingAgent.Pipeline.Models;

/// <summary>
/// The order of the steps of a run, one list per <see cref="PipelineRunType"/>. A step's position in the list of its
/// run type is its order; the enum values say nothing about it, and run types differ (a review run creates the
/// branch before the brain sync, an implementation run after it).
/// </summary>
/// <remarks>
/// Each list follows the steps <c>AgentStepPipelineBuilder</c> adds for the run type and holds every step the
/// sidebar shows for it, with <see cref="PipelineStep.Completed"/> last. The ended states
/// (<see cref="PipelineStep.Failed"/>, <see cref="PipelineStep.Cancelled"/>,
/// <see cref="PipelineStep.ConflictRestart"/>, <see cref="PipelineStep.PrMerged"/> and
/// <see cref="PipelineStep.PrClosed"/>) are in no list.
/// </remarks>
public static class StepOrder
{
    private static readonly PipelineStep[] _cloning =
    [
        PipelineStep.Created,
        PipelineStep.CloningRepository,
    ];

    private static readonly PipelineStep[] _workspaceSetup =
    [
        .. _cloning,
        PipelineStep.RunningEnvironmentSetup,
    ];

    private static readonly PipelineStep[] _preparation =
    [
        .. _workspaceSetup,
        PipelineStep.SyncingBrainRepoPreRun,
    ];

    private static readonly PipelineStep[] _openIssuesDownload =
    [
        .. _preparation,
        PipelineStep.DownloadingOpenIssues,
    ];

    private static readonly PipelineStep[] _implementation =
    [
        .. _preparation,
        PipelineStep.CreatingBranch,
        PipelineStep.VerifyingBaseline,
        PipelineStep.AnalyzingCode,
        PipelineStep.ReviewingAnalysis,
        PipelineStep.PostingAnalysis,
        PipelineStep.AwaitingBaseline,
        PipelineStep.GeneratingCode,
        PipelineStep.CheckingDroppedIdentifiers,
        PipelineStep.ReviewingCode,
        PipelineStep.RunningQualityGates,
        PipelineStep.PreparingForPullRequest,
        PipelineStep.FinalizingPullRequest,
        PipelineStep.ReflectingOnRun,
        PipelineStep.SyncingBrainRepoPostRun,
        PipelineStep.Completed,
    ];

    // A review run has no environment setup step, but the sidebar shows its card.
    private static readonly PipelineStep[] _review =
    [
        .. _workspaceSetup,
        PipelineStep.CreatingBranch,
        PipelineStep.SyncingBrainRepoPreRun,
        PipelineStep.ExtractingLinkedIssues,
        PipelineStep.ReviewingCode,
        PipelineStep.PostingFindings,
        PipelineStep.Completed,
    ];

    private static readonly PipelineStep[] _decompositionAnalysis =
    [
        .. _openIssuesDownload,
        PipelineStep.ExploringCodebase,
        PipelineStep.GeneratingPlan,
        PipelineStep.ReviewingPlan,
        PipelineStep.PostingPlan,
        PipelineStep.Completed,
    ];

    private static readonly PipelineStep[] _decomposition =
    [
        .. _openIssuesDownload,
        PipelineStep.GeneratingSubIssues,
        PipelineStep.CreatingIssues,
        PipelineStep.PostingSummary,
        PipelineStep.Completed,
    ];

    private static readonly PipelineStep[] _epicReview =
    [
        .. _openIssuesDownload,
        PipelineStep.ReviewingEpic,
        PipelineStep.CheckingEpicReview,
        PipelineStep.PostingEpicReview,
        PipelineStep.Completed,
    ];

    private static readonly PipelineStep[] _triage =
    [
        .. _openIssuesDownload,
        PipelineStep.Investigating,
        PipelineStep.ReviewingRca,
        PipelineStep.ReportingRca,
        PipelineStep.Completed,
    ];

    // One run type for both kinds, refactoring scan and brain consolidation: their steps don't overlap.
    private static readonly PipelineStep[] _consolidation =
    [
        .. _cloning,
        PipelineStep.AnalyzingHotspots,
        PipelineStep.ReadingIssueContext,
        PipelineStep.ExtractingConventions,
        PipelineStep.DetectingFindings,
        PipelineStep.AggregatingProposals,
        PipelineStep.ReviewingProposals,
        PipelineStep.CreatingRefactoringIssues,
        PipelineStep.ConsolidatingKnowledge,
        PipelineStep.ReviewingBrainChanges,
        PipelineStep.PushingBrainChanges,
        PipelineStep.Completed,
    ];

    /// <summary>
    /// The position of <paramref name="step"/> in the run order of <paramref name="runType"/>, or -1 when a run of
    /// that type does not have it. A run type without a list of its own uses the implementation list.
    /// </summary>
    public static int GetOrder(PipelineStep step, PipelineRunType runType)
    {
        var steps = runType switch
        {
            PipelineRunType.Review => _review,
            PipelineRunType.DecompositionAnalysis => _decompositionAnalysis,
            PipelineRunType.Decomposition => _decomposition,
            PipelineRunType.EpicReview => _epicReview,
            PipelineRunType.Triage => _triage,
            PipelineRunType.Consolidation => _consolidation,
            _ => _implementation,
        };
        return Array.IndexOf(steps, step);
    }

    /// <summary>
    /// The high-water mark of a run after it reported <paramref name="step"/>: the mark only advances, so it stays
    /// when the step is not later than it in the run order of <paramref name="runType"/>.
    /// </summary>
    public static PipelineStep Advance(PipelineStep highWaterMark, PipelineStep step, PipelineRunType runType) =>
        GetOrder(step, runType) > GetOrder(highWaterMark, runType) ? step : highWaterMark;
}
