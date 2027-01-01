using AwesomeAssertions;
using CodingAgent.Api.Consolidation;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Contracts.Ui;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.Consolidation;

/// <summary>
/// Spec 051 2.4b: what the Consolidation page shows, worked out in the API from the stored templates,
/// projects and settings. UiConsolidationEndpointTests cover access and the trigger.
/// </summary>
public sealed class ConsolidationPageServiceTests
{
    private static PipelineJobTemplate Template(string id, string? brain = "brain-1", string? repo = "repo-1", string? issues = "issues-1",
        bool enabled = true, bool brainReadOnly = false) => new()
        {
            Id = id,
            Name = $"{id}-name",
            BrainProviderId = brain,
            RepoProviderId = repo ?? "",
            IssueProviderId = issues ?? "",
            Enabled = enabled,
            BrainReadOnly = brainReadOnly,
        };

    private static PipelineProject Project(string name, bool enabled = true, bool? brainReadOnly = null, params string[] templateIds) => new()
    {
        Id = $"{name}-id",
        Name = name,
        Enabled = enabled,
        BrainReadOnly = brainReadOnly,
        TemplateIds = templateIds,
    };

    private static ProviderConfig Brain(string? owner, string id = "brain-1", string? displayName = null) => new()
    {
        Id = id, Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = displayName ?? id, RepositoryRole = RepositoryRole.Brain, OwnerProjectId = owner
    };

    [Fact]
    public void Overview_ListsTheEnabledTemplatesOfEnabledProjects_ByProjectName()
    {
        var projects = new[]
        {
            Project("zulu", templateIds: ["z1"]),
            Project("alpha", templateIds: ["a1", "a2", "missing"]),
            Project("off", enabled: false, templateIds: ["o1"]),
        };
        var templates = new[] { Template("z1"), Template("a1"), Template("a2", enabled: false), Template("o1") };

        var overview = ConsolidationPageService.BuildOverview(projects, templates, new PipelineConfiguration(), []);

        overview.Templates.Select(t => t.Id).Should().Equal("a1", "z1");
    }

    [Fact]
    public void Overview_SaysWhatEachTemplateSupports()
    {
        var projects = new[] { Project("alpha", templateIds: ["full", "no-brain", "no-issues"]) };
        var templates = new[] { Template("full"), Template("no-brain", brain: null), Template("no-issues", issues: null) };

        var overview = ConsolidationPageService.BuildOverview(projects, templates, new PipelineConfiguration(), []);

        overview.Templates.Should().Equal(
            new UiConsolidationTemplate("full", "full-name", "alpha-id", "alpha", true),
            new UiConsolidationTemplate("no-brain", "no-brain-name", "alpha-id", "alpha", true),
            new UiConsolidationTemplate("no-issues", "no-issues-name", "alpha-id", "alpha", false));
    }

    [Fact]
    public void Overview_BrainIsReadOnly_ByTheTemplatesFlag_OrTheGlobalSettingWithTheProjectsOverride()
    {
        var projects = new[]
        {
            Project("alpha", templateIds: ["own-flag", "global"]),
            Project("beta", brainReadOnly: false, templateIds: ["project-writes"]),
        };
        var templates = new[]
        {
            Template("own-flag", brain: "brain-a", brainReadOnly: true),
            Template("global", brain: "brain-b"),
            Template("project-writes", brain: "brain-1"),
        };
        var readOnlyGlobally = new PipelineConfiguration { BrainReadOnly = true };

        var overview = ConsolidationPageService.BuildOverview(projects, templates, readOnlyGlobally, [Brain("beta-id")]);

        overview.Brains.ToDictionary(b => b.Id, b => b.ReviewTemplateId).Should().BeEquivalentTo(new Dictionary<string, string?>
        {
            ["brain-a"] = null,
            ["brain-b"] = null,
            ["brain-1"] = "project-writes",
        });
    }

