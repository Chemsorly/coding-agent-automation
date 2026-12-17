using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

public class PipelineRunResolveTerminalOutcomeTests
{
    [Theory]
    [InlineData(PipelineStep.Completed, AnalysisGateResult.WontDo, null, null, false, RunOutcome.WontDo)]
    [InlineData(PipelineStep.Failed, AnalysisGateResult.NotReady, null, null, false, RunOutcome.NeedsRefinement)]
    [InlineData(PipelineStep.Completed, AnalysisGateResult.NotReady, null, null, false, RunOutcome.NeedsRefinement)]
    [InlineData(PipelineStep.Completed, AnalysisGateResult.Ready, null, "https://github.com/test/repo/pull/7", false, RunOutcome.PrCreated)]
    [InlineData(PipelineStep.Failed, AnalysisGateResult.Ready, null, "https://github.com/test/repo/pull/7", true, RunOutcome.DraftPr)]
    [InlineData(PipelineStep.Failed, null, FailureReason.AgentError, "https://github.com/test/repo/pull/7", false, RunOutcome.Failed)]
    [InlineData(PipelineStep.Failed, null, FailureReason.Timeout, null, false, RunOutcome.Timeout)]
    [InlineData(PipelineStep.Failed, null, FailureReason.ProviderUnavailable, null, false, RunOutcome.Requeued)]
    [InlineData(PipelineStep.Failed, null, FailureReason.AgentError, null, false, RunOutcome.Failed)]
    [InlineData(PipelineStep.Cancelled, null, null, null, false, RunOutcome.Cancelled)]
    [InlineData(PipelineStep.PrClosed, null, null, null, false, RunOutcome.Cancelled)]
    [InlineData(PipelineStep.ConflictRestart, null, null, null, false, RunOutcome.ConflictRestart)]
    [InlineData(PipelineStep.Completed, null, null, null, false, RunOutcome.Succeeded)]
    public void ResolveTerminalOutcome_TerminalStep_MatchesTheHistoryOutcome(
        PipelineStep currentStep,
        AnalysisGateResult? analysisRecommendation,
        FailureReason? failureCategory,
        string? pullRequestUrl,
        bool isDraftPr,
        RunOutcome expected)
    {
        var run = new PipelineRun
        {
            RunId = "r1",
            IssueIdentifier = "42",
            IssueTitle = "Outcome test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            AnalysisRecommendation = analysisRecommendation,
            FailureCategory = failureCategory,
            PullRequestUrl = pullRequestUrl,
            IsDraftPr = isDraftPr
        };
        run.CurrentStep = currentStep;

        run.ResolveTerminalOutcome().Should().Be(expected);
        run.ResolveTerminalOutcome().Should().Be(run.ToSummary().Outcome);
    }

    [Fact]
    public void ResolveTerminalOutcome_NonTerminalStep_IsNull()
    {
        var run = new PipelineRun
        {
            RunId = "r1",
            IssueIdentifier = "42",
            IssueTitle = "Active run",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow
        };
        run.CurrentStep = PipelineStep.GeneratingCode;

        run.ResolveTerminalOutcome().Should().BeNull();
    }
}
