using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Which comment of an epic is its current plan. A plan comes from phase 1 or from an epic review that proposes missing
/// sub-issues. A review that proposes none ends the plan before it: its sub-issues exist already.
/// </summary>
internal static class EpicPlanComments
{
    /// <summary>The current plan, or null when there is none. Comments are oldest first; a marker counts only by a verified author.</summary>
    public static IssueComment? FindCurrent(IReadOnlyList<IssueComment> comments)
    {
        for (var i = comments.Count - 1; i >= 0; i--)
        {
            if (IsPlan(comments[i]))
                return comments[i];
            if (IsReview(comments[i]))
                return null;
        }

        return null;
    }

    /// <summary>The comments without the plans that are not <paramref name="current"/>. The others keep their order.</summary>
    public static IReadOnlyList<IssueComment> WithoutOtherPlans(IReadOnlyList<IssueComment> comments, IssueComment current) =>
        comments.Where(c => ReferenceEquals(c, current) || !IsPlan(c)).ToList();

    /// <summary>Whether an epic review wrote the comment.</summary>
    public static bool IsReview(IssueComment comment) => comment.HasVerifiedMarker(CommentMarkers.EpicReview);

    private static bool IsPlan(IssueComment comment) => comment.HasVerifiedMarker(CommentMarkers.DecompositionPlan);
}
