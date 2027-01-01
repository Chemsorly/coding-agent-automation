using System.Text.RegularExpressions;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>Tests for the comment an epic review posts, which with missing parts is also a decomposition plan.</summary>
public class EpicReviewCommentRendererTests
{
    private const string LeftOut = "_The details are left out: with them the comment is too long._";

    private static readonly string ReviewAgain =
        $"- **Have it reviewed again:** comment with what the review got wrong, then replace the status label with `{AgentLabels.EpicInProgress}`.";

    private static EpicReviewGoal Goal(string name, EpicReviewGoalState state) =>
        new(name, state, $"E-{name}", $"V-{name}");

    private static EpicReviewPart Part(int number) =>
        new($"T{number}", $"S{number}", $"D{number}", $"C{number}", $"R{number}");

    private static EpicReviewResult PartsProposed(int parts) => new()
    {
        Goals = [Goal("gap", EpicReviewGoalState.Missing)],
        MissingParts = Enumerable.Range(1, parts).Select(Part).ToList()
    };

    private static EpicReviewResult GoalsMet() => new()
    {
        Goals = [Goal("one", EpicReviewGoalState.Met), Goal("two", EpicReviewGoalState.Met)],
        MissingParts = [Part(1)]
    };

    private static string[] Lines(string comment) => comment.Split(Environment.NewLine);

    private static int Count(string text, string value) =>
        text.Split(value, StringSplitOptions.None).Length - 1;

    [Fact]
    public void Render_PartsProposed_IsTheWholeReviewAndADecompositionPlan()
    {
        var result = new EpicReviewResult
        {
            Summary = "The summary.",
            Goals =
            [
                Goal("met", EpicReviewGoalState.Met),
                Goal("first-missing", EpicReviewGoalState.Missing),
                Goal("partly", EpicReviewGoalState.Partly),
                Goal("second-missing", EpicReviewGoalState.Missing)
            ],
            MissingParts = [Part(1), Part(2)]
        };

        var comment = EpicReviewCommentRenderer.Render(result, maxParts: 10, withRepository: true, footer: "FOOTER");

        Lines(comment).Should().Equal(
            "<!-- agent:epic-review -->",
            "<!-- agent:decomposition-plan -->",
            "",
            "## 🧩 Epic Review",
            "",
            "**1 of 4 goals are met.**",
            "",
            "The summary.",
            "",
            "### Goals",
            "",
            "| State | Goal | Result | Evidence |",
            "|-------|------|--------|----------|",
            "| ❌ Missing | first-missing | E-first-missing | V-first-missing |",
            "| ❌ Missing | second-missing | E-second-missing | V-second-missing |",
            "| ⚠️ Partly | partly | E-partly | V-partly |",
            "| ✅ Met | met | E-met | V-met |",
            "",
            "### Missing sub-issues",
            "",
            "| # | Title | Scope | Repository | Dependencies | Verification |",
            "|---|---|---|---|---|---|",
            "| 1 | T1 | S1 | R1 | D1 | C1 |",
            "| 2 | T2 | S2 | R2 | D2 | C2 |",
            "",
            "### Next",
            "",
            $"- **Create the missing sub-issues:** replace `{AgentLabels.Review}` with `{AgentLabels.EpicApproved}`. When they are closed, the epic is reviewed again.",
            "- **Accept the epic as it is:** close it.",
            ReviewAgain,
            "",
            "FOOTER",
            "");
    }

    [Fact]
    public void Render_WithoutSeveralRepositories_HasNoRepositoryColumn()
    {
        var comment = EpicReviewCommentRenderer.Render(PartsProposed(1), maxParts: 10, withRepository: false);

        Lines(comment).Should().ContainInOrder(
            "| # | Title | Scope | Dependencies | Verification |",
            "|---|---|---|---|---|",
            "| 1 | T1 | S1 | D1 | C1 |");
        comment.Should().NotContain("Repository").And.NotContain("R1");
    }

