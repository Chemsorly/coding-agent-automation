using System.Reflection;
using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.AgentGateway;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Round-trips the metadata written by <see cref="PipelineSignalRReporter.BuildStepMetadata"/> through
/// <see cref="StepMetadataApplier.Apply"/> so a key written but not read, or read but not written, fails.
/// </summary>
public class StepMetadataRoundTripTests
{
    private static readonly string[] s_ExpectedKeys = typeof(StepMetadataKeys)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(f => f.IsLiteral && !f.IsInitOnly)
        .Select(f => (string)f.GetRawConstantValue()!)
        .ToArray();

    [Fact]
    public void BuildStepMetadata_FullRun_RoundTripsEveryKeyToTheApiRun()
    {
        var source = FullyFilledRun();
        var metadata = PipelineSignalRReporter.BuildStepMetadata(source, PipelineStep.Completed);

        metadata.Should().NotBeNull();
        metadata!.Keys.Should().BeEquivalentTo(s_ExpectedKeys,
            "every shared key must be written by the agent so the round trip can exercise every reader");

        var target = EmptyRun();
        StepMetadataApplier.Apply(target, metadata);

        AssertRoundTripped(source, target);
    }

    [Fact]
    public void BuildStepMetadata_WithoutPullRequest_OmitsAllPullRequestKeys()
    {
        var run = new PipelineRun
        {
            RunId = "run-no-pr",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            RunType = PipelineRunType.Implementation,
            BranchName = "feature/no-pr"
        };

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.Completed);

