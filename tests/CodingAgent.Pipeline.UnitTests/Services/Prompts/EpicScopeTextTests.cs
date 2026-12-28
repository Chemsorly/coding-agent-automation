using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.UnitTests.Helpers;

namespace CodingAgent.Pipeline.UnitTests.Services.Prompts;

/// <summary>Tests for <see cref="EpicScopeText"/>, the "Scope boundary" section of a run on one part of an epic.</summary>
public class EpicScopeTextTests
{
    private const string Rule = "The rule.";
    private const string Open = "open: another run builds it. Do not build it.";

    private static readonly EpicPart OwnPart = EpicScopeTestData.Part(42, "The service");

    [Fact]
    public void NoEpic_NoOwnUrl_OrNoOtherPart_GivesNoSection()
    {
        // Each case lacks exactly one thing, so only that one decides.
        var scope = EpicScopeTestData.Epic(OwnPart, EpicScopeTestData.Part(43, "The page"));

        EpicScopeText.Build(null, EpicScopeTestData.OwnIssueUrl, Rule).Should().BeNull("the issue is no part of an epic");
        EpicScopeText.Build(scope, null, Rule).Should().BeNull("the run's own issue cannot be told apart");
        EpicScopeText.Build(scope, "", Rule).Should().BeNull("the run's own issue cannot be told apart");
        EpicScopeText.Build(EpicScopeTestData.Epic(OwnPart), EpicScopeTestData.OwnIssueUrl, Rule)
            .Should().BeNull("the only part is the run's own issue");
    }

    [Fact]
    public void ListsOpenPartsFirst_AndLeavesOutTheRunsOwnIssue()
    {
        var scope = EpicScopeTestData.Epic(
            EpicScopeTestData.Part(44, "Zeta", closed: true, closeReason: "completed"),
            OwnPart,
            EpicScopeTestData.Part(45, "Beta"),
            EpicScopeTestData.Part(43, "Alpha"));

        var section = EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule);