    /// <summary>The trigger refuses this review, so the page must not offer it.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void Overview_AProjectThatLiftsTheGlobalLock_DoesNotLiftItForASharedBrain(bool readOnlyGlobally, bool locked)
    {
        var projects = new[] { Project("beta", brainReadOnly: false, templateIds: ["t1"]) };
        var config = new PipelineConfiguration { BrainReadOnly = readOnlyGlobally };

        ConsolidationPageService.BuildOverview(projects, [Template("t1")], config, [Brain(null)]).Brains.Single().ReviewTemplateId.Should().Be(locked ? null : "t1");
        ConsolidationPageService.BuildOverview(projects, [Template("t1")], config, []).Brains.Single().ReviewTemplateId.Should().Be(locked ? null : "t1");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Overview_ListsEachBrainOnce_WithTheEnabledTemplatesThatUseIt(bool withConnection)
    {
        var projects = new[]
        {
            Project("alpha", templateIds: ["enabled-1", "disabled"]),
            Project("beta", templateIds: ["enabled-2", "brainless"]),
        };
        var templates = new[]
        {
            Template("enabled-1"),
            Template("enabled-2"),
            Template("disabled", enabled: false, brain: "brain-2"),
            Template("brainless", brain: null),
        };
        var repositories = withConnection ? new[] { Brain(null, displayName: "Team brain") } : [];

        var overview = ConsolidationPageService.BuildOverview(projects, templates, new PipelineConfiguration(), repositories);

        var brain = overview.Brains.Should().ContainSingle().Subject;
        brain.Id.Should().Be("brain-1");
        brain.Name.Should().Be(withConnection ? "Team brain" : "brain-1");
        brain.TemplateIds.Should().Equal("enabled-1", "enabled-2");
        brain.ReviewTemplateId.Should().Be("enabled-1");
    }

    [Fact]
    public void Overview_ReviewStartsFromTheFirstTemplateThatMayWrite()
    {
        var projects = new[] { Project("alpha", templateIds: ["first", "second", "third"]) };
        var templates = new[]
        {
            Template("first", brainReadOnly: true),
            Template("second"),
            Template("third"),
        };

        var overview = ConsolidationPageService.BuildOverview(projects, templates, new PipelineConfiguration(), []);

        overview.Brains.Single().ReviewTemplateId.Should().Be("second");
    }

    [Fact]
    public void Overview_OrdersBrainsByNameIgnoringCase()
    {
        var projects = new[] { Project("alpha", templateIds: ["zulu", "alpha"]) };
        var templates = new[] { Template("zulu", brain: "brain-z"), Template("alpha", brain: "brain-a") };

        var overview = ConsolidationPageService.BuildOverview(projects, templates, new PipelineConfiguration(), [Brain(null, id: "brain-z", displayName: "Zulu"), Brain(null, id: "brain-a", displayName: "alpha")]);

        overview.Brains.Select(b => b.Name).Should().Equal("alpha", "Zulu");
    }

    [Fact]
    public void RefactoringScan_WithoutAProject_UsesTheGlobalSettings()
    {
        var config = new PipelineConfiguration { MaxRefactoringProposals = 5, RefactoringReviewEnabled = false, HotspotAnalysisLookback = TimeSpan.FromDays(30) };

        ConsolidationPageService.BuildRefactoringScanSettings(config, null)
            .Should().Be(new UiRefactoringScanSettings(5, false, 30, false, false));
    }

    [Fact]
    public void RefactoringScan_MarksAProjectOverride_OnlyWhenItChangesTheValue()
    {
        var config = new PipelineConfiguration { MaxRefactoringProposals = 3, RefactoringReviewEnabled = true };
        var overriding = new PipelineProject { Id = "p", Name = "p", MaxRefactoringProposals = 7, RefactoringReviewEnabled = true };

        ConsolidationPageService.BuildRefactoringScanSettings(config, overriding)
            .Should().Be(new UiRefactoringScanSettings(7, true, 90, true, false));
    }

    // ── GetAutoCountersAsync ──────────────────────────────────────────────────────

    /// <summary>
    /// The page service over the given stores. The routing table routes every task type to the default test profile
    /// unless <paramref name="routing"/> says otherwise (spec 056: the trigger says why a run would wait).
    /// </summary>
    private static ConsolidationPageService BuildService(
        Mock<ConsolidationStalenessService> mockStaleness,
        PipelineConfiguration config,
        PipelineProject[] projects,
        PipelineJobTemplate[] templates,
        IConsolidationService? consolidation = null,
        CodingAgent.Pipeline.Models.AgentRouting? routing = null,
        params ProviderConfig[] repositories)
    {
        var mockConnections = new Mock<IProviderConfigStore>();
        mockConnections
            .Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(repositories);

        var mockConfigStore = new Mock<IPipelineConfigStore>();
        mockConfigStore
            .Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(config);

        var mockProjectStore = new Mock<IProjectStore>();
        mockProjectStore
            .Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject>(projects));
        mockProjectStore
            .Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>(templates));

