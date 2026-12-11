using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Tests for <see cref="RunOutcomeResolver"/> — the single source of a finished run's outcome rules.
/// The ordering of the checks is significant: a later rule must not override an earlier one.
/// </summary>
public class RunOutcomeResolverTests
{
    [Theory]
    [InlineData(WorkItemStatus.Cancelled, null, null, null, null, false, RunOutcome.Cancelled)]
    [InlineData(WorkItemStatus.Succeeded, PipelineStep.ConflictRestart, null, null, null, false, RunOutcome.ConflictRestart)]
    [InlineData(WorkItemStatus.Succeeded, PipelineStep.Completed, AnalysisGateResult.WontDo, null, null, false, RunOutcome.WontDo)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, AnalysisGateResult.NotReady, FailureReason.GateRejected, null, false, RunOutcome.NeedsRefinement)]
    [InlineData(WorkItemStatus.Succeeded, PipelineStep.Completed, AnalysisGateResult.NotReady, null, null, false, RunOutcome.NeedsRefinement)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, FailureReason.ProviderUnavailable, null, false, RunOutcome.Requeued)]
    [InlineData(WorkItemStatus.Succeeded, PipelineStep.Completed, AnalysisGateResult.Ready, null, "https://example/pr/1", false, RunOutcome.PrCreated)]
    [InlineData(WorkItemStatus.Succeeded, PipelineStep.Completed, AnalysisGateResult.Ready, null, "https://example/pr/1", true, RunOutcome.DraftPr)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, null, "https://example/pr/1", true, RunOutcome.DraftPr)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, FailureReason.AgentError, "https://example/pr/1", false, RunOutcome.Failed)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, FailureReason.Timeout, null, false, RunOutcome.Timeout)]
    [InlineData(WorkItemStatus.Succeeded, PipelineStep.Completed, null, null, null, false, RunOutcome.Succeeded)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, FailureReason.AgentError, null, false, RunOutcome.Failed)]
    [InlineData(WorkItemStatus.Failed, null, null, null, null, false, RunOutcome.Failed)]
    public void Resolve_EachRule_ReturnsItsOutcome(
        WorkItemStatus status,
        PipelineStep? finalStep,
        AnalysisGateResult? analysisRecommendation,
        FailureReason? failureReason,
        string? pullRequestUrl,
        bool isDraftPr,
        RunOutcome expected)
    {
        RunOutcomeResolver.Resolve(
                status, finalStep, analysisRecommendation, failureReason, pullRequestUrl, isDraftPr)
            .Should().Be(expected);
    }

    [Theory]
    [InlineData(WorkItemStatus.Cancelled, null, AnalysisGateResult.NotReady, null, null, false, RunOutcome.Cancelled)]
    [InlineData(WorkItemStatus.Succeeded, PipelineStep.ConflictRestart, AnalysisGateResult.WontDo, null, null, false, RunOutcome.ConflictRestart)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, FailureReason.ProviderUnavailable, "https://example/pr/1", false, RunOutcome.Requeued)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, FailureReason.Timeout, "https://example/pr/1", true, RunOutcome.DraftPr)]
    [InlineData(WorkItemStatus.Failed, PipelineStep.Failed, null, FailureReason.Timeout, "https://example/pr/1", false, RunOutcome.Timeout)]
    public void Resolve_PrecedenceOrder_IsKept(
        WorkItemStatus status,
        PipelineStep? finalStep,
        AnalysisGateResult? analysisRecommendation,
        FailureReason? failureReason,
        string? pullRequestUrl,
        bool isDraftPr,
        RunOutcome expected)
    {
        RunOutcomeResolver.Resolve(
                status, finalStep, analysisRecommendation, failureReason, pullRequestUrl, isDraftPr)
            .Should().Be(expected);
    }

    [Theory]
    [InlineData(RunOutcome.Succeeded, 0)]
    [InlineData(RunOutcome.PrCreated, 1)]
    [InlineData(RunOutcome.DraftPr, 2)]
    [InlineData(RunOutcome.WontDo, 3)]
    [InlineData(RunOutcome.NeedsRefinement, 4)]
    [InlineData(RunOutcome.Failed, 5)]
    [InlineData(RunOutcome.Timeout, 6)]
    [InlineData(RunOutcome.Cancelled, 7)]
    [InlineData(RunOutcome.ConflictRestart, 8)]
    [InlineData(RunOutcome.Requeued, 9)]
    public void RunOutcome_Values_AreStable(RunOutcome outcome, int expectedValue)
    {
        // RunOutcome is stored as an integer in the PipelineRuns table. Never reorder or renumber.
        ((int)outcome).Should().Be(expectedValue);
    }
}
