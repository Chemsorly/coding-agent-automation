using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

public class StepOrderTests
{
    private static readonly PipelineStep[] ImplementationRunOrder =
    [
        PipelineStep.Created,
        PipelineStep.CloningRepository,
        PipelineStep.RunningEnvironmentSetup,
        PipelineStep.SyncingBrainRepoPreRun,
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

    public static TheoryData<PipelineRunType, PipelineStep[]> RunOrders => new()
    {
        { PipelineRunType.Implementation, ImplementationRunOrder },
        { PipelineRunType.Rework, ImplementationRunOrder },
        {
            PipelineRunType.Review,
            [
                PipelineStep.Created,
                PipelineStep.CloningRepository,
                PipelineStep.RunningEnvironmentSetup,
                PipelineStep.CreatingBranch,
                PipelineStep.SyncingBrainRepoPreRun,
                PipelineStep.ExtractingLinkedIssues,
                PipelineStep.ReviewingCode,
                PipelineStep.PostingFindings,
                PipelineStep.Completed,
            ]
        },
        {
            PipelineRunType.DecompositionAnalysis,
            [
                PipelineStep.Created,
                PipelineStep.CloningRepository,
                PipelineStep.RunningEnvironmentSetup,
                PipelineStep.SyncingBrainRepoPreRun,
                PipelineStep.DownloadingOpenIssues,
                PipelineStep.ExploringCodebase,
                PipelineStep.GeneratingPlan,
                PipelineStep.ReviewingPlan,
                PipelineStep.PostingPlan,
                PipelineStep.Completed,
            ]
        },
        {
            PipelineRunType.Decomposition,
            [
                PipelineStep.Created,
                PipelineStep.CloningRepository,
                PipelineStep.RunningEnvironmentSetup,
                PipelineStep.SyncingBrainRepoPreRun,
                PipelineStep.DownloadingOpenIssues,
                PipelineStep.GeneratingSubIssues,
                PipelineStep.CreatingIssues,
                PipelineStep.PostingSummary,
                PipelineStep.Completed,
            ]
        },
        {
            PipelineRunType.EpicReview,
            [
                PipelineStep.Created,
                PipelineStep.CloningRepository,
                PipelineStep.RunningEnvironmentSetup,
                PipelineStep.SyncingBrainRepoPreRun,
                PipelineStep.DownloadingOpenIssues,
                PipelineStep.ReviewingEpic,
                PipelineStep.CheckingEpicReview,
                PipelineStep.PostingEpicReview,
                PipelineStep.Completed,
            ]
        },
        {
            PipelineRunType.Triage,
            [
                PipelineStep.Created,
                PipelineStep.CloningRepository,
                PipelineStep.RunningEnvironmentSetup,
                PipelineStep.SyncingBrainRepoPreRun,
                PipelineStep.DownloadingOpenIssues,
                PipelineStep.Investigating,
                PipelineStep.ReviewingRca,
                PipelineStep.ReportingRca,
                PipelineStep.Completed,
            ]
        },
        {
            // Refactoring scan steps, then brain consolidation steps.
            PipelineRunType.Consolidation,
            [
                PipelineStep.Created,
                PipelineStep.CloningRepository,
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
            ]
        },
    };

    [Theory]
    [MemberData(nameof(RunOrders))]
    public void GetOrder_GivesEachStepItsPositionInTheRunOrderOfItsType(PipelineRunType runType, PipelineStep[] runOrder)
    {
        var expected = Enum.GetValues<PipelineStep>()
            .ToDictionary(step => step, step => Array.IndexOf(runOrder, step));

        var actual = Enum.GetValues<PipelineStep>()
            .ToDictionary(step => step, step => StepOrder.GetOrder(step, runType));

        actual.Should().Equal(expected);
    }

    [Fact]
    public void GetOrder_EveryRunType_HasItsRunOrderCovered()
    {
        RunOrders.Count.Should().Be(Enum.GetValues<PipelineRunType>().Length);
    }

    [Theory]
    [InlineData(PipelineStep.Failed)]
    [InlineData(PipelineStep.Cancelled)]
    [InlineData(PipelineStep.ConflictRestart)]
    [InlineData(PipelineStep.PrMerged)]
    [InlineData(PipelineStep.PrClosed)]
    public void GetOrder_EndedState_ReturnsNegativeOne(PipelineStep ended)
    {
        foreach (var runType in Enum.GetValues<PipelineRunType>())
            StepOrder.GetOrder(ended, runType).Should().Be(-1, "{0} is an ended state, not a step of a {1} run", ended, runType);
    }

    [Fact]
    public void GetOrder_UnknownRunType_UsesTheImplementationOrder()
    {
        foreach (var step in Enum.GetValues<PipelineStep>())
        {
            StepOrder.GetOrder(step, (PipelineRunType)999)
                .Should().Be(StepOrder.GetOrder(step, PipelineRunType.Implementation), "step {0}", step);
        }
    }

    [Theory]
    [InlineData(PipelineStep.CloningRepository, PipelineStep.GeneratingCode, PipelineStep.GeneratingCode)]
    [InlineData(PipelineStep.GeneratingCode, PipelineStep.AnalyzingCode, PipelineStep.GeneratingCode)]
    [InlineData(PipelineStep.GeneratingCode, PipelineStep.GeneratingCode, PipelineStep.GeneratingCode)]
    [InlineData(PipelineStep.GeneratingCode, PipelineStep.Failed, PipelineStep.GeneratingCode)]
    [InlineData(PipelineStep.GeneratingCode, PipelineStep.PrMerged, PipelineStep.GeneratingCode)]
    public void Advance_MovesTheMarkOnlyToALaterStep(PipelineStep mark, PipelineStep step, PipelineStep expected)
    {
        StepOrder.Advance(mark, step, PipelineRunType.Implementation).Should().Be(expected);
    }

    /// <summary>A review run creates the branch before the brain sync, an implementation run after it.</summary>
    [Theory]
    [InlineData(PipelineRunType.Review, PipelineStep.SyncingBrainRepoPreRun)]
    [InlineData(PipelineRunType.Implementation, PipelineStep.CreatingBranch)]
    public void Advance_FollowsTheRunOrderOfTheRunType(PipelineRunType runType, PipelineStep expected)
    {
        StepOrder.Advance(PipelineStep.SyncingBrainRepoPreRun, PipelineStep.CreatingBranch, runType).Should().Be(expected);
    }
}