        var db = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        AgentRoutingTestSupport.SeedRouting(db, routing);
        return new ConsolidationPageService(
            mockProjectStore.Object,
            mockConfigStore.Object,
            mockConnections.Object,
            consolidation ?? new Mock<IConsolidationService>().Object,
            mockStaleness.Object,
            AgentRoutingTestSupport.Router(db, profiles: [AgentRoutingTestData.Profile()], templates: templates.ToList()));
    }

    // Spec 056 DD1: an automatic start is never refused for routing (it is held at dispatch), so a route that cannot run
    // is no counter reason; a pause still is.
    [Fact]
    public async Task GetAutoCounters_ARouteThatCannotRun_IsNoReason_APauseStillIs()
    {
        var config = new PipelineConfiguration { AutoRefactoringScanAfterClosedIssues = 10, MaxRefactoringProposals = 3 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness.Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        mockStaleness.Setup(s => s.CountClosedIssuesSinceLastScanAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(4);

        var service = BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1"])], [Template("t1")],
            routing: CodingAgent.Pipeline.Models.AgentRouting.Empty);

        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        result.RefactoringCounters["t1"].Should().Be(new UiAutoCounter(4, 10, "auto paused: the last run failed"));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("beta-id", true)]
    public async Task GetAutoCounters_ABrainWhoseReviewIsLocked_HasNoCounter(string? owner, bool hasCounter)
    {
        var config = new PipelineConfiguration { AutoBrainConsolidationAfterRuns = 5, BrainReadOnly = true };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness.Setup(s => s.CountBrainRunsSinceLastConsolidationAsync("brain-1", It.IsAny<CancellationToken>())).ReturnsAsync(9);

        var result = await BuildService(mockStaleness, config, [Project("beta", brainReadOnly: false, templateIds: ["t1"])], [Template("t1")],
            repositories: Brain(owner)).GetAutoCountersAsync(CancellationToken.None);

        result.BrainCounters.ContainsKey("brain-1").Should().Be(hasCounter);
    }

    [Fact]
    public async Task GetAutoCounters_AllThresholdsZero_ReturnsEmptyCounters()
    {
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        var service = BuildService(mockStaleness, new PipelineConfiguration(),
            [Project("p", templateIds: ["t1"])],
            [Template("t1")]);

        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        result.BrainCounters.Should().BeEmpty();
        result.RefactoringCounters.Should().BeEmpty();
        mockStaleness.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetAutoCounters_BrainThresholdSet_ReturnsBrainCounter()
    {
        var config = new PipelineConfiguration { AutoBrainConsolidationAfterRuns = 20 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness
            .Setup(s => s.CountBrainRunsSinceLastConsolidationAsync("brain-1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(14);
        mockStaleness
            .Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var service = BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1"])],
            [Template("t1", brain: "brain-1")]);

        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        result.BrainCounters.Should().ContainKey("brain-1")
            .WhoseValue.Should().Be(new UiAutoCounter(14, 20, null));
    }

    [Fact]
    public async Task GetAutoCounters_SharedBrainWithALockedFirstTemplate_HasACounter()
    {
        var config = new PipelineConfiguration { AutoBrainConsolidationAfterRuns = 5 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness.Setup(s => s.CountBrainRunsSinceLastConsolidationAsync("brain-1", It.IsAny<CancellationToken>())).ReturnsAsync(4);
        mockStaleness.Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var result = await BuildService(mockStaleness, config,
            [Project("p", templateIds: ["locked", "writer"])],
            [Template("locked", brainReadOnly: true), Template("writer")]).GetAutoCountersAsync(CancellationToken.None);

        result.BrainCounters.Should().ContainKey("brain-1")
            .WhoseValue.Should().Be(new UiAutoCounter(4, 5, null));
    }

    [Fact]
    public async Task GetAutoCounters_PausedBrain_HasPausedText()
    {
        var config = new PipelineConfiguration { AutoBrainConsolidationAfterRuns = 5 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness.Setup(s => s.CountBrainRunsSinceLastConsolidationAsync("brain-1", It.IsAny<CancellationToken>())).ReturnsAsync(4);
        mockStaleness.Setup(s => s.CountBrainRunsSinceLastConsolidationAsync("brain-2", It.IsAny<CancellationToken>())).ReturnsAsync(2);
        mockStaleness.Setup(s => s.IsPausedAsync("BrainConsolidation:brain-1", It.IsAny<CancellationToken>())).ReturnsAsync(true);
        mockStaleness.Setup(s => s.IsPausedAsync("BrainConsolidation:brain-2", It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var result = await BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1", "t2"])],
            [Template("t1", brain: "brain-1"), Template("t2", brain: "brain-2")]).GetAutoCountersAsync(CancellationToken.None);

        result.BrainCounters["brain-1"].Should().Be(new UiAutoCounter(4, 5, "auto paused: the last run failed"));
        result.BrainCounters["brain-2"].Should().Be(new UiAutoCounter(2, 5, null));
    }

    [Fact]
    public async Task GetAutoCounters_OneBrainThrows_OthersStillGetCounters()
    {
        var config = new PipelineConfiguration { AutoBrainConsolidationAfterRuns = 5 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness.Setup(s => s.CountBrainRunsSinceLastConsolidationAsync("brain-1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("staleness failure"));
        mockStaleness.Setup(s => s.CountBrainRunsSinceLastConsolidationAsync("brain-2", It.IsAny<CancellationToken>())).ReturnsAsync(3);
        mockStaleness.Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var result = await BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1", "t2"])],
            [Template("t1", brain: "brain-1"), Template("t2", brain: "brain-2")]).GetAutoCountersAsync(CancellationToken.None);

        result.BrainCounters.Should().ContainSingle().Which.Key.Should().Be("brain-2");
        result.BrainCounters["brain-2"].Count.Should().Be(3);
    }

    [Fact]
    public async Task GetAutoCounters_RefactoringThresholdSet_NotPaused_NotBackpressured_ReturnsCounter()
    {
        var config = new PipelineConfiguration { AutoRefactoringScanAfterClosedIssues = 10, MaxRefactoringProposals = 3 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness
            .Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockStaleness
            .Setup(s => s.CountOpenScanIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);  // below limit — not backpressured
        mockStaleness
            .Setup(s => s.CountClosedIssuesSinceLastScanAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(7);

        var service = BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1"])],
            [Template("t1", brain: null)]);  // no brain, has repo + issues

        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        result.RefactoringCounters.Should().ContainKey("t1")
            .WhoseValue.Should().Be(new UiAutoCounter(7, 10, null));
    }

    [Fact]
    public async Task GetAutoCounters_RefactoringPaused_ReturnsPausedBlockedText()
    {
        var config = new PipelineConfiguration { AutoRefactoringScanAfterClosedIssues = 10, MaxRefactoringProposals = 3 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness
            .Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        mockStaleness
            .Setup(s => s.CountClosedIssuesSinceLastScanAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);

        var service = BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1"])],
            [Template("t1", brain: null)]);

        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        result.RefactoringCounters.Should().ContainKey("t1")
            .WhoseValue.Blocked.Should().Be("auto paused: the last run failed");
    }

    [Fact]
    public async Task GetAutoCounters_RefactoringBackpressure_ReturnsWaitingBlockedText()
    {
        var config = new PipelineConfiguration { AutoRefactoringScanAfterClosedIssues = 10, MaxRefactoringProposals = 3 };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness
            .Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        mockStaleness
            .Setup(s => s.CountOpenScanIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);  // >= MaxRefactoringProposals (3)
        mockStaleness
            .Setup(s => s.CountClosedIssuesSinceLastScanAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(5);

        var service = BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1"])],
            [Template("t1", brain: null)]);

        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        result.RefactoringCounters.Should().ContainKey("t1")
            .WhoseValue.Blocked.Should().Be("auto waiting: 3 scan issues still open");
    }

    [Fact]
    public async Task GetAutoCounters_StalenessThrows_OmitsThatCounterAndContinues()
    {
        var config = new PipelineConfiguration
        {
            AutoBrainConsolidationAfterRuns = 20,
            AutoRefactoringScanAfterClosedIssues = 10,
            MaxRefactoringProposals = 3,
        };
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        // Brain throws — should not propagate or suppress the refactoring counter
        mockStaleness
            .Setup(s => s.CountBrainRunsSinceLastConsolidationAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("staleness failure"));
        mockStaleness
            .Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        // Refactoring counter succeeds independently
        mockStaleness
            .Setup(s => s.CountOpenScanIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(0);
        mockStaleness
            .Setup(s => s.CountClosedIssuesSinceLastScanAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(7);

        var service = BuildService(mockStaleness, config,
            [Project("p", templateIds: ["t1", "t2"])],
            [
                Template("t1", brain: "brain-1", repo: null, issues: null),  // brain template
                Template("t2", brain: null),                                   // refactoring template (no brain)
            ]);

        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        result.BrainCounters.Should().BeEmpty("brain counter failed — the exception must suppress only the brain counter");
        result.RefactoringCounters.Should().ContainKey("t2",
            "refactoring counter must still be populated even when the brain counter threw");
    }

    // Spec 056 DD12 (req 4.4): the trigger queues the run and says why it waits when dispatch would hold it now.
    [Fact]
    public async Task Trigger_WhenTheRouteCannotRunNow_QueuesAndSaysWhyItWaits()
    {
        var consolidation = new Mock<IConsolidationService>();
        consolidation.Setup(c => c.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<TemplateId?>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>()))
            .ReturnsAsync(new ConsolidationTriggerResult(
                Guid.NewGuid().ToString(), ConsolidationRunType.BrainConsolidation, "t1", "t1-name", "p", "p", DateTimeOffset.UtcNow, null));
        var service = BuildService(new Mock<ConsolidationStalenessService>(), new PipelineConfiguration(),
            [Project("p", templateIds: ["t1"])], [Template("t1")], consolidation.Object,
            routing: CodingAgent.Pipeline.Models.AgentRouting.Empty);

        var message = await service.TriggerAsync(
            new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, "t1", false), CancellationToken.None);

        message.Should().Be("Brain Consolidation queued. It waits: No agent route for Consolidation — set it in Settings → Agents → Routing");
    }

    [Fact]
    public async Task Trigger_WhenTheRouteRuns_SaysItWaitsForAnAgent()
    {
        var consolidation = new Mock<IConsolidationService>();
        consolidation.Setup(c => c.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<TemplateId?>(), It.IsAny<CancellationToken>(),
                It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>()))
            .ReturnsAsync(new ConsolidationTriggerResult(
                Guid.NewGuid().ToString(), ConsolidationRunType.BrainConsolidation, "t1", "t1-name", "p", "p", DateTimeOffset.UtcNow, null));
        var service = BuildService(new Mock<ConsolidationStalenessService>(), new PipelineConfiguration(),
            [Project("p", templateIds: ["t1"])], [Template("t1")], consolidation.Object);

        var message = await service.TriggerAsync(
            new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, "t1", false), CancellationToken.None);

        message.Should().Be("Brain Consolidation queued — waiting for an idle agent.");
    }

    /// <summary>
    /// Spec 062 DD8: the review of a global brain runs on the global route, so the message names why that one waits, not the
    /// route of the template whose button was clicked.
    /// </summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("t1", false)]
    public async Task Trigger_PreviewsTheRouteOfTheRunItself(string? templateOfTheRun, bool waits)
    {
        var template = Template("t1") with
        {
            AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Consolidation] = AgentRoutingTestData.Route()
            }
        };
        var consolidation = new Mock<IConsolidationService>();
        consolidation.Setup(c => c.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<TemplateId?>(), It.IsAny<CancellationToken>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>()))
            .ReturnsAsync(new ConsolidationTriggerResult(
                "run", ConsolidationRunType.BrainConsolidation, templateOfTheRun, "Team brain", null, null, DateTimeOffset.UtcNow, null));
        // Without a global route only the template's own row can run.
        var service = BuildService(new Mock<ConsolidationStalenessService>(), new PipelineConfiguration(),
            [Project("p", templateIds: ["t1"])], [template], consolidation.Object, CodingAgent.Pipeline.Models.AgentRouting.Empty);

        var message = await service.TriggerAsync(new UiConsolidationTriggerRequest(ConsolidationRunType.BrainConsolidation, "t1", false), CancellationToken.None);

        message.Contains("It waits", StringComparison.Ordinal).Should().Be(waits, message);
    }
}
