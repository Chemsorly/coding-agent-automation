using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>
/// Guards the integer ordinals of <see cref="PipelineStep"/> values.
/// These ordinals are serialized as integers over MessagePack (SignalR wire protocol)
/// in ActiveJobState.CurrentStep, HeartbeatMessage.CurrentStep, and JobCompletionPayload.FinalStep.
/// If these ordinals ever shift, agents and the orchestrator will misinterpret step values,
/// causing silent pipeline state corruption.
/// </summary>
public sealed class PipelineStepOrdinalStabilityTests
{
    [Theory]
    [InlineData(PipelineStep.Created, 0)]
    [InlineData(PipelineStep.CloningRepository, 1)]
    [InlineData(PipelineStep.SyncingBrainRepoPreRun, 2)]
    [InlineData(PipelineStep.CreatingBranch, 3)]
    [InlineData(PipelineStep.VerifyingBaseline, 4)]
    [InlineData(PipelineStep.AnalyzingCode, 5)]
    [InlineData(PipelineStep.ReviewingAnalysis, 6)]
    [InlineData(PipelineStep.PostingAnalysis, 7)]
    [InlineData(PipelineStep.GeneratingCode, 8)]
    [InlineData(PipelineStep.ReviewingCode, 9)]
    [InlineData(PipelineStep.RunningQualityGates, 10)]
    [InlineData(PipelineStep.PreparingForPullRequest, 11)]
    [InlineData(PipelineStep.FinalizingPullRequest, 12)]
    [InlineData(PipelineStep.ReflectingOnRun, 14)]
    [InlineData(PipelineStep.SyncingBrainRepoPostRun, 15)]
    [InlineData(PipelineStep.Completed, 16)]
    [InlineData(PipelineStep.Failed, 17)]
    [InlineData(PipelineStep.Cancelled, 18)]
    [InlineData(PipelineStep.ExtractingLinkedIssues, 19)]
    [InlineData(PipelineStep.PostingFindings, 20)]
    [InlineData(PipelineStep.DownloadingOpenIssues, 21)]
    [InlineData(PipelineStep.ExploringCodebase, 22)]
    [InlineData(PipelineStep.GeneratingPlan, 23)]
    [InlineData(PipelineStep.ReviewingPlan, 24)]
    [InlineData(PipelineStep.PostingPlan, 25)]
    [InlineData(PipelineStep.GeneratingSubIssues, 26)]
    [InlineData(PipelineStep.CreatingIssues, 27)]
    [InlineData(PipelineStep.PostingSummary, 28)]
    [InlineData(PipelineStep.RunningEnvironmentSetup, 29)]
    [InlineData(PipelineStep.ConflictRestart, 30)]
    [InlineData(PipelineStep.PrMerged, 31)]
    [InlineData(PipelineStep.PrClosed, 32)]
    [InlineData(PipelineStep.CheckingDroppedIdentifiers, 33)]
    [InlineData(PipelineStep.AnalyzingHotspots, 34)]
    [InlineData(PipelineStep.ReadingIssueContext, 35)]
    [InlineData(PipelineStep.ExtractingConventions, 36)]
    [InlineData(PipelineStep.DetectingFindings, 37)]
    [InlineData(PipelineStep.AggregatingProposals, 38)]
    [InlineData(PipelineStep.ReviewingProposals, 39)]
    [InlineData(PipelineStep.CreatingRefactoringIssues, 40)]
    [InlineData(PipelineStep.ConsolidatingKnowledge, 41)]
    [InlineData(PipelineStep.ReviewingBrainChanges, 42)]
    [InlineData(PipelineStep.PushingBrainChanges, 43)]
    [InlineData(PipelineStep.Investigating, 47)]
    [InlineData(PipelineStep.ReviewingRca, 48)]
    [InlineData(PipelineStep.ReportingRca, 49)]
    [InlineData(PipelineStep.AwaitingBaseline, 50)]
    [InlineData(PipelineStep.ReviewingEpic, 51)]
    [InlineData(PipelineStep.CheckingEpicReview, 52)]
    [InlineData(PipelineStep.PostingEpicReview, 53)]
    public void Member_HasExpectedOrdinal(PipelineStep step, int expectedOrdinal)
    {
        ((int)step).Should().Be(expectedOrdinal);
    }

    [Fact]
    public void EnumHasExactly50Members()
    {
        // Guard against adding new members without updating the ordinal stability test.
        // If a new step is added, this test forces the developer to add a corresponding
        // [InlineData] assertion above and verify the wire protocol is not broken.
        Enum.GetValues<PipelineStep>().Should().HaveCount(50);
    }

    [Fact]
    public void MaxOrdinalIs53()
    {
        // Documents the current maximum ordinal value.
        // New members MUST use the next sequential value (54, 55, ...).
        // Ordinals 44–46 remain vacant within the consolidation reservation range.
        var maxOrdinal = Enum.GetValues<PipelineStep>().Cast<int>().Max();
        maxOrdinal.Should().Be(53);
    }
}
