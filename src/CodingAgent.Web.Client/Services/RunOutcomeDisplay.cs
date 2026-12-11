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

    public static string BadgeClass(PipelineStep finalStep) => Classify(finalStep) switch
    {
        RunOutcomeGroup.Succeeded => "step-completed",
        RunOutcomeGroup.Failed => "step-failed",
        RunOutcomeGroup.Cancelled => "step-cancelled",
        RunOutcomeGroup.Restarted => "step-restart",
        _ => "step-running",
    };

    /// <summary>
    /// Success rate in percent over runs that reached an outcome (succeeded, failed or cancelled).
    /// Running and restarted runs are excluded: a restart is carried on by the re-dispatched run.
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
            .Select(r => Classify(r.FinalStep)))
        {
            if (outcome is RunOutcomeGroup.Running or RunOutcomeGroup.Restarted)
                continue;
            decided++;
            if (outcome == RunOutcomeGroup.Succeeded)
                succeeded++;
        }

        return decided == 0 ? null : (int)Math.Round(100.0 * succeeded / decided);
    }
}