        metadata.Should().NotBeNull();
        metadata!.Should().NotContainKey(StepMetadataKeys.PullRequestUrl);
        metadata.Should().NotContainKey(StepMetadataKeys.PullRequestNumber);
        metadata.Should().NotContainKey(StepMetadataKeys.IsDraftPr);
    }

    [Fact]
    public void BuildStepMetadata_WithPullRequest_CarriesUrlNumberAndDraftTogether()
    {
        var run = FullyFilledRun();
        run.IsDraftPr = true;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.FinalizingPullRequest);

        metadata.Should().NotBeNull();
        metadata![StepMetadataKeys.PullRequestUrl].Should().Be(run.PullRequestUrl);
        metadata[StepMetadataKeys.PullRequestNumber].Should().Be(run.PullRequestNumber);
        metadata[StepMetadataKeys.IsDraftPr].Should().Be("True");
    }

    [Fact]
    public void BuildStepMetadata_WithPullRequestAndUnknownNumber_CarriesEmptyNumberWithUrlAndDraft()
    {
        var run = FullyFilledRun();
        run.PullRequestNumber = null;
        run.IsDraftPr = true;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.FinalizingPullRequest);

        metadata.Should().NotBeNull();
        metadata![StepMetadataKeys.PullRequestUrl].Should().Be(run.PullRequestUrl);
        metadata[StepMetadataKeys.PullRequestNumber].Should().BeEmpty();
        metadata[StepMetadataKeys.IsDraftPr].Should().Be("True");

        var target = EmptyRun();
        target.PullRequestNumber = "99";
        StepMetadataApplier.Apply(target, metadata);
        target.PullRequestUrl.Should().Be(run.PullRequestUrl);
        target.PullRequestNumber.Should().Be("99", "an empty metadata number must not erase an existing number");
        target.IsDraftPr.Should().BeTrue();
    }

    [Fact]
    public void ApplyingMarkedReadyMetadata_ReplacesTheDraftState()
    {
        var run = FullyFilledRun();
        run.IsDraftPr = true;
        var draftMetadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.FinalizingPullRequest);
        var apiRun = EmptyRun();
        StepMetadataApplier.Apply(apiRun, draftMetadata!);
        apiRun.IsDraftPr.Should().BeTrue();

        run.IsDraftPr = false;
        var readyMetadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.ReflectingOnRun);
        StepMetadataApplier.Apply(apiRun, readyMetadata!);

        readyMetadata![StepMetadataKeys.IsDraftPr].Should().Be("False");
        apiRun.IsDraftPr.Should().BeFalse("the ready state must replace the draft state the API already holds");
    }

    private static PipelineRun EmptyRun() => new()
    {
        RunId = "run-empty",
        IssueIdentifier = "owner/repo#1",
        IssueTitle = "Test",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp"
    };

    private static PipelineRun FullyFilledRun()
    {
        var run = new PipelineRun
        {
            RunId = "run-full",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            RunType = PipelineRunType.Implementation,
            BranchName = "feature/full",
            BaselineHealthPassed = true,
            AnalysisSkipped = true,
            BrainSkillsResult = "injected",
            BrainSkillsBytes = 2048,
            BrainSkillsCommit = "abc123",
            FilesChangedCount = 4,
            LinesAdded = 100,
            LinesRemoved = 20,
            CodeReviewIterationsTotal = 3,
            CodeReviewIterationsCompleted = 2,
            CodeReviewIterationInProgress = 1,
            CodeReviewAgentsRun = new[] { "security-agent", "style-agent" },
            OpenIssuesDownloaded = 7,
            DecompositionSubIssuesCreated = 5,
            DecompositionSubIssuesAttempted = 6,
            RetryCount = 2,
            InfrastructureRetryCount = 1,
            TotalTokens = 75000,
            TotalCost = 1.23m,
            PullRequestUrl = "https://github.com/org/repo/pull/42",
            PullRequestNumber = "42",
            IsDraftPr = true
        };
        run.SetCodeReviewCounts(3, 5, 7);
        return run;
    }

    private static void AssertRoundTripped(PipelineRun source, PipelineRun target)
    {
        target.BranchName.Should().Be(source.BranchName);
        target.BaselineHealthPassed.Should().Be(source.BaselineHealthPassed);
        target.AnalysisSkipped.Should().Be(source.AnalysisSkipped);
        target.BrainSkillsResult.Should().Be(source.BrainSkillsResult);
        target.BrainSkillsBytes.Should().Be(source.BrainSkillsBytes);
        target.BrainSkillsCommit.Should().Be(source.BrainSkillsCommit);
        target.FilesChangedCount.Should().Be(source.FilesChangedCount);
        target.LinesAdded.Should().Be(source.LinesAdded);
        target.LinesRemoved.Should().Be(source.LinesRemoved);
        target.CodeReviewIterationsTotal.Should().Be(source.CodeReviewIterationsTotal);
        target.CodeReviewIterationsCompleted.Should().Be(source.CodeReviewIterationsCompleted);
        target.CodeReviewIterationInProgress.Should().Be(source.CodeReviewIterationInProgress);
        target.CodeReviewCriticalCount.Should().Be(source.CodeReviewCriticalCount);
        target.CodeReviewWarningCount.Should().Be(source.CodeReviewWarningCount);
        target.CodeReviewSuggestionCount.Should().Be(source.CodeReviewSuggestionCount);
        target.CodeReviewAgentsRun.Should().BeEquivalentTo(source.CodeReviewAgentsRun);
        target.OpenIssuesDownloaded.Should().Be(source.OpenIssuesDownloaded);
        target.DecompositionSubIssuesCreated.Should().Be(source.DecompositionSubIssuesCreated);
        target.DecompositionSubIssuesAttempted.Should().Be(source.DecompositionSubIssuesAttempted);
        target.RetryCount.Should().Be(source.RetryCount);
        target.InfrastructureRetryCount.Should().Be(source.InfrastructureRetryCount);
        target.TotalTokens.Should().Be(source.TotalTokens);
        target.TotalCost.Should().Be(source.TotalCost);
        target.PullRequestUrl.Should().Be(source.PullRequestUrl);
        target.PullRequestNumber.Should().Be(source.PullRequestNumber);
        target.IsDraftPr.Should().Be(source.IsDraftPr);
    }
}