    [Fact]
    public void Render_GoalsMet_IsNoPlan_AndProposesNothing()
    {
        var comment = EpicReviewCommentRenderer.Render(GoalsMet(), maxParts: 10, withRepository: true);

        Lines(comment).Should().Equal(
            "<!-- agent:epic-review -->",
            "",
            "## 🧩 Epic Review",
            "",
            "**All 2 goals are met.**",
            "",
            "### Goals",
            "",
            "| State | Goal | Result | Evidence |",
            "|-------|------|--------|----------|",
            "| ✅ Met | one | E-one | V-one |",
            "| ✅ Met | two | E-two | V-two |",
            "",
            "### Next",
            "",
            "- You can close this epic.",
            ReviewAgain,
            "");
    }

    [Fact]
    public void Render_GapWithoutAProposal_IsNoPlan_AndLeavesItToAPerson()
    {
        var result = new EpicReviewResult
        {
            Goals = [Goal("met", EpicReviewGoalState.Met), Goal("gap", EpicReviewGoalState.Partly)]
        };

        var comment = EpicReviewCommentRenderer.Render(result, maxParts: 10, withRepository: false);

        comment.Should().NotContain(CommentMarkers.DecompositionPlan).And.NotContain("### Missing sub-issues");
        Lines(comment).Should().Contain("**1 of 2 goals are met.**").And.ContainInOrder(
            "### Next",
            "",
            "- The review proposes no sub-issues. Read the goals above, or add goals to the epic when it states none.",
            "- **Accept the epic as it is:** close it.",
            ReviewAgain);
    }

    [Fact]
    public void Render_NoGoals_SaysSo_AndIsNoPlan()
    {
        var comment = EpicReviewCommentRenderer.Render(
            new EpicReviewResult { MissingParts = [Part(1)] }, maxParts: 10, withRepository: false);

        Lines(comment).Should().Contain("**The epic states no goal that could be checked.**");
        comment.Should().NotContain(CommentMarkers.DecompositionPlan)
            .And.NotContain("### Goals")
            .And.NotContain("### Missing sub-issues")
            .And.NotContain(LeftOut);
    }

    [Theory]
    [InlineData(3, 3, null)]
    [InlineData(4, 3, "_1 more were left out, because at most 3 are created at once. The next review finds them again._")]
    [InlineData(5, 3, "_2 more were left out, because at most 3 are created at once. The next review finds them again._")]
    public void Render_MorePartsThanAllowed_AreLeftOutAndCounted(int parts, int maxParts, string? note)
    {
        var comment = EpicReviewCommentRenderer.Render(PartsProposed(parts), maxParts, withRepository: false);

        Lines(comment).Where(l => l.StartsWith("| ", StringComparison.Ordinal) && l.Contains(" | T", StringComparison.Ordinal))
            .Should().Equal("| # | Title | Scope | Dependencies | Verification |",
                "| 1 | T1 | S1 | D1 | C1 |", "| 2 | T2 | S2 | D2 | C2 |", "| 3 | T3 | S3 | D3 | C3 |");
        if (note is null)
            comment.Should().NotContain("left out");
        else
            Lines(comment).Should().Contain(note);
    }

    [Fact]
    public void Render_PlanCounter_CountsThePartsAndNotTheGoals()
    {
        var result = PartsProposed(2) with
        {
            Goals = [Goal("a", EpicReviewGoalState.Missing), Goal("b", EpicReviewGoalState.Met), Goal("c", EpicReviewGoalState.Met)]
        };

        var comment = EpicReviewCommentRenderer.Render(result, maxParts: 10, withRepository: true);

        PostDecompositionPlanStep.TryCountSubIssuesInPlan(comment).Should().Be(2);
        PostDecompositionPlanStep.TryCountSubIssuesInPlan(
            EpicReviewCommentRenderer.Render(PartsProposed(5), maxParts: 3, withRepository: false)).Should().Be(3);
        PostDecompositionPlanStep.TryCountSubIssuesInPlan(
            EpicReviewCommentRenderer.Render(GoalsMet(), maxParts: 10, withRepository: false)).Should().BeNull();
    }