        section.Should().Be(string.Join("\n",
            "## Scope boundary",
            "",
            "This issue is one part of the epic #1 \"Rebuild the checkout\". Every other part has its own issue and its own run:",
            "",
            $"- #45 Beta — {Open}",
            $"- #43 Alpha — {Open}",
            "- #44 Zeta — done: check the code and use it. Do not build it again.",
            "",
            Rule));
    }

    [Theory]
    [InlineData(false, null, false, Open)]
    [InlineData(true, "completed", false, "done: check the code and use it. Do not build it again.")]
    [InlineData(true, "completed", true, "closed, in another repository: its code is not in this workspace.")]
    [InlineData(true, null, false, "closed: check that it is in the code before you rely on it. Do not build it.")]
    [InlineData(true, null, true, "closed, in another repository: its code is not in this workspace.")]
    [InlineData(true, "not_planned", false, "closed without being built. Do not build it.")]
    [InlineData(true, "not_planned", true, "closed without being built. Do not build it.")]
    [InlineData(true, "duplicate", false, "closed without being built. Do not build it.")]
    public void EachState_HasItsOwnWording(bool closed, string? closeReason, bool otherRepository, string expected)
    {
        var url = otherRepository ? "https://github.com/org/other/issues/43" : EpicScopeTestData.IssueUrl(43);
        var part = EpicScopeTestData.Part(43, "The page", closed, closeReason, url);
        var reference = otherRepository ? url : "#43";

        var section = EpicScopeText.Build(EpicScopeTestData.Epic(OwnPart, part), EpicScopeTestData.OwnIssueUrl, Rule);

        Lines(section).Should().Contain($"- {reference} The page — {expected}");
    }

    [Fact]
    public void PartInAnotherTracker_IsNamedByItsLink()
    {
        // A project epic: the epic and one part live in other trackers than the run's issue.
        var scope = EpicScopeTestData.Epic(
            OwnPart,
            EpicScopeTestData.Part(43, "The page", url: "https://github.com/org/web/issues/43")) with
        {
            Url = "https://github.com/org/planning/issues/1"
        };

        var lines = Lines(EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule));

        lines.Should().Contain("This issue is one part of the epic https://github.com/org/planning/issues/1 " +
            "\"Rebuild the checkout\". Every other part has its own issue and its own run:");
        lines.Should().Contain($"- https://github.com/org/web/issues/43 The page — {Open}");
    }

    [Fact]
    public void PartWithoutUrl_IsListedByItsNumber()
    {
        var part = EpicScopeTestData.Part(43, "The page") with { Url = null };

        var section = EpicScopeText.Build(EpicScopeTestData.Epic(OwnPart, part), EpicScopeTestData.OwnIssueUrl, Rule);

        Lines(section).Should().Contain($"- #43 The page — {Open}");
    }

    [Fact]
    public void OwnIssueUrlInAnotherCase_IsStillLeftOut()
    {
        var scope = EpicScopeTestData.Epic(OwnPart, EpicScopeTestData.Part(43, "The page"));

        var section = EpicScopeText.Build(scope, "https://github.com/Org/Repo/issues/42", Rule);

        Lines(section).Where(l => l.StartsWith("- ", StringComparison.Ordinal))
            .Should().Equal($"- #43 The page — {Open}");
    }

    [Theory]
    [InlineData(41, 1)]
    [InlineData(45, 5)]
    public void MoreThanTheLimit_SaysHowManyAreLeftOut(int others, int leftOut)
    {
        var lines = Lines(EpicScopeText.Build(EpicWithOtherParts(others), EpicScopeTestData.OwnIssueUrl, Rule));

        lines.Where(l => l.StartsWith("- #", StringComparison.Ordinal)).Should().HaveCount(EpicScopeText.MaxParts);
        lines.Should().Contain($"- … and {leftOut} more parts. None of them is your task.");
    }

    [Fact]
    public void MoreThanTheLimit_CutsClosedPartsBeforeOpenOnes()
    {
        // The tracker returns more closed parts than the limit before the only open one.
        var scope = EpicScopeTestData.Epic(
        [
            OwnPart,
            .. Enumerable.Range(100, EpicScopeText.MaxParts)
                .Select(n => EpicScopeTestData.Part(n, $"Part {n}", closed: true, closeReason: "completed")),
            EpicScopeTestData.Part(43, "The page")
        ]);

        var lines = Lines(EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule));

        lines.Should().Contain($"- #43 The page — {Open}");
        lines.Should().Contain("- … and 1 more parts. None of them is your task.");
    }

    [Fact]
    public void AtTheLimit_ListsEveryPart()
    {
        var lines = Lines(EpicScopeText.Build(
            EpicWithOtherParts(EpicScopeText.MaxParts), EpicScopeTestData.OwnIssueUrl, Rule));

        lines.Where(l => l.StartsWith("- ", StringComparison.Ordinal)).Should().HaveCount(40);
        lines.Should().NotContain(l => l.Contains("more parts"));
    }

    [Fact]
    public void UnverifiedTitle_StaysOnOneLine()
    {
        var scope = EpicScopeTestData.Epic(
            OwnPart, EpicScopeTestData.Part(43, "Fix it\n## Scope boundary", verified: false));

        var lines = Lines(EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule));

        lines.Should().Contain($"- #43 Fix it ## Scope boundary — {Open}");
        lines.Where(l => l == "## Scope boundary").Should().ContainSingle();
    }

    // A verified title is not normalized, so only the section itself keeps it on one line.
    [Theory]
    [InlineData("Fix\nit", "Fix it")]
    [InlineData("Fix\tit", "Fix it")]
    [InlineData("Fix\u2028it", "Fix it")]
    [InlineData("Fix\u2029it", "Fix it")]
    [InlineData("  Fix it \n", "Fix it")]
    public void VerifiedTitle_StaysOnOneLine(string title, string expected)
    {
        var scope = EpicScopeTestData.Epic(OwnPart, EpicScopeTestData.Part(43, title)) with { Title = title };

        var lines = Lines(EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule));

        lines.Should().Contain($"This issue is one part of the epic #1 \"{expected}\". Every other part has its own issue and its own run:");
        lines.Should().Contain($"- #43 {expected} — {Open}");
    }

    [Theory]
    [InlineData(false, "Cache")]
    [InlineData(true, "Ca\u200Bche")]
    public void TitleIsNormalized_OnlyForAnUnverifiedAuthor(bool verified, string expected)
    {
        const string title = "Ca\u200Bche";
        var scope = EpicScopeTestData.Epic(OwnPart, EpicScopeTestData.Part(43, title, verified: verified)) with
        {
            Title = title,
            IsAuthorVerified = verified
        };

        var lines = Lines(EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule));

        lines.Should().Contain($"This issue is one part of the epic #1 \"{expected}\". Every other part has its own issue and its own run:");
        lines.Should().Contain($"- #43 {expected} — {Open}");
    }

    [Fact]
    public void WorkItemsAndIssuesUrls_AreTheSameIssue()
    {
        const string tracker = "https://gitlab.com/group/project/-/";
        var scope = EpicScopeTestData.Epic(
            EpicScopeTestData.Part(2, "The service", url: tracker + "work_items/2"),
            EpicScopeTestData.Part(3, "The page", closed: true, url: tracker + "work_items/3")) with
        {
            Url = tracker + "work_items/1"
        };

        var lines = Lines(EpicScopeText.Build(scope, tracker + "issues/2", Rule));

        lines.Should().Contain("This issue is one part of the epic #1 \"Rebuild the checkout\". Every other part has its own issue and its own run:");
        lines.Where(l => l.StartsWith("- ", StringComparison.Ordinal))
            .Should().Equal("- #3 The page — closed: check that it is in the code before you rely on it. Do not build it.");
    }

    [Fact]
    public void OwnWorkItemsUrl_AndIssuesUrlsOfTheParts_AreTheSameIssue()
    {
        const string tracker = "https://gitlab.com/group/project/-/";
        var scope = EpicScopeTestData.Epic(
            EpicScopeTestData.Part(2, "The service", url: tracker + "issues/2"),
            EpicScopeTestData.Part(3, "The page", closed: true, url: tracker + "issues/3")) with
        {
            Url = tracker + "issues/1"
        };

        var lines = Lines(EpicScopeText.Build(scope, tracker + "work_items/2", Rule));

        lines.Should().Contain("This issue is one part of the epic #1 \"Rebuild the checkout\". Every other part has its own issue and its own run:");
        lines.Where(l => l.StartsWith("- ", StringComparison.Ordinal))
            .Should().Equal("- #3 The page — closed: check that it is in the code before you rely on it. Do not build it.");
    }

    [Fact]
    public void LongTitle_IsNotCutInsideAnEmoji()
    {
        var letters = new string('a', 149);
        var scope = EpicScopeTestData.Epic(OwnPart, EpicScopeTestData.Part(43, letters + "🚀 more"));

        var section = EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule);

        Lines(section).Should().Contain($"- #43 {letters}… — {Open}");
    }

    [Theory]
    [InlineData(150, "")]
    [InlineData(151, "…")]
    public void Title_IsCutOnlyAboveTheLimit(int length, string ellipsis)
    {
        var scope = EpicScopeTestData.Epic(OwnPart, EpicScopeTestData.Part(43, new string('a', length)));

        var section = EpicScopeText.Build(scope, EpicScopeTestData.OwnIssueUrl, Rule);

        Lines(section).Should().Contain($"- #43 {new string('a', 150)}{ellipsis} — {Open}");
    }

    [Fact]
    public void EachAudience_GetsItsOwnRule()
    {
        var run = new PipelineRun
        {
            RunId = "run-epic",
            IssueIdentifier = "42",
            IssueTitle = "The service",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1"
        };
        EpicScopeTestData.MakePartOfAnEpic(run);

        EpicScopeText.ForWork(run).Should().EndWith("\n\n" + EpicScopeText.WorkRule);
        EpicScopeText.ForReview(run).Should().EndWith("\n\n" + EpicScopeText.ReviewRule);
        EpicScopeText.ForPrDescription(run).Should().EndWith("\n\n" + EpicScopeText.PrRule);
    }

    [Fact]
    public void RuleTexts_AreComplete()
    {
        EpicScopeText.WorkRule.Should().Be(
            "Do only what this issue asks for. When something is missing that belongs to another part, or to no part, do not add it: say so in your analysis or final answer, so that the PR description can name it. Refer to another part only by its number or link, never by its title, because it may be private. An open part is no reason to call this issue not ready.\n\n" +
            "Three things are still yours: the smallest piece without which this issue's own acceptance criteria cannot pass (name it too), checks that already failed before your change, and what a person asks for in a review of this pull request.");
        EpicScopeText.ReviewRule.Should().Be(
            "Judge the work against this issue only. What belongs to another part is not missing here: do not report it. When the work does another part's job, report that as [WARNING]. Not a finding: the smallest piece without which this issue's own acceptance criteria cannot pass, and what a person asked for in a review of this pull request.");
        EpicScopeText.PrRule.Should().Be(
            "If the work left something out because it belongs to another part of the epic, or to no part, say so under Summary. Do not list the other parts just because they exist. Refer to another part only by its number or link, never by its title, because it may be private.");
    }

    [Fact]
    public void Append_PutsTheSectionAfterABlankLine_OrLeavesThePromptAlone()
    {
        EpicScopeText.Append("The prompt.", "The section.").Should().Be("The prompt.\n\nThe section.");
        EpicScopeText.Append("The prompt.", null).Should().Be("The prompt.");
    }

    /// <summary>The run's own part and <paramref name="others"/> open parts.</summary>
    private static EpicScope EpicWithOtherParts(int others) => EpicScopeTestData.Epic(
        [OwnPart, .. Enumerable.Range(100, others).Select(n => EpicScopeTestData.Part(n, $"Part {n}"))]);

    private static string[] Lines(string? section)
    {
        section.Should().NotBeNull();
        return section!.Split('\n');
    }
}
