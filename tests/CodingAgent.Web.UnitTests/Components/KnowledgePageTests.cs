using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Tests for Knowledge page (spec 054 8B.2 and issue #2939):
/// - New v2 tiles (Runs · recent, Skills injected, Avg skills size, Inbox pushed, Inbox push failures)
/// - "Does the brain help?" comparison uses BrainSkillsBytes > 0 as "with skills"
/// - Second API call for global readers only
/// - Link to /consolidation
/// </summary>
public class KnowledgePageTests : BunitContext
{
    private readonly Mock<CodingAgent.Web.Ui.IUiRunClient> _mockHistory = new();
    private readonly Mock<IUiConfigClient> _mockConfig = new();

    private static PagedResult<PipelineRunSummary> PagedHistory(params PipelineRunSummary[] items) => new()
    {
        Items = items.ToList(),
        Page = 1,
        PageSize = 100,
        HasMore = false
    };

    private static UiPipelinesPage MakePipelinesPage(
        string brain1Name = "Main brain",
        string brain2Name = "Other brain") => new(
        Projects: [],
        Templates: [],
        IssueProviders: [],
        RepoProviders:
        [
            new ProviderConfig
            {
                Id = "brain-1",
                DisplayName = brain1Name,
                Kind = ProviderKind.Repository,
                ProviderType = "GitHub",
                RepositoryRole = RepositoryRole.Brain,
            },
            new ProviderConfig
            {
                Id = "brain-2",
                DisplayName = brain2Name,
                Kind = ProviderKind.Repository,
                ProviderType = "GitHub",
                RepositoryRole = RepositoryRole.Brain,
            },
        ],
        PipelineProviders: [],
        QualityGateConfigs: [],
        ReviewerConfigs: [],
        AgentProfiles: [],
        Routes: new Dictionary<string, IReadOnlyList<UiResolvedRoute>>(),
        MaxRetries: 3);

    /// <summary>
    /// Creates a non-consolidation run.
    /// <paramref name="skillsBytes"/> &gt; 0 means "with skills" in the v2 comparison.
    /// </summary>
    private static PipelineRunSummary MakeRun(
        string id,
        int skillsBytes = 0,
        bool completed = true,
        string? brainId = "brain-1",
        RunOutcome? outcome = null,
        PipelineStep? finalStep = null,
        bool unknownSkills = false) => new()
        {
            RunId = id,
            IssueIdentifier = "1",
            IssueTitle = "Test",
            RunType = PipelineRunType.Implementation,
            FinalStep = finalStep ?? (completed ? PipelineStep.Completed : PipelineStep.Failed),
            Outcome = outcome,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-10),
            BrainRepoUsed = skillsBytes > 0,
            BrainSkillsBytes = skillsBytes > 0 ? skillsBytes : null,
            BrainSkillsResult = unknownSkills ? null : skillsBytes > 0 ? "injected" : "no_brain",
            BrainProviderConfigId = brainId,
            InitiatedBy = "manual",
        };

    public KnowledgePageTests()
    {
        _mockConfig.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePipelinesPage());
        Services.AddSingleton(_mockHistory.Object);
        Services.AddSingleton(_mockConfig.Object);
        Services.AddSingleton(new CockpitState());
        // Default: project-scoped user (no global read) — tests that need global access call AddTestAccess again
        Services.AddTestAccess(TestAccess.Scoped(("project-1", AccessRole.ReadOnly)));
    }

    [Fact]
    public void Knowledge_HidesBrainComparisonBars_WhenNoSkilllessRuns()
    {
        // All runs have skills — no "without skills" group to compare against
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", skillsBytes: 1024),
                MakeRun("r2", skillsBytes: 2048)));

        var cut = Render<Knowledge>();

        // The placeholder message for "needs both groups" must appear
        cut.Markup.Should().Contain("without",
            "when all runs got skills, the placeholder message about needing comparison data must appear");

        // Must NOT show the percentage-lift text which only appears when both groups are non-empty
        cut.Markup.Should().NotContain("success rate on runs",
            "the completed-rate lift must be hidden when there are no skill-less runs to compare against");
    }

    [Fact]
    public void Knowledge_ShowsBrainComparisonBars_WhenBothGroupsHaveRuns()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", skillsBytes: 1024),
                MakeRun("r2", skillsBytes: 0)));

        var cut = Render<Knowledge>();

        // When both groups exist the comparison bars + lift text appear
        cut.Markup.Should().Contain("With skills",
            "the 'With skills' bar must appear when both skills and no-skills runs exist (spec 054 8B.2)");
        cut.Markup.Should().Contain("Without skills",
            "the 'Without skills' bar must appear when both groups exist (spec 054 8B.2)");
    }

    [Fact]
    public void BrainHelp_NeedsRefinementRun_IsNotCountedAsSuccess()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", skillsBytes: 1024, outcome: RunOutcome.PrCreated),
                MakeRun("r2", skillsBytes: 1024, outcome: RunOutcome.NeedsRefinement),
                MakeRun("r3", skillsBytes: 0, completed: false, outcome: RunOutcome.Failed)));

        var cut = Render<Knowledge>();

        cut.Markup.Should().Contain("100% · 2 runs");
        cut.Markup.Should().Contain("0% · 1 runs");
    }

    [Fact]
    public void BrainHelp_OnlyRejectedRuns_ShowsZeroSuccessRate()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", skillsBytes: 1024, outcome: RunOutcome.NeedsRefinement),
                MakeRun("r2", skillsBytes: 0, outcome: RunOutcome.WontDo)));

        var cut = Render<Knowledge>();

        cut.Markup.Should().Contain("0% · 1 runs");
    }

    [Fact]
    public void BrainHelp_MergedPullRequest_CountsAsSuccess()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", skillsBytes: 1024, finalStep: PipelineStep.PrMerged),
                MakeRun("r2", skillsBytes: 0, completed: false)));

        var cut = Render<Knowledge>();

        cut.Markup.Should().Contain("100% · 1 runs");
        cut.Markup.Should().Contain("success rate over the recent window");
        cut.Markup.Should().Contain("success rate on runs that got brain skills");
        cut.Markup.Should().NotContain("completed-rate");
    }

    [Fact]
    public void BrainHelp_RunWithoutASkillsResult_IsInNeitherGroup()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", skillsBytes: 1024),
                MakeRun("r2", completed: false, unknownSkills: true)));

        var cut = Render<Knowledge>();

        cut.Markup.Should().Contain(
            "Needs runs both with and without skills in this window to compare (1 with · 0 without).");
    }

    [Fact]
    public void Knowledge_LinksToBrainConsolidationPage()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        var cut = Render<Knowledge>();

        // The info card must contain a link to /consolidation (not /pipelines)
        var consolidationLink = cut.FindAll("a")
            .FirstOrDefault(a => a.GetAttribute("href") == "/consolidation");

        consolidationLink.Should().NotBeNull(
            "the Knowledge info card must link to /consolidation for brain consolidation");
    }

    [Fact]
    public void Knowledge_ProjectScopedUser_SeesNoConsolidationLink()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        var cut = Render<Knowledge>();

        cut.FindAll("a[href='/consolidation']").Should().BeEmpty(
            "a project-scoped user must not get a link to a page that requires global read");
        var infoCard = cut.FindAll(".cockpit-card")
            .FirstOrDefault(c => c.TextContent.Contains("runs the brain review"));
        infoCard.Should().NotBeNull("the info card must still explain what Consolidation does");
        infoCard!.TextContent.Should().Contain("Consolidation");
    }

    [Fact]
    public void Knowledge_DoesNotLinkToPipelines_InInfoCard()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        var cut = Render<Knowledge>();

        // Must not contain the old /pipelines href
        var pipelinesLinks = cut.FindAll("a[href='pipelines'], a[href='/pipelines']");
        pipelinesLinks.Should().BeEmpty(
            "the page must not link to /pipelines — it now points to /consolidation");
    }

    [Fact]
    public void Knowledge_DoesNotShowDeveloperJargon()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        var cut = Render<Knowledge>();

        cut.Markup.Should().NotContain("per-file is fabricated",
            "developer-facing implementation language must be replaced with operator-facing copy");
    }

    [Fact]
    public void Knowledge_GlobalReader_MakesSecondCallForConsolidation()
    {
        // Spec 054 8B.2: a second API call is made for global readers only.
        // Override the constructor's scoped access with global read.
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));
        // Non-empty first call so the code doesn't return early.
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        _ = Render<Knowledge>();

        // Two calls: one for non-consolidation runs, one for consolidation (global reader path)
        _mockHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2),
            "a global reader causes a second history call for brain consolidation runs");
    }

    [Fact]
    public void Knowledge_ProjectScopedUser_DoesNotMakeSecondCallForConsolidation()
    {
        // Spec 054 8B.2: no second call for project-scoped users (would 403).
        // The constructor already set project-scoped access. Provide runs so we don't return early.
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        _ = Render<Knowledge>();

        // Only one call (project-scoped: no global access, so no second consolidation call)
        _mockHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "a project-scoped user must not trigger the second history call (would 403)");
    }

    [Fact]
    public void Knowledge_LastBrainReview_HeadingIsNotWrappedInCockpitCardHeader()
    {
        // The "Last brain review" card must render an <h2> directly, not nested inside a
        // cockpit-card-header div (which would add double horizontal padding when inside cockpit-card-pad).
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));

        // First call (PageSize 100, implementation runs): give a non-consolidation run so _total > 0.
        _mockHistory.Setup(c => c.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.PageSize == 100), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        // Second call (PageSize 20, consolidation runs): return a brain consolidation run with outcome.
        _mockHistory.Setup(c => c.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.PageSize == 20), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(new PipelineRunSummary
            {
                RunId = "c1",
                IssueIdentifier = "0",
                IssueTitle = "Brain Consolidation",
                RunType = PipelineRunType.Consolidation,
                ConsolidationType = ConsolidationRunType.BrainConsolidation,
                BrainProviderConfigId = "brain-1",
                FinalStep = PipelineStep.Completed,
                StartedAtOffset = DateTimeOffset.UtcNow.AddHours(-1),
                InitiatedBy = "auto",
                BrainConsolidationOutcome = new BrainConsolidationOutcome { Promoted = 1 },
            }));

        var cut = Render<Knowledge>();

        var card = cut.Find("[data-testid='last-brain-review']");
        card.QuerySelectorAll(".cockpit-card-header").Should().BeEmpty(
            "the 'Last brain review' heading must not be wrapped in a cockpit-card-header div (double-padding)");
        card.QuerySelector("h2")!.TextContent.Trim().Should().Be("Last brain review",
            "the card must contain an <h2> with the heading text directly inside cockpit-card-pad");
    }

    private static string StatValue(IRenderedComponent<Knowledge> cut, string label)
    {
        var stat = cut.FindAll(".cockpit-stat")
            .First(s => s.QuerySelector(".cockpit-stat-l")!.TextContent.Trim() == label);
        return stat.QuerySelector(".cockpit-stat-v")!.TextContent.Trim();
    }

    [Fact]
    public void TwoBrains_DefaultsToBrainWithMostRuns()
    {
        // Names deliberately make text order opposite to id order, so this proves ordering is by text.
        _mockConfig.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePipelinesPage(brain1Name: "Zeta brain", brain2Name: "Alpha brain"));
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1"),
                MakeRun("r2"),
                MakeRun("r3", brainId: "brain-2")));

        var cut = Render<Knowledge>();

        cut.Find("[data-testid='knowledge-brain-select']").GetAttribute("value").Should().Be("brain-1",
            "the brain with the most runs in the window must be selected by default");
        cut.FindAll("[data-testid='knowledge-brain-select'] option")
            .Select(o => o.TextContent.Trim())
            .Should().Equal(new[] { "Alpha brain", "Zeta brain" },
                "options are ordered by their text, ordinal, not by id");
    }

    [Fact]
    public void TwoBrains_TieBreaksByFirstText()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", brainId: "brain-2"),
                MakeRun("r2", brainId: "brain-1")));

        var cut = Render<Knowledge>();

        cut.Find("[data-testid='knowledge-brain-select']").GetAttribute("value").Should().Be("brain-1",
            "on a run-count tie, the brain whose text sorts first (Main brain) is the default");
    }

    [Fact]
    public void SelectingBrain_RecomputesTiles()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1", skillsBytes: 1024),
                MakeRun("r2", skillsBytes: 1024),
                MakeRun("r3", skillsBytes: 0, brainId: "brain-2")));

        var cut = Render<Knowledge>();
        StatValue(cut, "Runs · recent").Should().Be("2");

        cut.Find("[data-testid='knowledge-brain-select']").Change("brain-2");

        cut.WaitForAssertion(() => StatValue(cut, "Runs · recent").Should().Be("1",
            "switching to brain-2 must recompute the tiles from the runs already fetched"));
        StatValue(cut, "Skills injected").Should().Be("0");

        _mockHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "changing the selected brain must not fetch the run history again");
    }

    [Fact]
    public void RunsWithoutBrain_AreNotCounted()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                MakeRun("r1"),
                MakeRun("r2", brainId: null)));

        var cut = Render<Knowledge>();

        StatValue(cut, "Runs · recent").Should().Be("1",
            "runs with no brain must not be counted in the selected brain's numbers");
    }

    [Fact]
    public void OnlyBrainlessRuns_ShowsNoBrainMessage()
    {
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", brainId: null)));

        var cut = Render<Knowledge>();

        cut.Markup.Should().Contain("No runs with a brain in the recent window.",
            "a window with runs but none carrying a brain shows the dedicated message instead of the tiles");
        cut.FindAll(".cockpit-stat").Should().BeEmpty("the stat strip must not render without a brain");
    }

    [Fact]
    public void ConfigClientThrows_ShowsBrainIdAsOptionText()
    {
        _mockConfig.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("config unavailable"));
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1")));

        var cut = Render<Knowledge>();

        cut.FindAll("[data-testid='knowledge-brain-select'] option")
            .Select(o => o.TextContent.Trim())
            .Should().Equal(new[] { "brain-1" }, "when the config call throws, the option text is the brain id");
        cut.Markup.Should().NotContain("Failed to load knowledge metrics",
            "a failed config call must not set the page error");
    }

    [Fact]
    public void ConfigWithoutMatchingBrain_UsesIdAsOptionText()
    {
        _mockConfig.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePipelinesPage());
        _mockHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", brainId: "brain-not-listed")));

        var cut = Render<Knowledge>();

        cut.FindAll("[data-testid='knowledge-brain-select'] option")
            .Select(o => o.TextContent.Trim())
            .Should().Equal(new[] { "brain-not-listed" },
                "a brain id missing from the provider list falls back to the id as its option text");
    }

    [Fact]
    public void ReviewCard_ShowsSelectedBrainName()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly));

        _mockHistory.Setup(c => c.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.PageSize == 100), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(MakeRun("r1", skillsBytes: 1024)));

        _mockHistory.Setup(c => c.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.PageSize == 20), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PagedHistory(
                new PipelineRunSummary
                {
                    RunId = "c1",
                    IssueIdentifier = "0",
                    IssueTitle = "Brain Consolidation",
                    RunType = PipelineRunType.Consolidation,
                    ConsolidationType = ConsolidationRunType.BrainConsolidation,
                    BrainProviderConfigId = "brain-1",
                    FinalStep = PipelineStep.Completed,
                    StartedAtOffset = DateTimeOffset.UtcNow.AddHours(-1),
                    InitiatedBy = "auto",
                    BrainConsolidationOutcome = new BrainConsolidationOutcome { Promoted = 1 },
                },
                new PipelineRunSummary
                {
                    RunId = "c2",
                    IssueIdentifier = "0",
                    IssueTitle = "Other Brain Consolidation",
                    RunType = PipelineRunType.Consolidation,
                    ConsolidationType = ConsolidationRunType.BrainConsolidation,
                    BrainProviderConfigId = "brain-2",
                    FinalStep = PipelineStep.Completed,
                    StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-30),
                    InitiatedBy = "auto",
                    BrainConsolidationOutcome = new BrainConsolidationOutcome { Promoted = 99 },
                }));

        var cut = Render<Knowledge>();

        cut.FindAll("[data-testid='last-brain-review']").Should().ContainSingle(
            "only the selected brain's latest review must be shown");
        cut.Find("[data-testid='last-brain-review-brain']").TextContent.Trim().Should().Be("Main brain",
            "the review card must name the selected brain");
        cut.Find("[data-testid='last-brain-review'] a").GetAttribute("href").Should().Be("/runs/c1",
            "the review card must show the selected brain's review, not another brain's newer review");
    }
}
