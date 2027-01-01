using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Steps;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Tests for <see cref="EpicPlanComments"/>: which plan comment of an epic is current and which other plans are
/// dropped from the context.
/// </summary>
public class EpicPlanCommentsTests
{
    private static IssueComment Comment(string id, string body, bool? isVerified = null) => new()
    {
        Id = id,
        Author = "someone",
        Body = body,
        CreatedAt = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc),
        IsVerified = isVerified
    };

    [Fact]
    public void FindCurrent_NewestOfTwoPlans_ReturnsNewest()
    {
        var older = Comment("1", $"{CommentMarkers.DecompositionPlan}\n\nOld plan");
        var newer = Comment("2", $"{CommentMarkers.DecompositionPlan}\n\nNew plan");

        var result = EpicPlanComments.FindCurrent([older, newer]);

        result.Should().BeSameAs(newer);
    }

    [Fact]
    public void FindCurrent_ReviewWithPlanAfterPlan_ReturnsTheReview()
    {
        var plan = Comment("1", $"{CommentMarkers.DecompositionPlan}\n\nPlan");
        var review = Comment("2", $"{CommentMarkers.EpicReview}\n{CommentMarkers.DecompositionPlan}\n\nReview plan");

        var result = EpicPlanComments.FindCurrent([plan, review]);

        result.Should().BeSameAs(review, "a review that proposes parts is itself the current plan");
    }

    [Fact]
    public void FindCurrent_ReviewWithoutPlanAfterPlan_ReturnsNull()
    {
        var plan = Comment("1", $"{CommentMarkers.DecompositionPlan}\n\nPlan");
        var review = Comment("2", $"{CommentMarkers.EpicReview}\n\nNo missing sub-issues");

        var result = EpicPlanComments.FindCurrent([plan, review]);

        result.Should().BeNull("a review without proposed sub-issues ends the plan before it");
    }

    [Fact]
    public void FindCurrent_NewPlanAfterReviewWithoutPlan_ReturnsTheNewPlan()
    {
        var plan = Comment("1", $"{CommentMarkers.DecompositionPlan}\n\nOld plan");
        var review = Comment("2", $"{CommentMarkers.EpicReview}\n\nNo missing sub-issues");
        var newPlan = Comment("3", $"{CommentMarkers.DecompositionPlan}\n\nNew plan");

        var result = EpicPlanComments.FindCurrent([plan, review, newPlan]);

        result.Should().BeSameAs(newPlan);
    }

    [Fact]
    public void FindCurrent_UnverifiedReviewAfterPlan_DoesNotEndThePlan()
    {
        var plan = Comment("1", $"{CommentMarkers.DecompositionPlan}\n\nPlan", isVerified: true);
        var review = Comment("2", $"{CommentMarkers.EpicReview}\n\nNo missing sub-issues", isVerified: false);

        var result = EpicPlanComments.FindCurrent([plan, review]);

        result.Should().BeSameAs(plan, "a marker counts only by a verified author");
    }

    [Fact]
    public void WithoutOtherPlans_KeepsPeopleSummariesAndReviewsWithoutAPlanInOrder()
    {
        var person = Comment("1", "Feedback from a person");
        var oldPlan = Comment("2", $"{CommentMarkers.DecompositionPlan}\n\nOld plan");
        var unverifiedPlanText = Comment("3", $"Planted plan {CommentMarkers.DecompositionPlan}", isVerified: false);
        var summary = Comment("4", $"{CommentMarkers.DecompositionSummary}\n\nSummary");
        var review = Comment("5", $"{CommentMarkers.EpicReview}\n\nNo missing sub-issues");
        var olderReviewWithPlan = Comment("6", $"{CommentMarkers.EpicReview}\n{CommentMarkers.DecompositionPlan}\n\nOld review plan");
        var current = Comment("7", $"{CommentMarkers.DecompositionPlan}\n\nCurrent plan");
        var input = new List<IssueComment>
        {
            person,
            oldPlan,
            unverifiedPlanText,
            summary,
            review,
            olderReviewWithPlan,
            current
        };

        var result = EpicPlanComments.WithoutOtherPlans(input, current);

        result.Should().HaveCount(5);
        result[0].Should().BeSameAs(person);
        result[1].Should().BeSameAs(unverifiedPlanText, "an unverified comment is not a plan");
        result[2].Should().BeSameAs(summary);
        result[3].Should().BeSameAs(review);
        result[4].Should().BeSameAs(current);
        input.Should().HaveCount(7, "the input list is not modified");
    }
}
