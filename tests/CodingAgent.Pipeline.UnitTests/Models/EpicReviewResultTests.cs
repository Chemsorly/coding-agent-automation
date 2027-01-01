using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Models;

/// <summary>The outcome of an epic review follows from its goals.</summary>
public class EpicReviewResultTests
{
    private static EpicReviewGoal Goal(EpicReviewGoalState state) => new("A goal", state, "Why", "file:1");

    private static EpicReviewPart Part() => new("Title", "Scope", "None", "Criterion", "api");

    private static EpicReviewOutcome Outcome(IReadOnlyList<EpicReviewGoal> goals, params EpicReviewPart[] parts) =>
        new EpicReviewResult { Goals = goals, MissingParts = parts }.Outcome;

    [Fact]
    public void Outcome_AllGoalsMet_IsGoalsMet()
    {
        Outcome([Goal(EpicReviewGoalState.Met), Goal(EpicReviewGoalState.Met)]).Should().Be(EpicReviewOutcome.GoalsMet);
    }

    [Fact]
    public void Outcome_AllGoalsMetWithMissingParts_IsGoalsMet()
    {
        Outcome([Goal(EpicReviewGoalState.Met)], Part()).Should().Be(EpicReviewOutcome.GoalsMet);
    }

    [Theory]
    [InlineData(EpicReviewGoalState.Partly)]
    [InlineData(EpicReviewGoalState.Missing)]
    public void Outcome_GapWithAPart_IsPartsProposed(EpicReviewGoalState gap)
    {
        Outcome([Goal(EpicReviewGoalState.Met), Goal(gap)], Part()).Should().Be(EpicReviewOutcome.PartsProposed);
    }

    [Theory]
    [InlineData(EpicReviewGoalState.Partly)]
    [InlineData(EpicReviewGoalState.Missing)]
    public void Outcome_GapWithoutAPart_NeedsAPerson(EpicReviewGoalState gap)
    {
        Outcome([Goal(EpicReviewGoalState.Met), Goal(gap)]).Should().Be(EpicReviewOutcome.NeedsPerson);
    }

    [Fact]
    public void Outcome_NoGoalsButParts_NeedsAPerson()
    {
        Outcome([], Part()).Should().Be(EpicReviewOutcome.NeedsPerson);
    }
}