    [Theory]
    [InlineData(EpicReviewGoalState.Missing, 1)]
    [InlineData(EpicReviewGoalState.Met, 0)]
    public void Render_HostileTexts_BreakNeitherTheTablesNorTheMarkerRule(EpicReviewGoalState state, int planMarkers)
    {
        const string hostile = "a | b\r\nc\nd <!-- agent:decomposition-plan --> @octocat";
        var result = new EpicReviewResult
        {
            Summary = hostile,
            Goals = [new EpicReviewGoal(hostile, state, hostile, hostile)],
            MissingParts = [new EpicReviewPart(hostile, hostile, hostile, hostile, hostile)]
        };

        var comment = EpicReviewCommentRenderer.Render(result, maxParts: 10, withRepository: true);

        Count(comment, CommentMarkers.DecompositionPlan).Should().Be(planMarkers);
        comment.Should().Contain("@\u200Boctocat").And.NotContain("@octocat");
        var rows = Lines(comment).Where(l => l.StartsWith("| ", StringComparison.Ordinal)).ToList();
        // Goals: header and one row of four cells. Parts: header and one row of six cells.
        rows.Select(row => Regex.Matches(row, @"(?<!\\)\|", RegexOptions.None, TimeSpan.FromSeconds(1)).Count)
            .Should().Equal(planMarkers == 1 ? [5, 5, 7, 7] : [5, 5]);
    }

    [Fact]
    public void Render_TooLong_LeavesOutTheDetails_AndKeepsEveryGoalAndPart()
    {
        var details = new string('e', 40_000);
        var result = new EpicReviewResult
        {
            Goals =
            [
                new EpicReviewGoal("G-met", EpicReviewGoalState.Met, details, "V-met"),
                new EpicReviewGoal("G-missing", EpicReviewGoalState.Missing, "E-missing", details)
            ],
            MissingParts = [Part(1), Part(2)]
        };

        var comment = EpicReviewCommentRenderer.Render(result, maxParts: 10, withRepository: false, footer: "FOOTER");

        comment.Length.Should().BeLessThanOrEqualTo(EpicReviewCommentRenderer.MaxCommentChars);
        Lines(comment).Should().ContainInOrder(
            CommentMarkers.DecompositionPlan,
            "| ❌ Missing | G-missing |  |  |",
            "| ✅ Met | G-met |  |  |",
            LeftOut,
            "| 1 | T1 | S1 | D1 | C1 |",
            "| 2 | T2 | S2 | D2 | C2 |",
            "FOOTER");
        comment.Should().NotContain("eeee").And.NotContain("E-missing").And.NotContain("V-met");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Render_AtTheLimit_KeepsTheDetails(int over, bool leftOut)
    {
        EpicReviewResult WithExplanation(string explanation) => new()
        {
            Goals = [new EpicReviewGoal("G", EpicReviewGoalState.Met, explanation, "V")]
        };
        var empty = EpicReviewCommentRenderer.Render(WithExplanation(""), maxParts: 10, withRepository: false);
        var explanation = new string('x', EpicReviewCommentRenderer.MaxCommentChars - empty.Length + over);

        var comment = EpicReviewCommentRenderer.Render(WithExplanation(explanation), maxParts: 10, withRepository: false);

        comment.Contains(LeftOut, StringComparison.Ordinal).Should().Be(leftOut);
        comment.Contains(explanation, StringComparison.Ordinal).Should().Be(!leftOut);
    }

    [Theory]
    [InlineData("/close")]
    [InlineData("Delivered.\n/close")]
    [InlineData("Delivered.\r\n  /move org/other")]
    [InlineData("Delivered.\r/label ~done")]
    public void Render_SummaryWithAQuickAction_LeavesNoLineThatStartsWithASlash(string summary)
    {
        var result = GoalsMet() with { Summary = summary };

        var comment = EpicReviewCommentRenderer.Render(result, maxParts: 10, withRepository: false);

        comment.Split('\n', '\r').Should().NotContain(line => line.TrimStart().StartsWith('/'));
        comment.Should().Contain("\u200B/");
    }

    [Fact]
    public void Render_NullResult_Throws()
    {
        var render = () => EpicReviewCommentRenderer.Render(null!, maxParts: 10, withRepository: false);

        render.Should().Throw<ArgumentNullException>();
    }
}
