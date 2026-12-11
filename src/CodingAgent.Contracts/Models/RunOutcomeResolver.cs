namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Decides the <see cref="RunOutcome"/> of a finished run. The single source of the outcome rules:
/// telemetry (<c>RunOutcomeTelemetry.DeriveOutcome</c>) and the run summary both call it.
/// </summary>
public static class RunOutcomeResolver
{
    /// <summary>Resolves the outcome. The order of the checks is significant.</summary>
    /// <param name="status">The terminal work item status.</param>
    /// <param name="finalStep">The run's final step, or null when unknown (no completion payload).</param>
    /// <param name="analysisRecommendation">The analysis gate's verdict, or null when the gate did not run.</param>
    /// <param name="failureReason">The structured failure category, or null.</param>
    /// <param name="pullRequestUrl">The pull request URL, or null when no pull request exists.</param>
    /// <param name="isDraftPr">Whether the pull request is a draft.</param>
    public static RunOutcome Resolve(
        WorkItemStatus status,
        PipelineStep? finalStep,
        AnalysisGateResult? analysisRecommendation,
        FailureReason? failureReason,
        string? pullRequestUrl,
        bool isDraftPr)
    {
        if (status == WorkItemStatus.Cancelled)
            return RunOutcome.Cancelled;
        if (finalStep == PipelineStep.ConflictRestart)
            return RunOutcome.ConflictRestart;
        if (analysisRecommendation == AnalysisGateResult.WontDo)
            return RunOutcome.WontDo;
        if (analysisRecommendation == AnalysisGateResult.NotReady)
            return RunOutcome.NeedsRefinement;
        if (failureReason == FailureReason.ProviderUnavailable)
            return RunOutcome.Requeued;
        if (!string.IsNullOrEmpty(pullRequestUrl))
        {
            if (isDraftPr)
                return RunOutcome.DraftPr;
            if (status == WorkItemStatus.Succeeded)
                return RunOutcome.PrCreated;
        }
        if (failureReason == FailureReason.Timeout)
            return RunOutcome.Timeout;
        return status == WorkItemStatus.Succeeded ? RunOutcome.Succeeded : RunOutcome.Failed;
    }
}
