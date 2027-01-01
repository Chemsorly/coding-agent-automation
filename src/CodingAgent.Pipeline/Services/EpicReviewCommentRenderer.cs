using System.Text;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Renders the comment an epic review posts on the epic. With missing parts it is also a decomposition plan: it
/// carries <see cref="CommentMarkers.DecompositionPlan"/>, so phase 2 creates the parts once a person approves.
/// </summary>
public static class EpicReviewCommentRenderer
{
    /// <summary>GitHub accepts 65,536 characters.</summary>
    internal const int MaxCommentChars = 60_000;

    /// <param name="result">The review's result.</param>
    /// <param name="maxParts">The most sub-issues phase 2 creates at once.</param>
    /// <param name="withRepository">Whether the project has several repositories, so that each part names its own.</param>
    /// <param name="footer">The footer of the pipeline's posts.</param>
    public static string Render(EpicReviewResult result, int maxParts, bool withRepository, string? footer = null)
    {
        ArgumentNullException.ThrowIfNull(result);

        var full = Render(result, maxParts, withRepository, footer, withDetails: true);
        // Whole cells go, never a part of one: half a secret would no longer be masked
        return full.Length <= MaxCommentChars ? full : Render(result, maxParts, withRepository, footer, withDetails: false);
    }

    private static string Render(EpicReviewResult result, int maxParts, bool withRepository, string? footer, bool withDetails)
    {
        var outcome = result.Outcome;
        var sb = new StringBuilder();
        sb.AppendLine(CommentMarkers.EpicReview);
        // NOTE [WARNING]: An epic with a phase 1 plan now gets a second comment with the decomposition-plan marker, and
        // nothing tells the phase 2 agent which to use: DecompositionStep uses the newest only as an existence check and
        // writes all comments to issue-context.md, DecompositionPromptBuilder.cs:176-177 names "the plan comment" by
        // marker alone, and the dedup list holds only open agent:generated issues, so after approving a PartsProposed
        // review the delivered first-round parts can be created again (recently closed issues in .agent/open-issues/
        // only partly guard this). Not fixed here: the issue prescribes this code and forbids changing phase 2, and a
        // sentence in the comment saying that its table replaces every earlier plan would change the expected lines of
        // an existing renderer test. Name it in the PR description as a follow-up.
        if (outcome == EpicReviewOutcome.PartsProposed)
            sb.AppendLine(CommentMarkers.DecompositionPlan);
        sb.AppendLine();
        sb.AppendLine("## 🧩 Epic Review");
        sb.AppendLine();
        sb.AppendLine(Heading(result, outcome));
        sb.AppendLine();
        if (result.Summary.Length > 0)
        {
            // The summary starts at the start of a line, where GitLab reads "/close" and the like as a quick action
            sb.AppendLine(PullRequestReworkComment.Neutralize(result.Summary));
            sb.AppendLine();
        }

        AppendGoals(sb, result.Goals, withDetails);
        if (outcome == EpicReviewOutcome.PartsProposed)
            AppendParts(sb, result.MissingParts, maxParts, withRepository);
        AppendNextSteps(sb, outcome);

        if (footer is not null)
        {
            sb.AppendLine();
            sb.AppendLine(footer);
        }

        return sb.ToString();
    }

    private static string Heading(EpicReviewResult result, EpicReviewOutcome outcome)
    {
        if (result.Goals.Count == 0)
            return "**The epic states no goal that could be checked.**";
        var met = result.Goals.Count(g => g.State == EpicReviewGoalState.Met);
        return outcome == EpicReviewOutcome.GoalsMet
            ? $"**All {met} goals are met.**"
            : $"**{met} of {result.Goals.Count} goals are met.**";
    }

    private static void AppendGoals(StringBuilder sb, IReadOnlyList<EpicReviewGoal> goals, bool withDetails)
    {
        if (goals.Count == 0)
            return;

        sb.AppendLine("### Goals");
        sb.AppendLine();
        sb.AppendLine("| State | Goal | Result | Evidence |");
        sb.AppendLine("|-------|------|--------|----------|");
        // What is not met comes first: it is what the reader has to act on
        foreach (var goal in goals.OrderByDescending(g => g.State))
        {
            var state = goal.State switch
            {
                EpicReviewGoalState.Met => "✅ Met",
                EpicReviewGoalState.Partly => "⚠️ Partly",
                _ => "❌ Missing"
            };
            sb.AppendLine($"| {state} | {Cell(goal.Goal)} | {(withDetails ? Cell(goal.Explanation) : "")} | {(withDetails ? Cell(goal.Evidence) : "")} |");
        }
        sb.AppendLine();
        if (!withDetails)
        {
            sb.AppendLine("_The details are left out: with them the comment is too long._");
            sb.AppendLine();
        }
    }

    private static void AppendParts(StringBuilder sb, IReadOnlyList<EpicReviewPart> parts, int maxParts, bool withRepository)
    {
        sb.AppendLine("### Missing sub-issues");
        sb.AppendLine();
        sb.AppendLine(withRepository
            ? "| # | Title | Scope | Repository | Dependencies | Verification |"
            : "| # | Title | Scope | Dependencies | Verification |");
        sb.AppendLine(withRepository ? "|---|---|---|---|---|---|" : "|---|---|---|---|---|");
        for (var i = 0; i < parts.Count && i < maxParts; i++)
        {
            var part = parts[i];
            var repository = withRepository ? $" {Cell(part.Repository)} |" : "";
            sb.AppendLine($"| {i + 1} | {Cell(part.Title)} | {Cell(part.Scope)} |{repository} {Cell(part.Dependencies)} | {Cell(part.Verification)} |");
        }
        sb.AppendLine();
        if (parts.Count > maxParts)
        {
            sb.AppendLine($"_{parts.Count - maxParts} more were left out, because at most {maxParts} are created at once. The next review finds them again._");
            sb.AppendLine();
        }
    }

    private static void AppendNextSteps(StringBuilder sb, EpicReviewOutcome outcome)
    {
        sb.AppendLine("### Next");
        sb.AppendLine();
        switch (outcome)
        {
            case EpicReviewOutcome.GoalsMet:
                sb.AppendLine("- You can close this epic.");
                break;
            case EpicReviewOutcome.PartsProposed:
                sb.AppendLine($"- **Create the missing sub-issues:** replace `{AgentLabels.Review}` with `{AgentLabels.EpicApproved}`. When they are closed, the epic is reviewed again.");
                sb.AppendLine("- **Accept the epic as it is:** close it.");
                break;
            default:
                sb.AppendLine("- The review proposes no sub-issues. Read the goals above, or add goals to the epic when it states none.");
                sb.AppendLine("- **Accept the epic as it is:** close it.");
                break;
        }
        sb.AppendLine($"- **Have it reviewed again:** comment with what the review got wrong, then replace the status label with `{AgentLabels.EpicInProgress}`.");
    }

    private static string Cell(string text) => MarkdownTableHelper.SanitizeTableCell(TextSanitizer.SanitizeMarkdown(text));
}
