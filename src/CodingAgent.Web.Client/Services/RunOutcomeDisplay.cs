using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Services;

/// <summary>
/// The outcome bucket a run falls into, derived from its <see cref="PipelineRunSummary.FinalStep"/>.
/// </summary>
public enum RunOutcomeGroup
{
    /// <summary>Not terminal yet — the run is still in flight.</summary>
    Running,

    /// <summary><see cref="PipelineStep.Completed"/> or <see cref="PipelineStep.PrMerged"/> (the work is done).</summary>
    Succeeded,

    /// <summary><see cref="PipelineStep.Failed"/>.</summary>
    Failed,

    /// <summary><see cref="PipelineStep.Cancelled"/> or <see cref="PipelineStep.PrClosed"/>.</summary>
    Cancelled,

    /// <summary>
    /// <see cref="PipelineStep.ConflictRestart"/> — superseded by a re-dispatched run for the same issue,
    /// so it is neither a success nor a failure.
    /// </summary>
    Restarted,

    /// <summary>The analysis gate returned the issue: needs refinement or won't do.</summary>
    Rejected,
}

/// <summary>
/// Single source of truth for presenting a run's <see cref="PipelineRunSummary.FinalStep"/>: whether the
/// run is still live, its outcome bucket, its badge label and its badge CSS class.
/// Pages used to carry their own switches and disagreed about the terminal-like steps
/// (<see cref="PipelineStep.ConflictRestart"/>, <see cref="PipelineStep.PrMerged"/>,
/// <see cref="PipelineStep.PrClosed"/>): the Runs list and Overview showed finished runs as running, and
/// the Run page offered "Cancel Pipeline" on them.
/// </summary>
public static class RunOutcomeDisplay
{
    /// <summary>True while the run has not reached a terminal step (see <see cref="PipelineStepExtensions.IsTerminal"/>).</summary>
    public static bool IsActive(PipelineStep finalStep) => !finalStep.IsTerminal();

    public static RunOutcomeGroup Classify(PipelineStep finalStep) => finalStep switch
    {
        PipelineStep.Completed or PipelineStep.PrMerged => RunOutcomeGroup.Succeeded,
        PipelineStep.Failed => RunOutcomeGroup.Failed,
        PipelineStep.Cancelled or PipelineStep.PrClosed => RunOutcomeGroup.Cancelled,
        PipelineStep.ConflictRestart => RunOutcomeGroup.Restarted,
        _ => RunOutcomeGroup.Running,
    };

    /// <summary>The run's outcome group: by its stored outcome, or by its final step when it has none.</summary>
    public static RunOutcomeGroup Classify(PipelineRunSummary run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!run.FinalStep.IsTerminal())
            return RunOutcomeGroup.Running;
        return run.Outcome switch
        {
            RunOutcome.Succeeded or RunOutcome.PrCreated => RunOutcomeGroup.Succeeded,
            RunOutcome.NeedsRefinement or RunOutcome.WontDo => RunOutcomeGroup.Rejected,
            RunOutcome.Failed or RunOutcome.Timeout or RunOutcome.DraftPr => RunOutcomeGroup.Failed,
            RunOutcome.Cancelled => RunOutcomeGroup.Cancelled,
            RunOutcome.ConflictRestart or RunOutcome.Requeued => RunOutcomeGroup.Restarted,
            _ => Classify(run.FinalStep),
        };
    }

    public static string Label(PipelineStep finalStep) => finalStep switch
    {
        PipelineStep.Completed => "Completed",
        PipelineStep.Failed => "Failed",
        PipelineStep.Cancelled => "Cancelled",
        PipelineStep.ConflictRestart => "Restarted",
        PipelineStep.PrMerged => "Merged",
        PipelineStep.PrClosed => "Closed",
        _ => "Running",
    };

    /// <summary>Badge text: names the gate verdicts and requeues, otherwise the final step's label.</summary>
    public static string Label(PipelineRunSummary run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (!run.FinalStep.IsTerminal())
            return Label(run.FinalStep);
        return run.Outcome switch
        {
            RunOutcome.NeedsRefinement => "Needs refinement",
            RunOutcome.WontDo => "Won't do",
            RunOutcome.Requeued => "Requeued",
            _ => Label(run.FinalStep),
        };
    }

    public static string BadgeClass(PipelineStep finalStep) => GroupBadgeClass(Classify(finalStep));

    public static string BadgeClass(PipelineRunSummary run) => GroupBadgeClass(Classify(run));

    private static string GroupBadgeClass(RunOutcomeGroup group) => group switch
    {
        RunOutcomeGroup.Succeeded => "step-completed",
        RunOutcomeGroup.Failed => "step-failed",
        RunOutcomeGroup.Cancelled => "step-cancelled",
        RunOutcomeGroup.Restarted => "step-restart",
        RunOutcomeGroup.Rejected => "step-rejected",
        _ => "step-running",
    };

    /// <summary>The outcomes that make up <paramref name="group"/>; empty for <see cref="RunOutcomeGroup.Running"/>.</summary>
    public static RunOutcome[] OutcomesIn(RunOutcomeGroup group) => group switch
    {
        RunOutcomeGroup.Succeeded => [RunOutcome.Succeeded, RunOutcome.PrCreated],
        RunOutcomeGroup.Rejected => [RunOutcome.NeedsRefinement, RunOutcome.WontDo],
        RunOutcomeGroup.Failed => [RunOutcome.Failed, RunOutcome.Timeout, RunOutcome.DraftPr],
        RunOutcomeGroup.Cancelled => [RunOutcome.Cancelled],
        RunOutcomeGroup.Restarted => [RunOutcome.ConflictRestart, RunOutcome.Requeued],
        _ => [],
    };

    /// <summary>
    /// Success rate in percent over runs that reached an outcome (succeeded, failed or cancelled).
    /// Running and restarted runs are excluded: a restart is carried on by the re-dispatched run.
    /// Rejected runs (the analysis gate returned the issue) are excluded: the gate did its job, the issue
    /// was not ready or needs no change.
    /// Consolidation runs are excluded: they have no issue-level success/failure semantics and
    /// would skew the rate (issue #3025).
    /// Returns null when no run in <paramref name="runs"/> reached an outcome.
    /// </summary>
    public static int? SuccessRate(IEnumerable<PipelineRunSummary> runs)
    {
        ArgumentNullException.ThrowIfNull(runs);

        int succeeded = 0, decided = 0;
        foreach (var outcome in runs
            .Where(r => r.RunType != PipelineRunType.Consolidation)
            .Select(r => Classify(r)))
        {
            if (outcome is RunOutcomeGroup.Running or RunOutcomeGroup.Restarted or RunOutcomeGroup.Rejected)
                continue;
            decided++;
            if (outcome == RunOutcomeGroup.Succeeded)
                succeeded++;
        }

        return decided == 0 ? null : (int)Math.Round(100.0 * succeeded / decided);
    }
}
