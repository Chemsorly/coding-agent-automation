using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="RunOutcomeDisplay"/> — the shared presentation of a run's final step.
/// The terminal-like steps (ConflictRestart, PrMerged, PrClosed) used to be shown as "Running" on the
/// Runs list and Overview, and the Run page offered "Cancel Pipeline" on them.
/// </summary>
public class RunOutcomeDisplayTests
{
    public static TheoryData<PipelineStep> AllSteps()
    {
        var data = new TheoryData<PipelineStep>();
        foreach (var step in Enum.GetValues<PipelineStep>())
            data.Add(step);
        return data;
    }

    private static PipelineRunSummary Run(PipelineStep finalStep, RunOutcome? outcome = null) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "1",
        IssueTitle = "t",
        FinalStep = finalStep,
        Outcome = outcome,
        StartedAtOffset = DateTimeOffset.UtcNow,
    };

    [Theory]
    [MemberData(nameof(AllSteps))]
    public void Classify_IsRunning_ExactlyWhenTheStepIsNotTerminal(PipelineStep step)
    {
        var running = RunOutcomeDisplay.Classify(step) == RunOutcomeGroup.Running;

        running.Should().Be(!step.IsTerminal(),
            "every terminal step (PipelineStepExtensions.IsTerminal) must map to an outcome, so a new terminal step can't silently render as Running");
        RunOutcomeDisplay.IsActive(step).Should().Be(running);
    }

    [Theory]
    [InlineData(PipelineStep.Completed, RunOutcomeGroup.Succeeded, "Completed", "step-completed")]
    [InlineData(PipelineStep.PrMerged, RunOutcomeGroup.Succeeded, "Merged", "step-completed")]
    [InlineData(PipelineStep.Failed, RunOutcomeGroup.Failed, "Failed", "step-failed")]
    [InlineData(PipelineStep.Cancelled, RunOutcomeGroup.Cancelled, "Cancelled", "step-cancelled")]
    [InlineData(PipelineStep.PrClosed, RunOutcomeGroup.Cancelled, "Closed", "step-cancelled")]
    [InlineData(PipelineStep.ConflictRestart, RunOutcomeGroup.Restarted, "Restarted", "step-restart")]
    [InlineData(PipelineStep.ReviewingCode, RunOutcomeGroup.Running, "Running", "step-running")]
    public void TerminalAndLiveSteps_MapToOutcomeLabelAndBadge(PipelineStep step, RunOutcomeGroup outcome, string label, string badgeClass)
    {
        RunOutcomeDisplay.Classify(step).Should().Be(outcome);
        RunOutcomeDisplay.Label(step).Should().Be(label);
        RunOutcomeDisplay.BadgeClass(step).Should().Be(badgeClass);
    }

    [Theory]
    [InlineData(PipelineStep.Completed, RunOutcome.NeedsRefinement, RunOutcomeGroup.Rejected, "Needs refinement", "step-rejected")]
    [InlineData(PipelineStep.Failed, RunOutcome.NeedsRefinement, RunOutcomeGroup.Rejected, "Needs refinement", "step-rejected")]
    [InlineData(PipelineStep.Completed, RunOutcome.WontDo, RunOutcomeGroup.Rejected, "Won't do", "step-rejected")]
    [InlineData(PipelineStep.PrMerged, RunOutcome.PrCreated, RunOutcomeGroup.Succeeded, "Merged", "step-completed")]
    [InlineData(PipelineStep.Failed, RunOutcome.Timeout, RunOutcomeGroup.Failed, "Failed", "step-failed")]
    [InlineData(PipelineStep.Failed, RunOutcome.DraftPr, RunOutcomeGroup.Failed, "Failed", "step-failed")]
    [InlineData(PipelineStep.Completed, RunOutcome.PrCreated, RunOutcomeGroup.Succeeded, "Completed", "step-completed")]
    [InlineData(PipelineStep.Failed, RunOutcome.Requeued, RunOutcomeGroup.Restarted, "Requeued", "step-restart")]
    [InlineData(PipelineStep.PrClosed, RunOutcome.Cancelled, RunOutcomeGroup.Cancelled, "Closed", "step-cancelled")]
    public void ClassifyLabelBadge_ByOutcome(
        PipelineStep step, RunOutcome outcome, RunOutcomeGroup group, string label, string badgeClass)
    {
        var run = Run(step, outcome);

        RunOutcomeDisplay.Classify(run).Should().Be(group);
        RunOutcomeDisplay.Label(run).Should().Be(label);
        RunOutcomeDisplay.BadgeClass(run).Should().Be(badgeClass);
    }

    [Fact]
    public void Classify_NoOutcome_FallsBackToFinalStep()
    {
        var failed = Run(PipelineStep.Failed, outcome: null);
        RunOutcomeDisplay.Classify(failed).Should().Be(RunOutcomeGroup.Failed);
        RunOutcomeDisplay.Label(failed).Should().Be("Failed");
        RunOutcomeDisplay.BadgeClass(failed).Should().Be("step-failed");

        var merged = Run(PipelineStep.PrMerged, outcome: null);
        RunOutcomeDisplay.Classify(merged).Should().Be(RunOutcomeGroup.Succeeded);
        RunOutcomeDisplay.Label(merged).Should().Be("Merged");
        RunOutcomeDisplay.BadgeClass(merged).Should().Be("step-completed");
    }

    [Fact]
    public void Classify_ActiveRun_IsRunning_EvenWithOutcome()
    {
        var run = Run(PipelineStep.GeneratingCode, RunOutcome.Failed);

        RunOutcomeDisplay.Classify(run).Should().Be(RunOutcomeGroup.Running);
        RunOutcomeDisplay.Label(run).Should().Be("Running");
        RunOutcomeDisplay.BadgeClass(run).Should().Be("step-running");
    }

    [Fact]
    public void OutcomesIn_CoversEveryOutcomeExactlyOnce()
    {
        RunOutcomeDisplay.OutcomesIn(RunOutcomeGroup.Running).Should().BeEmpty(
            "a live run has no stored outcome");

        foreach (var outcome in Enum.GetValues<RunOutcome>())
        {
            var groups = Enum.GetValues<RunOutcomeGroup>()
                .Where(g => RunOutcomeDisplay.OutcomesIn(g).Contains(outcome))
                .ToList();

            groups.Should().ContainSingle($"{outcome} must belong to exactly one outcome group");

            var run = Run(PipelineStep.Completed, outcome);
            RunOutcomeDisplay.Classify(run).Should().Be(groups[0],
                $"a Completed run with outcome {outcome} classifies into the group that lists it");
        }
    }

    [Fact]
    public void SuccessRate_IgnoresRestartedAndRunningRuns()
    {
        var runs = new[]
        {
            Run(PipelineStep.Completed),
            Run(PipelineStep.PrMerged),
            Run(PipelineStep.Failed),
            Run(PipelineStep.ConflictRestart),
            Run(PipelineStep.ConflictRestart),
            Run(PipelineStep.RunningQualityGates),
        };

        // 2 succeeded out of 3 decided runs; the restarts and the in-flight run don't count.
        RunOutcomeDisplay.SuccessRate(runs).Should().Be(67);
    }

    [Fact]
    public void SuccessRate_IgnoresRejectedRuns()
    {
        var runs = new[]
        {
            Run(PipelineStep.Completed, RunOutcome.Succeeded),
            Run(PipelineStep.Failed, RunOutcome.Failed),
            Run(PipelineStep.Completed, RunOutcome.NeedsRefinement),
            Run(PipelineStep.Completed, RunOutcome.WontDo),
        };

        // 1 succeeded out of 2 decided runs; the analysis gate rejections don't count.
        RunOutcomeDisplay.SuccessRate(runs).Should().Be(50);
    }

    [Fact]
    public void SuccessRate_IsNull_WhenNoRunReachedAnOutcome()
    {
        RunOutcomeDisplay.SuccessRate([Run(PipelineStep.ConflictRestart), Run(PipelineStep.GeneratingCode)])
            .Should().BeNull();
        RunOutcomeDisplay.SuccessRate([]).Should().BeNull();
    }
}
