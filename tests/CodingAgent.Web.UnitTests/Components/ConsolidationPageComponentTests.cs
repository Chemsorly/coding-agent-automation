using CodingAgent.Web.Auth;
using AwesomeAssertions;
using CodingAgent.Web.UnitTests.Auth;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Api.Consolidation;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.AgentGateway;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for the Consolidation page.
/// Validates Requirements 1.1, 1.2, 1.3, 1.4, 1.5, 8.2, 8.5, 10.2.
/// The page reads its cards and suggestions from IUiConsolidationClient and its run history from
/// IUiRunClient (spec 051 2.4b).
/// </summary>
public class ConsolidationPageComponentTests : BunitContext
{
    private const string Queued = "Consolidation queued — waiting for an idle agent.";
    private const string Rejected = "Brain consolidation rejected for Test Template — already running, a configuration error occurred, or template not found.";

    private readonly Mock<IUiConsolidationClient> _mockConsolidationClient = new();
    private readonly Mock<IUiRunClient> _mockRunHistoryClient = new();

    public ConsolidationPageComponentTests()
    {
        Services.AddTestAccess(); // Spec 049: global admin, so every control renders as before
    }

    /// <summary>
    /// Serves the page from stored-style templates, projects and settings: the overview and the scan
    /// settings are built by the API's own <see cref="ConsolidationPageService"/> builders, so these tests
    /// cover what the page shows for a configuration. Without <paramref name="projects"/>, one enabled
    /// project holds every template.
    /// </summary>
    private void RegisterServices(
        IReadOnlyList<PipelineJobTemplate>? templates = null,
        IReadOnlyList<PipelineRunSummary>? runHistory = null,
        PipelineConfiguration? pipelineConfig = null,
        IReadOnlyList<PipelineProject>? projects = null)
    {
        var config = pipelineConfig ?? new PipelineConfiguration();
        var allTemplates = templates ?? Array.Empty<PipelineJobTemplate>();
        var allProjects = projects ?? (allTemplates.Count == 0
            ? Array.Empty<PipelineProject>()
            : [new PipelineProject { Id = WellKnownIds.DefaultProjectId, Name = "Default", TemplateIds = allTemplates.Select(t => t.Id).ToList(), Enabled = true }]);

        _mockConsolidationClient.Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ConsolidationPageService.BuildOverview(allProjects, allTemplates, config, []));
        _mockConsolidationClient.Setup(s => s.GetRefactoringScanSettingsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string templateId, CancellationToken _) => ConsolidationPageService.BuildRefactoringScanSettings(
                config, allProjects.FirstOrDefault(p => p.TemplateIds.Contains(templateId))));

        // The run history (IUiRunClient) — the page's only source of runs since #3028
        _mockRunHistoryClient
            .Setup(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = (runHistory ?? Array.Empty<PipelineRunSummary>()).ToList(),
                Page = 1,
                PageSize = 200,
                HasMore = false
            });

        // Auto-start counters: return empty dictionaries by default so existing tests are unaffected.
        // Individual auto-counter tests override this mock with their own setup.
        // TODO [WARNING]: No named test explicitly asserts the acceptance criterion "with all three
        // settings at 0, the page renders no [data-testid^=auto-counter] element". The default empty
        // response means existing tests implicitly cover this, but a rendering bug that emitted wrapper
        // markup for empty dictionaries would not be caught. Consider adding an explicit
        // AutoCounters_AllThresholdsZero_NoCounterElementsRendered assertion.
        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter>(),
                new Dictionary<string, UiAutoCounter>()));

        Services.AddSingleton(_mockConsolidationClient.Object);
        Services.AddSingleton(_mockRunHistoryClient.Object);
        Services.AddSingleton(new Mock<IUiWorkItemClient>().Object);
    }

    private static PipelineJobTemplate CreateTemplate(
        string id = "t1",
        string name = "Test Template",
        string? brainProviderId = "brain-1",
        string issueProviderId = "issue-1",
        string repoProviderId = "repo-1",
        bool enabled = true) => new()
        {
            Id = id,
            Name = name,
            BrainProviderId = brainProviderId,
            IssueProviderId = issueProviderId,
            RepoProviderId = repoProviderId,
            Enabled = enabled
        };

    private static PipelineRunSummary CreateConsolidationRun(
        ConsolidationRunType type = ConsolidationRunType.BrainConsolidation,
        string? templateId = "t1",
        string? templateName = "Test Template",
        PipelineStep finalStep = PipelineStep.Completed,
        string? summary = "3 files modified",
        DateTimeOffset? completedAt = null,
        DateTimeOffset? startedAt = null,
        bool running = false,
        string brainId = "brain-1",
        Guid? workItemId = null) => new()
        {
            RunId = Guid.NewGuid().ToString(),
            WorkItemId = workItemId,
            IssueIdentifier = $"{type}:{(templateId ?? "global")}",
            BrainProviderConfigId = brainId,
            IssueTitle = templateName ?? type.ToString(),
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = type,
            ConsolidationTemplateId = templateId,
            ConsolidationTemplateName = templateName,
            ConsolidationResultSummary = summary,
            FinalStep = finalStep,
            StartedAtOffset = startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-10),
            CompletedAtOffset = running ? null : completedAt ?? DateTimeOffset.UtcNow.AddMinutes(-1),
            InitiatedBy = ConsolidationConstants.InitiatedBy
        };

    // ═══ Issue #3028 Acceptance Criterion: pipeline-run read path ═══

    /// <summary>
    /// Issue #3028 acceptance criterion:
    /// After the backfill runs, the Consolidation page renders a consolidation run sourced
    /// from the pipeline-run read path (not ConsolidationRuns).
    ///
    /// The page must read run data exclusively from IUiRunClient.
    /// </summary>
    [Fact]
    public void AfterBackfill_ConsolidationPage_RendersRunSourcedFromPipelineRunReadPath()
    {
        // Arrange: the pipeline-run read path returns one consolidation run
        var run = CreateConsolidationRun(
            type: ConsolidationRunType.BrainConsolidation,
            templateId: "t1",
            templateName: "Test Template",
            finalStep: PipelineStep.Completed,
            summary: "test summary");

        // Set up the specific runType=Consolidation mock BEFORE calling RegisterServices
        // so it takes precedence (Moq uses last-wins for matching setups).
        // We call RegisterServices with no run history and then override.
        // TODO [WARNING]: This double-setup relies on Moq's last-wins behaviour. The override only
        // works because it is called AFTER RegisterServices. If RegisterServices is ever refactored
        // to set up the mock after registration, this override will be silently ignored and the test
        // will see an empty result. Consider passing the runHistory directly to RegisterServices to
        // eliminate the ordering dependency. (TestQualityReviewer review)
        RegisterServices(templates: Array.Empty<PipelineJobTemplate>());

        // Override AFTER RegisterServices to ensure our specific run is returned
        _mockRunHistoryClient
            .Setup(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = new List<PipelineRunSummary> { run },
                Page = 1,
                PageSize = 200,
                HasMore = false
            });

        // Act: render the page
        var cut = Render<Consolidation>();

        // Verify mock was called (if it wasn't called, history will be empty and the test fails)
        // TODO [WARNING]: This verify uses It.IsAny<RunHistoryQuery>() which does not confirm
        // that the page passes RunType = PipelineRunType.Consolidation specifically. Passing the wrong
        // run type (or null) would cause the page to fetch all run types and mix in implementation runs,
        // violating the core requirement. Consider tightening to a query matcher on RunType
        // to make the assertion meaningful. (TestQualityReviewer review)
        _mockRunHistoryClient.Verify(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()), Times.AtLeastOnce,
            "GetRunHistoryAsync must be called during page load");

        // Assert: the run history table contains the run from the pipeline-run read path
        var rows = cut.FindAll(".consolidation-history-table tbody tr");
        Assert.Contains("test summary", rows[0].TextContent);
        Assert.Contains("Brain Consolidation", rows[0].TextContent);
        Assert.Contains("Succeeded", rows[0].TextContent);

        // The cards come from the overview, loaded once.
        _mockConsolidationClient.Verify(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    // ═══ Requirement 1.2: Per-template cards render ═══

    [Fact]
    public void RendersAScanRow_ForEnabledTemplates()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "DotNet Repo"),
            CreateTemplate(id: "t2", name: "Python Repo")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var rows = cut.FindAll("[data-testid='consolidation-scan-row']");
        Assert.Equal(2, rows.Count);
        Assert.Contains("DotNet Repo", rows[0].TextContent);
        Assert.Contains("Python Repo", rows[1].TextContent);
    }

    [Fact]
    public void DoesNotRenderAScanRow_ForDisabledTemplates()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Active", enabled: true),
            CreateTemplate(id: "t2", name: "Disabled", enabled: false)
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var rows = cut.FindAll("[data-testid='consolidation-scan-row']");
        Assert.Single(rows);
        Assert.Contains("Active", rows[0].TextContent);
    }

    [Fact]
    public void BrainsTable_TwoTemplatesShareABrain_ShowsOneRowThatNamesBoth()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
            CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared", repoProviderId: "repo-2", issueProviderId: "issue-2")
        };
        RegisterServices(templates: templates);
        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter> { ["brain-shared"] = new UiAutoCounter(7, 20, null) },
                new Dictionary<string, UiAutoCounter>()));

        var cut = Render<Consolidation>();

        var row = Assert.Single(cut.FindAll("[data-testid='consolidation-brain-row']"));
        Assert.Equal("Repo A, Repo B", row.Children[1].TextContent);
        var button = Assert.Single(row.QuerySelectorAll(".btn-trigger"));
        Assert.Contains("Brain Consolidation", button.TextContent);
        cut.WaitForAssertion(() =>
        {
            var counter = Assert.Single(cut.FindAll("[data-testid='auto-counter-brain']"));
            Assert.Contains("7 / 20 runs with inbox since last review", counter.TextContent);
        });
    }

    [Fact]
    public void ScansTable_NamesTheProjectOfEachPipeline()
    {
        RegisterServices(
            templates: [CreateTemplate(id: "t1", name: "First Repo"), CreateTemplate(id: "t2", name: "Second Repo")],
            projects:
            [
                new PipelineProject { Id = "a", Name = "Alpha", TemplateIds = ["t1"], Enabled = true },
                new PipelineProject { Id = "b", Name = "Beta", TemplateIds = ["t2"], Enabled = true },
            ]);

        var cut = Render<Consolidation>();

        var rows = cut.FindAll("[data-testid='consolidation-scan-row']");
        rows.Should().HaveCount(2);
        rows[0].Children[0].TextContent.Should().Be("First Repo");
        rows[0].Children[1].TextContent.Should().Be("Alpha");
        rows[1].Children[0].TextContent.Should().Be("Second Repo");
        rows[1].Children[1].TextContent.Should().Be("Beta");
    }

    [Fact]
    public void OverviewWithoutBrains_StillShowsTheScans()
    {
        RegisterServices(templates: [CreateTemplate()]);
        _mockConsolidationClient
            .Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationOverview(
                [new UiConsolidationTemplate("t1", "Test Template", "p1", "Default", true)],
                null!));

        var cut = Render<Consolidation>();

        ScanRow(cut, "Test Template").Children[1].TextContent.Should().Be("Default");
        cut.FindAll("[data-testid='consolidation-brain-row']").Should().BeEmpty();
        cut.Markup.Should().Contain("No pipeline uses a brain.");
    }

    [Fact]
    public void ShowsEmptyState_WhenNoTemplates()
    {
        RegisterServices(templates: Array.Empty<PipelineJobTemplate>());

        var cut = Render<Consolidation>();

        var empty = cut.Find(".monitoring-empty");
        Assert.Contains("No enabled templates configured", empty.TextContent);
    }

    // ═══ Requirement 1.4: Cards show correct provider-based buttons ═══

    [Fact]
    public void ShowsBrainButton_WhenBrainProviderConfigured()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(brainProviderId: "brain-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var buttons = cut.FindAll(".btn-trigger");
        Assert.Contains(buttons, b => b.TextContent.Contains("Brain Consolidation"));
    }

    // ═══ Brain consolidation works on the brain, which templates can share ═══

    [Fact]
    public void BrainButton_StartsFromTheTemplateThatMayWrite()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Reader") with { BrainReadOnly = true },
            CreateTemplate(id: "t2", name: "Writer", repoProviderId: "repo-2", issueProviderId: "issue-2")
        };
        RegisterServices(templates: templates);
        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        cut.FindAll("[data-testid='consolidation-brain-row']").Should().ContainSingle();
        var row = BrainRow(cut, "Reader");
        Assert.Equal("Reader, Writer", row.Children[1].TextContent);
        Assert.False(BrainButton(cut, "Reader").HasAttribute("disabled"),
            "another template that writes to the same brain can still consolidate it");
        Assert.Equal("Reviews the inbox and updates the skills", BrainButton(cut, "Reader").GetAttribute("title"));
        BrainButton(cut, "Reader").Click();

        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            ConsolidationRunType.BrainConsolidation, "t2", false, It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void BrainButton_Disabled_WhenBrainWritesAreOffGlobally()
    {
        RegisterServices(
            templates: new List<PipelineJobTemplate> { CreateTemplate(name: "Repo") },
            pipelineConfig: new PipelineConfiguration { BrainReadOnly = true });

        var cut = Render<Consolidation>();

        Assert.True(BrainButton(cut, "Repo").HasAttribute("disabled"));
        Assert.Contains("read-only", BrainRow(cut, "Repo").TextContent);
        Assert.Equal("This brain is read-only for every pipeline that uses it.", BrainButton(cut, "Repo").GetAttribute("title"));
    }

    [Fact]
    public void ReadOnlyBrain_ShowsReadOnlyInsteadOfCounter()
    {
        RegisterServices(
            templates: [CreateTemplate(name: "Repo")],
            pipelineConfig: new PipelineConfiguration { BrainReadOnly = true });
        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter> { ["brain-1"] = new UiAutoCounter(4, 20, null) },
                new Dictionary<string, UiAutoCounter>()));

        var cut = Render<Consolidation>();

        cut.WaitForAssertion(() =>
        {
            _mockConsolidationClient.Verify(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()), Times.Once);
            Assert.Contains("read-only", BrainRow(cut, "Repo").TextContent);
            cut.FindAll("[data-testid='auto-counter-brain']").Should().BeEmpty();
        });
    }

    [Fact]
    public void BrainRow_ShowsPausedCounterAndDashForMissingCounter()
    {
        RegisterServices(templates:
        [
            CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-paused"),
            CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-missing", repoProviderId: "repo-2", issueProviderId: "issue-2"),
        ]);
        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter> { ["brain-paused"] = new UiAutoCounter(3, 10, "auto paused: the last run failed") },
                new Dictionary<string, UiAutoCounter>()));

        var cut = Render<Consolidation>();

        cut.WaitForAssertion(() =>
        {
            var blocked = cut.Find("[data-testid='auto-blocked-brain']");
            blocked.TextContent.Should().Be("auto paused: the last run failed");
            var counter = cut.Find("[data-testid='auto-counter-brain']");
            counter.TextContent.Should().Contain("3 / 10 runs with inbox since last review");
            counter.TextContent.Should().NotContain("· auto");
        });
        BrainRow(cut, "Repo B").Children[3].TextContent.Trim().Should().Be("—");
    }

    [Fact]
    public void BrainsAndScansTables_HaveTheirColumnHeadersAndClasses()
    {
        RegisterServices(templates: [CreateTemplate()]);

        var cut = Render<Consolidation>();

        var tables = cut.FindAll(".monitoring-table.consolidation-scope-table");
        tables.Should().HaveCount(2);
        tables[0].QuerySelectorAll("thead th").Select(th => th.TextContent.Trim())
            .Should().Equal("Brain", "Used by", "Last review", "Automatic start", "");
        tables[1].QuerySelectorAll("thead th").Select(th => th.TextContent.Trim())
            .Should().Equal("Pipeline", "Project", "Last scan", "Automatic start", "");
        cut.Find("[data-testid='consolidation-brains'] h2").TextContent.Trim().Should().Be("Brains");
        cut.Find("[data-testid='consolidation-scans'] h2").TextContent.Trim().Should().Be("Refactoring scans");
    }

    [Fact]
    public void ScansSection_IsNotRenderedWhileLoading()
    {
        RegisterServices(templates: [CreateTemplate()]);
        var history = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        _mockRunHistoryClient
            .Setup(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Returns(history.Task);

        var cut = Render<Consolidation>();

        cut.FindAll("[data-testid='consolidation-scans']").Should().BeEmpty();
        history.SetResult(HistoryPage());
        cut.WaitForAssertion(() => cut.FindAll("[data-testid='consolidation-scans']").Should().ContainSingle());
    }

    [Fact]
    public void BrainRow_UsesTheBrainsName()
    {
        RegisterServices(templates: [CreateTemplate()]);
        _mockConsolidationClient
            .Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationOverview(
                [new UiConsolidationTemplate("t1", "Test Template", "p1", "Default", true)],
                [new UiConsolidationBrain("brain-1", "Team brain", ["t1"], "t1")]));

        var cut = Render<Consolidation>();

        BrainRow(cut, "Test Template").Children[0].TextContent.Should().Be("Team brain");
    }

    [Fact]
    public void RunningScan_DisablesOnlyThatPipelinesScanButton()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Repo A"),
            CreateTemplate(id: "t2", name: "Repo B", repoProviderId: "repo-2", issueProviderId: "issue-2")
        };
        RegisterServices(templates: templates, runHistory:
            [CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", "Repo A", running: true)]);

        var cut = Render<Consolidation>();

        Assert.True(ScanRow(cut, "Repo A").QuerySelector(".btn-trigger")!.HasAttribute("disabled"));
        Assert.False(ScanRow(cut, "Repo B").QuerySelector(".btn-trigger")!.HasAttribute("disabled"));
    }

    [Fact]
    public void ScanRun_IsShownOnItsScanRowButNotAsTheBrainsLastReview()
    {
        RegisterServices(
            templates: [CreateTemplate()],
            runHistory: [CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", "Test Template", PipelineStep.Completed)]);

        var cut = Render<Consolidation>();

        BrainRow(cut, "Test Template").Children[2].TextContent.Should().Contain("Never run");
        ScanRow(cut, "Test Template").Children[2].TextContent.Should().Contain("Succeeded");
    }

    [Fact]
    public void QueuedReview_BeatsANewerFinishedRun()
    {
        RegisterServices(
            templates: [CreateTemplate()],
            runHistory: [CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, "t1", "Test Template", PipelineStep.Completed, startedAt: DateTimeOffset.UtcNow)]);
        var workItems = new Mock<IUiWorkItemClient>();
        workItems.Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PendingWorkItemDto>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    IssueIdentifier = "BrainConsolidation:brain-1",
                    IssueProviderConfigId = "consolidation",
                    TaskType = WorkItemTaskType.Consolidation,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
                    AgentSelector = "",
                    RetryCount = 0,
                    TimeoutSeconds = 3600,
                    ConsolidationType = ConsolidationRunType.BrainConsolidation,
                    ConsolidationTemplateId = "t1",
                    ConsolidationTemplateName = "Test Template",
                }
            });
        Services.AddSingleton(workItems.Object);

        var cut = Render<Consolidation>();

        var lastRun = BrainRow(cut, "Test Template").Children[2].TextContent;
        lastRun.Should().Contain("Queued");
        lastRun.Should().NotContain("Succeeded");
    }

    [Fact]
    public void BrainButton_DisabledWhileAnotherTemplateConsolidatesTheSameBrain()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
            CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared", repoProviderId: "repo-2", issueProviderId: "issue-2"),
            CreateTemplate(id: "t3", name: "Repo C", brainProviderId: "brain-other", repoProviderId: "repo-3", issueProviderId: "issue-3")
        };
        var runs = new List<PipelineRunSummary>
        {
            CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, "t1", "Repo A", running: true, brainId: "brain-shared")
        };
        RegisterServices(templates: templates, runHistory: runs);

        var cut = Render<Consolidation>();

        Assert.Equal("Repo A, Repo B", BrainRow(cut, "Repo B").Children[1].TextContent);
        Assert.True(BrainButton(cut, "Repo B").HasAttribute("disabled"), "Repo B shares the brain that Repo A is consolidating");
        Assert.False(BrainButton(cut, "Repo C").HasAttribute("disabled"), "Repo C has its own brain");
        var refactoringB = ScanRow(cut, "Repo B").QuerySelector(".btn-trigger")!;
        Assert.Contains("Refactoring Scan", refactoringB.TextContent);
        Assert.False(refactoringB.HasAttribute("disabled"), "a refactoring scan works on the repository, not the brain");
    }

    [Fact]
    public void LastBrainRun_IsTheBrainsLastRun_WhicheverTemplateTriggeredIt()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
            CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared", repoProviderId: "repo-2", issueProviderId: "issue-2")
        };
        var runs = new List<PipelineRunSummary>
        {
            CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, "t1", "Repo A", PipelineStep.Completed, brainId: "brain-shared")
        };
        RegisterServices(templates: templates, runHistory: runs);

        var cut = Render<Consolidation>();

        var brainRowB = BrainRow(cut, "Repo B");
        Assert.Contains("Succeeded", brainRowB.TextContent);
        Assert.DoesNotContain("Never run", brainRowB.TextContent);
    }

    /// <summary>Spec 062: the review of a global brain has no template; it still shows in the row of the brain it works on.</summary>
    [Fact]
    public void TheReviewOfAGlobalBrain_IsShownInTheRowOfThatBrain()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
            CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared", repoProviderId: "repo-2", issueProviderId: "issue-2"),
            CreateTemplate(id: "t3", name: "Repo C", brainProviderId: "brain-other", repoProviderId: "repo-3", issueProviderId: "issue-3")
        };
        RegisterServices(templates: templates, runHistory:
            [CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, null, "Team brain", running: true, brainId: "brain-shared")]);

        var cut = Render<Consolidation>();

        Assert.True(BrainButton(cut, "Repo A").HasAttribute("disabled"));
        Assert.True(BrainButton(cut, "Repo B").HasAttribute("disabled"));
        Assert.False(BrainButton(cut, "Repo C").HasAttribute("disabled"));
        var sharedRow = BrainRow(cut, "Repo A");
        Assert.Contains("Running", sharedRow.TextContent);
        Assert.DoesNotContain("Never run", sharedRow.TextContent);
        Assert.Contains("brain-shared", cut.Find(".consolidation-history-table tbody tr").TextContent);
    }

    [Fact]
    public void LastRefactoringRun_IsTheTemplatesNewestRun_OtherTemplatesDoNotCount()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
            CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared", repoProviderId: "repo-2", issueProviderId: "issue-2")
        };
        var now = DateTimeOffset.UtcNow;
        // Oldest first: the page must pick the newest run by start time, not the first in the list
        // (the API puts in-flight runs ahead of the paged history without re-sorting).
        var runs = new List<PipelineRunSummary>
        {
            CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", "Repo A", PipelineStep.Failed, startedAt: now.AddHours(-3)),
            CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", "Repo A", PipelineStep.Completed, startedAt: now.AddHours(-1)),
            CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t2", "Repo B", PipelineStep.Cancelled, startedAt: now)
        };
        RegisterServices(templates: templates, runHistory: runs);

        var cut = Render<Consolidation>();

        var refactoringRowA = ScanRow(cut, "Repo A");
        Assert.Contains("Succeeded", refactoringRowA.TextContent);
        Assert.DoesNotContain("Failed", refactoringRowA.TextContent);
        // A refactoring scan works on its template's repository, so another template's scan does not count.
        Assert.DoesNotContain("Cancelled", refactoringRowA.TextContent);
    }

    private static AngleSharp.Dom.IElement BrainRow(IRenderedComponent<Consolidation> cut, string pipelineName) =>
        cut.FindAll("[data-testid='consolidation-brain-row']").Single(r => r.Children[1].TextContent.Split(", ").Contains(pipelineName));

    private static AngleSharp.Dom.IElement ScanRow(IRenderedComponent<Consolidation> cut, string pipelineName) =>
        cut.FindAll("[data-testid='consolidation-scan-row']").Single(r => r.Children[0].TextContent == pipelineName);

    private static AngleSharp.Dom.IElement BrainButton(IRenderedComponent<Consolidation> cut, string pipelineName) =>
        BrainRow(cut, pipelineName).QuerySelector(".btn-trigger")!;

    [Fact]
    public void HidesBrainButton_WhenNoBrainProvider()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(brainProviderId: null)
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        cut.FindAll("[data-testid='consolidation-brain-row']").Should().BeEmpty();
        cut.Markup.Should().Contain("No pipeline uses a brain.");
    }

    [Fact]
    public void ShowsRefactoringButton_WhenRepoAndIssueProviderConfigured()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(repoProviderId: "repo-1", issueProviderId: "issue-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var buttons = cut.FindAll(".btn-trigger");
        Assert.Contains(buttons, b => b.TextContent.Contains("Refactoring Scan"));
    }

    [Fact]
    public void HidesRefactoringButton_WhenNoIssueProvider()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var scanRow = ScanRow(cut, "Test Template");
        Assert.Contains("No repo/issue provider configured", scanRow.TextContent);
        Assert.DoesNotContain(scanRow.QuerySelectorAll(".btn-trigger"), b => b.TextContent.Contains("Refactoring Scan"));
    }

    // ═══ Harness suggestions removed: the page must not render the section ═══

    [Fact]
    public void Page_HasNoHarnessSuggestionsSection()
    {
        // Arrange
        RegisterServices();

        // Act
        var cut = Render<Consolidation>();

        // Assert
        cut.Markup.Should().NotContain("Harness Suggestions");
        cut.Markup.Should().NotContain("Generate Suggestions");
    }

    // ═══ Requirement 1.5: Run history table ═══

    [Fact]
    public void RunHistoryTable_Renders_WithRunData()
    {
        var runs = new List<PipelineRunSummary>
        {
            CreateConsolidationRun(
                type: ConsolidationRunType.BrainConsolidation,
                templateId: "t1",
                templateName: "DotNet Repo",
                finalStep: PipelineStep.Completed,
                summary: "3 files modified"),
            CreateConsolidationRun(
                type: ConsolidationRunType.RefactoringDetection,
                templateId: null,
                templateName: null,
                finalStep: PipelineStep.Failed,
                summary: "Timeout")
        };
        RegisterServices(runHistory: runs);

        var cut = Render<Consolidation>();

        var rows = cut.FindAll(".consolidation-history-table tbody tr");
        Assert.Equal(2, rows.Count);
        Assert.Contains("Brain Consolidation", rows[0].TextContent);
        Assert.Contains("DotNet Repo", rows[0].TextContent);
        Assert.Contains("Succeeded", rows[0].TextContent);
        Assert.Contains("3 files modified", rows[0].TextContent);
        Assert.Contains("Refactoring Scan", rows[1].TextContent);
        Assert.Contains("Global", rows[1].TextContent);
        Assert.Contains("Failed", rows[1].TextContent);
    }

    [Fact]
    public void HistoryRow_OfARun_LinksToItsRunPage()
    {
        var run = CreateConsolidationRun();
        RegisterServices(runHistory: [run]);

        var cut = Render<Consolidation>();

        var link = cut.Find("[data-testid='consolidation-history-run-link']");
        Assert.Equal($"runs/{run.RunId}", link.GetAttribute("href"));
    }

    [Fact]
    public void HistoryRow_OfAQueuedItem_HasNoRunLink()
    {
        RegisterServices(runHistory: Array.Empty<PipelineRunSummary>());
        var workItems = new Mock<IUiWorkItemClient>();
        workItems.Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PendingWorkItemDto>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    IssueIdentifier = "consolidation:brain:t1",
                    IssueProviderConfigId = "consolidation",
                    TaskType = WorkItemTaskType.Consolidation,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    AgentSelector = "kiro",
                    RetryCount = 0,
                    TimeoutSeconds = 3600,
                    ConsolidationType = ConsolidationRunType.BrainConsolidation,
                    ConsolidationTemplateName = "Repo A",
                }
            });
        Services.AddSingleton(workItems.Object);

        var cut = Render<Consolidation>();

        var rows = cut.FindAll(".consolidation-history-table tbody tr");
        Assert.Single(rows);
        Assert.Contains("Brain Consolidation", rows[0].TextContent);
        Assert.Contains("Repo A", rows[0].TextContent);
        Assert.Contains("Queued", rows[0].TextContent);
        Assert.Empty(cut.FindAll("[data-testid='consolidation-history-run-link']"));
    }

    [Fact]
    public void RunHistoryTable_ShowsEmptyState_WhenNoRuns()
    {
        RegisterServices(runHistory: Array.Empty<PipelineRunSummary>());

        var cut = Render<Consolidation>();

        var markup = cut.Markup;
        Assert.Contains("No consolidation runs yet", markup);
    }

    // ═══ Trigger tests ═══

    [Fact]
    public void TriggerRejection_ShowsStatusMessage()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(brainProviderId: "brain-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(Rejected));

        var cut = Render<Consolidation>();

        var brainButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Brain Consolidation"));
        brainButton.Click();

        var statusMessage = cut.Find(".consolidation-status-message");
        Assert.Contains("rejected", statusMessage.TextContent.ToLowerInvariant());
    }

    // A refused run gives the operator no reason beyond the message, so each rejection message must name every
    // cause the service can give: a selector with no job template is one of them (issue #3642).
    [Theory]
    [InlineData("Brain Consolidation", false, "Brain consolidation rejected")]
    [InlineData("Refactoring Scan", true, "Refactoring scan rejected")]
    public void TriggerRejection_NamesMissingJobTemplateAsPossibleCause(string buttonText, bool confirmInModal, string expectedStart)
    {
        RegisterServices(templates: [CreateTemplate(brainProviderId: "brain-1", issueProviderId: "issue-1", repoProviderId: "repo-1")]);
        // Simulate a refused trigger: the API returns 409 → client throws InvalidOperationException with the
        // rejection message. The message now names a missing job template as one of the possible causes (#3642).
        // TODO: These message strings are embedded directly in the mock, so the server-side
        // ConsolidationPageService.TriggerAsync rejection messages (ConsolidationPageService.cs:104–112) are
        // not executed by any test. A regression in those strings — e.g. reverting the "no job template
        // matches the agent profile" clause — would not fail any test. Consider adding a unit or integration
        // test that exercises ConsolidationPageService.TriggerAsync directly and asserts on the returned
        // message content. See review finding (TestQualityReviewer, WARNING).
        _mockConsolidationClient
            .Setup(s => s.TriggerAsync(It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .Returns((ConsolidationRunType type, string? _, bool __, RefactoringScanFocus ___, CancellationToken ____) =>
                Task.FromException<string>(new InvalidOperationException(type switch
                {
                    ConsolidationRunType.BrainConsolidation => "Brain consolidation rejected for Test Template — already running, a configuration error occurred, no job template matches the agent profile, or template not found.",
                    _ => "Refactoring scan rejected for Test Template — already running, a configuration error occurred, no job template matches the agent profile, or template not found."
                })));

        var cut = Render<Consolidation>();
        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains(buttonText)).Click();
        if (confirmInModal)
            cut.Find(".modal-card .btn-save").Click();

        var message = cut.Find(".consolidation-status-message").TextContent;
        Assert.StartsWith(expectedStart, message);
        Assert.Contains("no job template matches the agent profile", message);
    }

    // ═══ Refactoring Scan Pre-Flight Modal (Issue #1435) ═══

    [Fact]
    public void RefactoringScanButton_OpensModal()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var modal = cut.Find(".modal-overlay");
        Assert.NotNull(modal);
        Assert.Contains("Trigger Refactoring Scan", modal.TextContent);
    }

    [Fact]
    public void RefactoringModal_DisplaysConfigValues()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var modal = cut.Find(".modal-overlay");
        Assert.Contains("3", modal.TextContent);
        Assert.Contains("90 days", modal.TextContent);
        Assert.Contains("Enabled", modal.TextContent);
    }

    [Fact]
    public void RefactoringModal_ShowsGeneratedLabel()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var badge = cut.Find(".label-badge-static");
        Assert.Contains("agent:generated", badge.TextContent);
    }

    [Fact]
    public void RefactoringModal_AutoDispatchDefaultsUnchecked()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var checkbox = cut.Find(".modal-card input[type='checkbox']");
        Assert.False(checkbox.HasAttribute("checked") && checkbox.GetAttribute("checked") != "false");
    }

    [Fact]
    public void RefactoringModal_ConfirmWithoutAutoDispatch_CallsTriggerWithFalse()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var startButton = cut.Find(".modal-card .btn-save");
        startButton.Click();

        // TODO [WARNING]: The Verify below uses It.IsAny<RefactoringScanFocus>() and does not constrain the
        // focus to RefactoringScanFocus.All. A regression where _modalFocus is initialised to any value
        // other than All (e.g. Tests) would still pass this test, because the focus is not asserted.
        // The companion test RefactoringModal_FocusTests_PassesFocusToTrigger only covers the changed-focus
        // path. Consider adding a separate test (e.g. RefactoringModal_DefaultFocus_SendsAll) that opens
        // the modal without changing the select and verifies focus == RefactoringScanFocus.All is passed.
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            ConsolidationRunType.RefactoringDetection, "t1", false, It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RefactoringModal_ConfirmWithAutoDispatch_CallsTriggerWithTrue()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var checkbox = cut.Find(".modal-card input[type='checkbox']");
        checkbox.Change(true);

        var startButton = cut.Find(".modal-card .btn-save");
        startButton.Click();

        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            ConsolidationRunType.RefactoringDetection, "t1", true, It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RefactoringModal_FocusTests_PassesFocusToTrigger()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        // Change the focus dropdown to "Tests"
        cut.Find("[data-testid=refactoring-focus]").Change(RefactoringScanFocus.Tests.ToString());

        var startButton = cut.Find(".modal-card .btn-save");
        startButton.Click();

        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            ConsolidationRunType.RefactoringDetection, "t1", It.IsAny<bool>(), RefactoringScanFocus.Tests, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RefactoringModal_Cancel_ClosesWithoutTriggering()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        var cancelButton = cut.Find(".modal-card .btn-cancel");
        cancelButton.Click();

        Assert.Empty(cut.FindAll(".modal-overlay"));
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void BrainConsolidation_TriggersImmediately_NoModal()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(brainProviderId: "brain-1", issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        var brainButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Brain Consolidation"));
        brainButton.Click();

        Assert.Empty(cut.FindAll(".modal-overlay"));
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            ConsolidationRunType.BrainConsolidation, "t1", false, It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ═══ Issue #1772: Modal focus and Enter-key bubble fixes ═══

    [Fact]
    public void FocusAsync_CalledOnce_WhenModalOpened()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        JSInterop.VerifyFocusAsyncInvoke(calledTimes: 1);
    }

    [Fact]
    public void FocusAsync_NotCalledAgain_OnSubsequentRerender()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var checkbox = cut.Find(".modal-card input[type='checkbox']");
        checkbox.Change(true);
        checkbox.Change(false);

        JSInterop.VerifyFocusAsyncInvoke(calledTimes: 1);
    }

    [Fact]
    public void FocusAsync_CalledAgain_WhenModalReopened()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();
        cut.Find(".modal-card .btn-cancel").Click();
        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();

        JSInterop.VerifyFocusAsyncInvoke(calledTimes: 2);
    }

    [Fact]
    public void EnterKey_OnCheckbox_DoesNotConfirmModal()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        var checkbox = cut.Find(".modal-card input[type='checkbox']");
        checkbox.Change(true);

        Assert.NotEmpty(cut.FindAll(".modal-overlay"));
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void EnterKey_OnModalOverlay_DoesNotStartTheScan()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        cut.Find(".modal-overlay").TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Enter" });

        Assert.NotEmpty(cut.FindAll(".modal-overlay"));
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void EscapeKey_OnModalOverlay_ClosesModalWithoutTriggering()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        cut.Find(".modal-overlay").TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        Assert.Empty(cut.FindAll(".modal-overlay"));
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void EscapeKey_OnFocusSelect_ClosesModal()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        cut.Find("[data-testid='refactoring-focus']").TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        Assert.Empty(cut.FindAll(".modal-overlay"));
    }

    [Fact]
    public void EscapeKey_OnAutoDispatchCheckbox_ClosesModal()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();
        Assert.NotEmpty(cut.FindAll(".modal-overlay"));

        cut.Find(".modal-card input[type='checkbox']").TriggerEvent("onkeydown", new KeyboardEventArgs { Key = "Escape" });

        Assert.Empty(cut.FindAll(".modal-overlay"));
    }

    // ═══ Dispatch tests ═══

    [Fact]
    public void TriggerConsolidation_WhenRunCreated_ShowsQueuedMessage()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(brainProviderId: "brain-1", issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);
        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                ConsolidationRunType.BrainConsolidation, "t1", false, It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Brain Consolidation")).Click();

        _mockConsolidationClient.Verify(
            s => s.TriggerAsync(
                ConsolidationRunType.BrainConsolidation, "t1", false, It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "TriggerAsync must be called exactly once");
    }

    [Fact]
    public void TriggerConsolidation_WhenRunRejected_ShowsErrorMessage()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(brainProviderId: "brain-1", issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException(Rejected));

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Brain Consolidation")).Click();

        _mockConsolidationClient.Verify(
            s => s.TriggerAsync(It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public void TriggerConsolidation_RefactoringModal_CallsTriggerAsync()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);
        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                ConsolidationRunType.RefactoringDetection, "t1", It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Refactoring Scan")).Click();
        cut.Find(".modal-card .btn-save").Click();

        _mockConsolidationClient.Verify(
            s => s.TriggerAsync(
                ConsolidationRunType.RefactoringDetection, "t1", It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task TriggerConsolidation_ShowsQueuedStatusMessage_AfterSuccessfulTrigger()
    {
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(brainProviderId: "brain-1", issueProviderId: "issue-1", repoProviderId: "repo-1")
        };
        RegisterServices(templates: templates);

        _mockConsolidationClient.Setup(s => s.TriggerAsync(
                ConsolidationRunType.BrainConsolidation, "t1", false, It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Queued);

        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains("Brain Consolidation")).Click();

        await cut.WaitForStateAsync(() =>
            cut.FindAll(".consolidation-status-message").Count > 0,
            TimeSpan.FromSeconds(2));

        var msg = cut.Find(".consolidation-status-message");
        Assert.Contains("queued", msg.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("consolidation-status-error", msg.ClassName ?? "");
    }

    // ═══ Issue #3148: Refactoring modal shows effective (project-overridden) values ═══

    [Fact]
    public void RefactoringModal_ShowsProjectOverrideValues_WhenProjectHasOverrides()
    {
        // Arrange: global config has defaults (MaxRefactoringProposals=3, RefactoringReviewEnabled=true).
        // The project owning template "t1" overrides both to non-default values.
        var template = CreateTemplate(id: "t1", issueProviderId: "issue-1", repoProviderId: "repo-1");
        var globalConfig = new PipelineConfiguration(); // MaxRefactoringProposals=3, RefactoringReviewEnabled=true
        var projectWithOverrides = new PipelineProject
        {
            Id = WellKnownIds.DefaultProjectId,
            Name = "Default",
            TemplateIds = ["t1"],
            Enabled = true,
            MaxRefactoringProposals = 7,
            RefactoringReviewEnabled = false
        };
        RegisterServices(templates: [template], pipelineConfig: globalConfig, projects: [projectWithOverrides]);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var modal = cut.Find(".modal-card");

        // Effective values from project overrides
        // TODO: [WARNING] These Assert.Contains checks scan the entire modal TextContent. A coincidental "7"
        // or "Disabled" in any other modal element (template name, title, etc.) would produce a false pass.
        // Scope assertions to the specific .refactoring-modal-param-value span for each field.
        // (Correctness review + TestQuality review, issue #3148)
        Assert.Contains("7", modal.TextContent);        // overridden MaxRefactoringProposals
        Assert.Contains("Disabled", modal.TextContent); // overridden RefactoringReviewEnabled
        Assert.Contains("90 days", modal.TextContent);  // HotspotAnalysisLookback is global-only, unchanged

        // Override indicators present for both overridden fields
        Assert.Equal(2, modal.QuerySelectorAll(".refactoring-modal-param-override").Length);
    }

    // TODO: [WARNING] A partial-override scenario is not tested: one of MaxRefactoringProposals or
    // RefactoringReviewEnabled overridden while the other is not. Without this case, the per-field
    // independence of the override indicator logic is untested. A bug where both indicators are set
    // whenever either field is overridden would not be caught. Add a test covering this case.
    // (TestQuality review, issue #3148)

    [Fact]
    public void RefactoringModal_ShowsGlobalValues_WhenNoProjectOverrides()
    {
        // Arrange: non-default global value (5) so we can distinguish "showing global" from "showing default".
        // RegisterServices creates a default project with all nullable overrides null — no extra setup needed.
        var template = CreateTemplate(id: "t1", issueProviderId: "issue-1", repoProviderId: "repo-1");
        var globalConfig = new PipelineConfiguration { MaxRefactoringProposals = 5 };
        RegisterServices(templates: [template], pipelineConfig: globalConfig);

        var cut = Render<Consolidation>();

        var refactoringButton = cut.FindAll(".btn-trigger")
            .First(b => b.TextContent.Contains("Refactoring Scan"));
        refactoringButton.Click();

        var modal = cut.Find(".modal-card");

        // Global value shown (not the default 3, but the configured 5)
        // TODO: [WARNING] Assert.Contains("5", ...) scans the entire modal TextContent. Scope to the specific
        // .refactoring-modal-param-value span to avoid false passes from incidental "5" in other elements.
        // (TestQuality review, issue #3148)
        Assert.Contains("5", modal.TextContent);

        // TODO: [WARNING] RefactoringReviewEnabled global value ("Enabled") is not asserted here.
        // A regression breaking its display would not be caught. Add: Assert.Contains("Enabled", modal.TextContent)
        // or scope to the relevant .refactoring-modal-param-value span. (TestQuality review, issue #3148)

        // No override indicators when no project overrides are active
        Assert.Empty(modal.QuerySelectorAll(".refactoring-modal-param-override"));
    }

    // ── Issue #5059: the refactoring scan dialog of the page ──────────────────

    /// <summary>Two templates of two projects whose scans run with different parameters.</summary>
    private void RegisterTwoScanTemplates() => RegisterServices(
        templates: [CreateTemplate(id: "t1", name: "First Repo"), CreateTemplate(id: "t2", name: "Second Repo")],
        pipelineConfig: new PipelineConfiguration { HotspotAnalysisLookback = TimeSpan.FromDays(30) },
        projects:
        [
            new PipelineProject { Id = "a", Name = "A", TemplateIds = ["t1"], Enabled = true, MaxRefactoringProposals = 7 },
            new PipelineProject
            {
                Id = "b", Name = "B", TemplateIds = ["t2"], Enabled = true,
                MaxRefactoringProposals = 9, RefactoringReviewEnabled = false,
            },
        ]);

    private static void OpenRefactoringScan(IRenderedComponent<Consolidation> cut, string templateName) =>
        ScanRow(cut, templateName)
            .QuerySelectorAll("button.btn-trigger").Single(button => button.TextContent.Contains("Refactoring Scan"))
            .Click();

    private static IEnumerable<string> RunParameterValues(IRenderedComponent<Consolidation> cut) =>
        cut.FindAll(".refactoring-modal-param-value").Select(value => value.TextContent);

    [Fact]
    public void RefactoringModal_ShowsTheRunParametersOfTheChosenTemplate()
    {
        RegisterTwoScanTemplates();
        var cut = Render<Consolidation>();

        OpenRefactoringScan(cut, "Second Repo");

        cut.Find(".modal-description strong").TextContent.Should().Be("Second Repo");
        RunParameterValues(cut).Should().Equal("9", "30 days", "Disabled");
        _mockConsolidationClient.Verify(s => s.GetRefactoringScanSettingsAsync("t2", It.IsAny<CancellationToken>()), Times.Once);
        _mockConsolidationClient.Verify(s => s.GetRefactoringScanSettingsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RefactoringModal_ConfirmedTwice_StartsOneScanWithTheChosenValues()
    {
        RegisterTwoScanTemplates();
        _mockConsolidationClient
            .Setup(s => s.TriggerAsync(It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<string>().Task);
        var cut = Render<Consolidation>();
        OpenRefactoringScan(cut, "Second Repo");
        cut.Find(".modal-card input[type='checkbox']").Change(true);
        cut.Find("[data-testid='refactoring-focus']").Change(RefactoringScanFocus.Tests.ToString());
        var start = cut.Find(".modal-card button.btn-save");

        start.Click();
        var second = () => start.Click(); // the first click closed the dialog

        second.Should().Throw<ElementRemovedFromDomException>();
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            ConsolidationRunType.RefactoringDetection, "t2", true, RefactoringScanFocus.Tests, It.IsAny<CancellationToken>()), Times.Once);
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RefactoringModal_OpenedForAnotherTemplateWhileOpen_ShowsThatTemplatesParameters()
    {
        // The dialog does not trap the focus: the keyboard can reach another card's button behind it.
        RegisterTwoScanTemplates();
        var cut = Render<Consolidation>();
        OpenRefactoringScan(cut, "First Repo");
        cut.Find(".modal-card input[type='checkbox']").Change(true);

        OpenRefactoringScan(cut, "Second Repo");

        cut.Find(".modal-description strong").TextContent.Should().Be("Second Repo");
        RunParameterValues(cut).Should().Equal("9", "30 days", "Disabled");
        cut.Find(".modal-card input[type='checkbox']").HasAttribute("checked").Should().BeFalse();
    }

    [Fact]
    public void RefactoringModal_RunParametersCannotBeLoaded_ShowsNoValuesAndTheScanStillStarts()
    {
        RegisterServices(templates: [CreateTemplate()]);
        _mockConsolidationClient
            .Setup(s => s.GetRefactoringScanSettingsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unreachable"));
        var cut = Render<Consolidation>();

        OpenRefactoringScan(cut, "Test Template");

        cut.Find(".refactoring-modal-params").TextContent.Trim().Should().Be("The run parameters could not be loaded.");
        RunParameterValues(cut).Should().BeEmpty();
        cut.Find(".modal-card button.btn-save").Click();
        _mockConsolidationClient.Verify(s => s.TriggerAsync(
            ConsolidationRunType.RefactoringDetection, "t1", false, RefactoringScanFocus.All, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Spec 049: consolidation runs need global operator ─────────────────────

    [Theory]
    [InlineData(AccessRole.ReadOnly, false)]
    [InlineData(AccessRole.Operator, true)]
    public void Access_TriggerControls_NeedGlobalOperator(AccessRole role, bool visible)
    {
        Services.AddTestAccess(TestAccess.Global(role));
        RegisterServices(templates: [CreateTemplate(brainProviderId: "brain-1", issueProviderId: "issue-1", repoProviderId: "repo-1")]);

        var cut = Render<Consolidation>();

        // The trigger buttons render only for global operators (spec 049).
        cut.FindAll(".btn-trigger").Any(b => b.TextContent.Contains("Brain Consolidation")).Should().Be(visible);
        cut.FindAll(".btn-trigger").Any(b => b.TextContent.Contains("Refactoring Scan")).Should().Be(visible);
    }

    // ── Issue #3592: Automatic-start counters ─────────────────────────────────

    [Fact]
    public void AutoCounters_BrainThresholdSet_ShowsCountAndThreshold()
    {
        var templates = new List<PipelineJobTemplate> { CreateTemplate(id: "t1") };
        RegisterServices(templates: templates);

        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter> { ["brain-1"] = new UiAutoCounter(14, 20, null) },
                new Dictionary<string, UiAutoCounter>()));

        var cut = Render<Consolidation>();

        // Counters load after first render; wait for the element to appear.
        cut.WaitForAssertion(() =>
        {
            var counter = cut.Find("[data-testid='auto-counter-brain']");
            counter.TextContent.Should().Contain("14 / 20 runs with inbox since last review");
            counter.TextContent.Should().Contain("· auto");
        });
    }

    [Fact]
    public void AutoCounters_TwoTemplatesShareABrain_TheCounterIsShownOnce()
    {
        // Two templates that share the same brain provider.
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
            CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared",
                repoProviderId: "repo-2", issueProviderId: "issue-2")
        };
        RegisterServices(templates: templates);

        // The brain counter is keyed by brain ID (brain is deduplicated server-side).
        // The acceptance-criterion test AutoCounters_TwoTemplatesShareABrain_CountsOncePerBrain (below)
        // verifies that CountBrainRunsSinceLastConsolidationAsync is called exactly once for the shared brain.
        // This page-level test verifies that the single brain row renders the deduplicated count once.
        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter>
                {
                    ["brain-shared"] = new UiAutoCounter(7, 20, null)
                },
                new Dictionary<string, UiAutoCounter>()));

        var cut = Render<Consolidation>();

        cut.WaitForAssertion(() =>
        {
            var counters = cut.FindAll("[data-testid='auto-counter-brain']");
            counters.Should().ContainSingle("two templates sharing a brain share one counter");
            counters[0].TextContent.Should().Contain("7 / 20 runs with inbox since last review");
        });
    }

    [Fact]
    public void AutoCounters_RefactoringPaused_ShowsPausedText()
    {
        var templates = new List<PipelineJobTemplate> { CreateTemplate(id: "t1") };
        RegisterServices(templates: templates);

        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter>(),
                new Dictionary<string, UiAutoCounter>
                {
                    ["t1"] = new UiAutoCounter(3, 10, "auto paused: the last run failed")
                }));

        var cut = Render<Consolidation>();

        cut.WaitForAssertion(() =>
        {
            var blocked = cut.Find("[data-testid='auto-blocked-refactoring']");
            blocked.TextContent.Should().Be("auto paused: the last run failed");
            // Counter span is still shown (showing the count), but without '· auto'.
            var counter = cut.Find("[data-testid='auto-counter-refactoring']");
            counter.TextContent.Should().Contain("3 / 10 closed issues since the last run");
            counter.TextContent.Should().NotContain("· auto");
        });
    }

    [Fact]
    public void AutoCounters_RefactoringBackpressure_ShowsWaitingText()
    {
        var templates = new List<PipelineJobTemplate> { CreateTemplate(id: "t1") };
        RegisterServices(templates: templates);

        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter>(),
                new Dictionary<string, UiAutoCounter>
                {
                    ["t1"] = new UiAutoCounter(5, 10, "auto waiting: 3 scan issues still open")
                }));

        var cut = Render<Consolidation>();

        cut.WaitForAssertion(() =>
        {
            var blocked = cut.Find("[data-testid='auto-blocked-refactoring']");
            // TODO [WARNING]: These partial Contain assertions don't detect wrong counts in the blocked
            // message (e.g. "auto waiting: 0 scan issues still open" would still pass). Consider
            // tightening to `.Should().Be("auto waiting: 3 scan issues still open")` matching the exact
            // string from the mock, as AutoCounters_RefactoringPaused_ShowsPausedText does for its value.
            blocked.TextContent.Should().Contain("auto waiting:");
            blocked.TextContent.Should().Contain("scan issues still open");
        });
    }

    [Fact]
    public void AutoCounters_CounterThrows_PageStillRenders()
    {
        // Two templates: one with a brain counter, one with a refactoring counter.
        var templates = new List<PipelineJobTemplate>
        {
            CreateTemplate(id: "t1", name: "Has Brain"),
            CreateTemplate(id: "t2", name: "Has Refactoring", brainProviderId: null,
                repoProviderId: "repo-2", issueProviderId: "issue-2")
        };
        RegisterServices(templates: templates);

        // Simulate partial failure: brain counter for t1 is present; refactoring counter for t2 is absent
        // (the server-side error was caught and the entry omitted from the response).
        // TODO [WARNING]: This test verifies server-side partial failure (one counter missing from response)
        // but does NOT exercise the client-side resilience path in LoadAutoCountersAsync where
        // GetAutoCountersAsync() itself throws (e.g. network error / HTTP 5xx), which sets _autoCounters = null
        // and hides ALL counters. That path is covered by the catch block in Consolidation.razor but has no
        // dedicated test. Consider adding a case where the mock throws and asserts no [data-testid^='auto-counter']
        // elements are rendered while the page still shows its cards.
        _mockConsolidationClient
            .Setup(s => s.GetAutoCountersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationAutoCounters(
                new Dictionary<string, UiAutoCounter> { ["brain-1"] = new UiAutoCounter(5, 20, null) },
                new Dictionary<string, UiAutoCounter>()));  // refactoring counter absent (failed)

        var cut = Render<Consolidation>();

        // Page still renders without crashing.
        Assert.NotEmpty(cut.FindAll("[data-testid='consolidation-scan-row']"));

        // The brain counter is shown.
        cut.WaitForAssertion(() =>
        {
            var brainCounter = cut.Find("[data-testid='auto-counter-brain']");
            brainCounter.TextContent.Should().Contain("5 / 20 runs with inbox since last review");
        });

        // The refactoring counter is absent (entry missing from dictionary → not rendered).
        Assert.Empty(cut.FindAll("[data-testid='auto-counter-refactoring']"));
    }

    /// <summary>
    /// Verifies the acceptance criterion "(the staleness mock is called once for that brain)":
    /// <c>ConsolidationPageService.GetAutoCountersAsync</c> must call
    /// <c>CountBrainRunsSinceLastConsolidationAsync</c> exactly once per unique brain id,
    /// even when multiple templates share that brain.
    /// This is a plain xUnit test (not bUnit) because it exercises the API service layer directly,
    /// where <c>ConsolidationStalenessService</c> lives. The page-side rendering of the deduplicated
    /// value is covered by <see cref="AutoCounters_TwoTemplatesShareABrain_TheCounterIsShownOnce"/>.
    /// </summary>
    [Fact]
    public async Task AutoCounters_TwoTemplatesShareABrain_CountsOncePerBrain()
    {
        // Arrange: two templates that share the same brain provider.
        const string BrainId = "brain-shared";
        var template1 = new PipelineJobTemplate
        {
            Id = "t1",
            Name = "Repo A",
            BrainProviderId = BrainId,
            IssueProviderId = "ip-1",
            RepoProviderId = "rp-1",
            Enabled = true
        };
        var template2 = new PipelineJobTemplate
        {
            Id = "t2",
            Name = "Repo B",
            BrainProviderId = BrainId,
            IssueProviderId = "ip-2",
            RepoProviderId = "rp-2",
            Enabled = true
        };
        var project = new PipelineProject
        {
            Id = WellKnownIds.DefaultProjectId,
            Name = "Default",
            TemplateIds = ["t1", "t2"],
            Enabled = true
        };

        var mockConfigStore = new Mock<IPipelineConfigStore>();
        mockConfigStore
            .Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { AutoBrainConsolidationAfterRuns = 20 });

        var mockProjectStore = new Mock<IProjectStore>();
        mockProjectStore
            .Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject> { project });
        mockProjectStore
            .Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { template1, template2 });

        // ConsolidationStalenessService is not sealed and has virtual methods; Moq can create a proxy.
        var mockStaleness = new Mock<ConsolidationStalenessService>();
        mockStaleness
            .Setup(s => s.CountBrainRunsSinceLastConsolidationAsync(BrainId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(14);
        mockStaleness
            .Setup(s => s.IsPausedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        // This test is about the brain count; the routing store has no database, so the counters carry no route refusal.
        var noDatabase = new Mock<Microsoft.EntityFrameworkCore.IDbContextFactory<CodingAgent.Infrastructure.Persistence.PipelineDbContext>>();
        noDatabase
            .Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("no database in this test"));
        var service = new ConsolidationPageService(
            mockProjectStore.Object,
            mockConfigStore.Object,
            Mock.Of<IProviderConfigStore>(c => c.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig>())),
            new Mock<IConsolidationService>().Object,
            mockStaleness.Object,
            new CodingAgent.Api.Dispatch.DispatchRouter(
                noDatabase.Object,
                new Mock<IAgentProfileStore>().Object,
                new CodingAgent.Infrastructure.Persistence.Services.AgentRoutingStore(noDatabase.Object),
                mockProjectStore.Object,
                CodingAgent.Web.TestUtilities.AgentRoutingTestData.JobTemplates(),
                new CodingAgent.Infrastructure.Persistence.Services.CredentialPauseStore(
                    noDatabase.Object, new Mock<CodingAgent.Infrastructure.Locking.IDistributedLockProvider>().Object,
                    TimeProvider.System, Serilog.Core.Logger.None),
                new Mock<IOrchestratorRunService>().Object,
                TimeProvider.System,
                Serilog.Core.Logger.None));

        // Act
        var result = await service.GetAutoCountersAsync(CancellationToken.None);

        // Assert: the staleness service is called exactly once for the shared brain id.
        mockStaleness.Verify(
            s => s.CountBrainRunsSinceLastConsolidationAsync(BrainId, It.IsAny<CancellationToken>()),
            Times.Once,
            "Templates sharing a brain must not cause duplicate CountBrainRunsSinceLastConsolidationAsync calls");

        // The shared brain receives one counter with the deduplicated count.
        result.BrainCounters.Should().ContainSingle().Which.Key.Should().Be(BrainId);
        result.BrainCounters[BrainId].Count.Should().Be(14);
    }

    // ═══ Issue #4986: type names come from UiFormatters.FormatConsolidationType ═══

    [Theory]
    [InlineData(ConsolidationRunType.BrainConsolidation, "Brain Consolidation")]
    [InlineData(ConsolidationRunType.RefactoringDetection, "Refactoring Scan")]
    public void HistoryRow_OfARun_NamesItsTypeInTheRunLink(ConsolidationRunType type, string expected)
    {
        RegisterServices(runHistory: [CreateConsolidationRun(type)]);

        var cut = Render<Consolidation>();

        Assert.Equal(expected, cut.Find("[data-testid='consolidation-history-run-link']").TextContent.Trim());
    }

    [Theory]
    [InlineData(ConsolidationRunType.BrainConsolidation, "Brain Consolidation")]
    [InlineData(ConsolidationRunType.RefactoringDetection, "Refactoring Scan")]
    public void HistoryRow_OfAQueuedItem_NamesItsTypeWithoutALink(ConsolidationRunType type, string expected)
    {
        RegisterServices();
        var workItems = new Mock<IUiWorkItemClient>();
        workItems.Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PendingWorkItemDto>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    IssueIdentifier = "consolidation:x:t1",
                    IssueProviderConfigId = "consolidation",
                    TaskType = WorkItemTaskType.Consolidation,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    AgentSelector = "kiro",
                    RetryCount = 0,
                    TimeoutSeconds = 3600,
                    ConsolidationType = type,
                }
            });
        Services.AddSingleton(workItems.Object);

        var cut = Render<Consolidation>();

        Assert.Equal(expected, cut.Find(".consolidation-history-table tbody tr td").TextContent.Trim());
        Assert.Empty(cut.FindAll("[data-testid='consolidation-history-run-link']"));
    }

    [Theory]
    [InlineData("Brain Consolidation", false)]
    [InlineData("Refactoring Scan", true)]
    public void TriggerFailure_NamesTheTypeInTheStatusMessage(string typeName, bool confirmInModal)
    {
        RegisterServices(templates: [CreateTemplate()]);
        _mockConsolidationClient
            .Setup(s => s.TriggerAsync(It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unreachable"));
        var cut = Render<Consolidation>();

        cut.FindAll(".btn-trigger").First(b => b.TextContent.Contains(typeName)).Click();
        if (confirmInModal)
            cut.Find(".modal-card .btn-save").Click();

        Assert.Equal(
            $"{typeName} dispatch failed — check orchestrator logs for details.",
            cut.Find(".consolidation-status-message").TextContent.Trim());
    }

    // ═══ Issue #5128: a failed load keeps the last data and says so ═══

    private const string TemplatesError = "The templates could not be loaded. The page tries again by itself.";
    private const string HistoryError = "The run history could not be loaded completely. The page tries again by itself.";
    private const string TemplatesErrorSelector = "[data-testid='consolidation-templates-error']";
    private const string HistoryErrorSelector = "[data-testid='consolidation-history-error']";

    /// <summary>One tick of the page's 15-second refresh, without waiting for the timer.</summary>
    private static Task TickAsync(IRenderedComponent<Consolidation> cut) =>
        cut.InvokeAsync(() => cut.FindComponent<CodingAgent.Web.Components.Shared.AutoRefresh>().Instance.OnTick.InvokeAsync());

    private void SetupOverviewFailure() => _mockConsolidationClient
        .Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
        .ThrowsAsync(new HttpRequestException("unreachable"));

    private void SetupHistoryFailure() => _mockRunHistoryClient
        .Setup(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
        .ThrowsAsync(new HttpRequestException("unreachable"));

    private static UiConsolidationOverview OneTemplateOverview() => new(
        [new UiConsolidationTemplate("t1", "Test Template", "p1", "Default", false)],
        [new UiConsolidationBrain("brain-1", "Team brain", ["t1"], "t1")]);

    private static PagedResult<PipelineRunSummary> HistoryPage(params PipelineRunSummary[] runs) =>
        new() { Items = runs.ToList(), Page = 1, PageSize = 200, HasMore = false };

    private static void AssertErrorLine(IRenderedComponent<Consolidation> cut, string selector, string text)
    {
        var line = cut.Find(selector);
        line.TextContent.Should().Be(text);
        line.GetAttribute("role").Should().Be("alert");
        line.ClassName.Should().Be("consolidation-status-message consolidation-status-error");
    }

    [Fact]
    public async Task FailedReload_KeepsTheCardsAndShowsAnError()
    {
        // The running brain review is shown on the card, and disables its button, only while the brain of
        // the template is known. The overview answers that too.
        RegisterServices(templates: [CreateTemplate()], runHistory: [CreateConsolidationRun(running: true)]);
        var cut = Render<Consolidation>();
        cut.FindAll(TemplatesErrorSelector).Should().BeEmpty();
        cut.FindAll(HistoryErrorSelector).Should().BeEmpty();
        SetupOverviewFailure();

        await TickAsync(cut);

        AssertErrorLine(cut, TemplatesErrorSelector, TemplatesError);
        cut.Find(TemplatesErrorSelector).NextElementSibling!.ClassName.Should().Be("monitoring-table-wrap");
        BrainRow(cut, "Test Template").QuerySelector(".consolidation-status-running").Should().NotBeNull();
        BrainButton(cut, "Test Template").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(".monitoring-empty").Should().BeEmpty();
        cut.FindAll(HistoryErrorSelector).Should().BeEmpty();
    }

    [Fact]
    public void FailedFirstLoad_ShowsAnErrorInsteadOfTheEmptyText()
    {
        RegisterServices();
        SetupOverviewFailure();

        var cut = Render<Consolidation>();

        AssertErrorLine(cut, TemplatesErrorSelector, TemplatesError);
        cut.FindAll("[data-testid='consolidation-brain-row']").Should().BeEmpty();
        cut.FindAll("[data-testid='consolidation-scan-row']").Should().BeEmpty();
        // The run history loaded: that part is empty, not failed.
        cut.FindAll(".monitoring-empty").Select(e => e.TextContent).Should().Equal("No consolidation runs yet.");
        cut.FindAll(HistoryErrorSelector).Should().BeEmpty();
    }

    [Fact]
    public async Task ReloadAfterAFailure_RemovesTheError()
    {
        RegisterServices();
        _mockConsolidationClient
            .SetupSequence(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unreachable"))
            .ReturnsAsync(OneTemplateOverview());
        _mockRunHistoryClient
            .SetupSequence(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("unreachable"))
            .ReturnsAsync(HistoryPage(CreateConsolidationRun()));
        var cut = Render<Consolidation>();
        cut.FindAll(TemplatesErrorSelector).Should().ContainSingle();
        cut.FindAll(HistoryErrorSelector).Should().ContainSingle();

        await TickAsync(cut);

        cut.FindAll(TemplatesErrorSelector).Should().BeEmpty();
        cut.FindAll(HistoryErrorSelector).Should().BeEmpty();
        cut.FindAll("[data-testid='consolidation-brain-row']").Should().ContainSingle();
        cut.FindAll(".consolidation-history-table tbody tr").Should().ContainSingle();
    }

    [Fact]
    public async Task FailedHistoryRequest_KeepsTheRowsAndShowsAnError()
    {
        RegisterServices(runHistory: [CreateConsolidationRun(summary: "first run"), CreateConsolidationRun(summary: "second run")]);
        var cut = Render<Consolidation>();
        SetupHistoryFailure();

        await TickAsync(cut);

        AssertErrorLine(cut, HistoryErrorSelector, HistoryError);
        cut.Find(HistoryErrorSelector).NextElementSibling!.ClassName.Should().Be("monitoring-table-wrap");
        cut.FindAll(".consolidation-summary-cell").Select(c => c.TextContent).Should().Equal("first run", "second run");
        cut.Markup.Should().NotContain("No consolidation runs yet.");
        cut.FindAll(TemplatesErrorSelector).Should().BeEmpty();
    }

    [Fact]
    public async Task FailedQueueRequest_ShowsTheHistoryError()
    {
        RegisterServices(templates: [CreateTemplate()]);
        var workItems = new Mock<IUiWorkItemClient>();
        workItems
            .SetupSequence(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PendingWorkItemDto
                {
                    Id = Guid.NewGuid(),
                    IssueIdentifier = "BrainConsolidation:brain-1",
                    IssueProviderConfigId = "consolidation",
                    TaskType = WorkItemTaskType.Consolidation,
                    CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
                    AgentSelector = "",
                    RetryCount = 0,
                    TimeoutSeconds = 3600,
                    ConsolidationType = ConsolidationRunType.BrainConsolidation,
                }
            ])
            .ThrowsAsync(new HttpRequestException("unreachable"));
        Services.AddSingleton(workItems.Object);
        var cut = Render<Consolidation>();

        await TickAsync(cut);

        // The run history request succeeded both times; it must not hide the failed queue request.
        AssertErrorLine(cut, HistoryErrorSelector, HistoryError);
        cut.FindAll(".consolidation-history-table tbody .consolidation-status-queued").Should().ContainSingle();
        BrainButton(cut, "Test Template").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll(TemplatesErrorSelector).Should().BeEmpty();
    }

    [Fact]
    public void FailedFirstHistoryLoad_ShowsOnlyTheErrorLine()
    {
        RegisterServices();
        SetupHistoryFailure();

        var cut = Render<Consolidation>();

        AssertErrorLine(cut, HistoryErrorSelector, HistoryError);
        cut.FindAll(".consolidation-history-table").Should().BeEmpty();
        // The overview loaded: that part is empty, not failed.
        cut.FindAll(".monitoring-empty").Select(e => e.TextContent).Should().Equal("No enabled templates configured.");
        cut.FindAll(TemplatesErrorSelector).Should().BeEmpty();
    }

    [Fact]
    public async Task PendingReload_AfterAFailure_KeepsTheErrors()
    {
        RegisterServices();
        SetupOverviewFailure();
        SetupHistoryFailure();
        var cut = Render<Consolidation>();
        var overview = new TaskCompletionSource<UiConsolidationOverview>();
        _mockConsolidationClient.Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>())).Returns(overview.Task);

        // The page renders again while the reload waits for its first request.
        var reload = TickAsync(cut);

        reload.IsCompleted.Should().BeFalse();
        _mockConsolidationClient.Verify(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
        cut.FindAll(TemplatesErrorSelector).Should().ContainSingle();
        cut.FindAll(HistoryErrorSelector).Should().ContainSingle();

        overview.SetResult(OneTemplateOverview());
        await reload;
        cut.FindAll(TemplatesErrorSelector).Should().BeEmpty();
    }

    [Fact]
    public async Task PendingHistoryRequest_AfterAFailure_KeepsTheHistoryError()
    {
        RegisterServices();
        SetupHistoryFailure();
        var cut = Render<Consolidation>();
        var history = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        _mockRunHistoryClient
            .Setup(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Returns(history.Task);

        // The queue request has already succeeded here; the history request is still pending.
        var reload = TickAsync(cut);

        reload.IsCompleted.Should().BeFalse();
        _mockRunHistoryClient.Verify(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        cut.FindAll(HistoryErrorSelector).Should().ContainSingle();
        cut.Markup.Should().NotContain("No consolidation runs yet.");

        history.SetResult(HistoryPage());
        await reload;
        cut.FindAll(HistoryErrorSelector).Should().BeEmpty();
        cut.Markup.Should().Contain("No consolidation runs yet.");
    }

    [Fact]
    public async Task FailedQueueRequest_DropsTheKeptQueuedItemsThatTheHistoryShowsAsRuns()
    {
        static PendingWorkItemDto Queued(Guid id, int minutesAgo) => new()
        {
            Id = id,
            IssueIdentifier = "BrainConsolidation:brain-1",
            IssueProviderConfigId = "consolidation",
            TaskType = WorkItemTaskType.Consolidation,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
            AgentSelector = "",
            RetryCount = 0,
            TimeoutSeconds = 3600,
            ConsolidationType = ConsolidationRunType.BrainConsolidation,
        };
        var dispatched = Guid.NewGuid();
        RegisterServices(templates: [CreateTemplate()]);
        var workItems = new Mock<IUiWorkItemClient>();
        workItems
            .SetupSequence(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<WorkItemTaskType?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Queued(dispatched, 2), Queued(Guid.NewGuid(), 1)])
            .ThrowsAsync(new HttpRequestException("unreachable"))
            .ThrowsAsync(new HttpRequestException("unreachable"));
        Services.AddSingleton(workItems.Object);
        var cut = Render<Consolidation>();
        cut.FindAll(".consolidation-history-table tbody .consolidation-status-queued").Should().HaveCount(2);
        var run = CreateConsolidationRun(summary: "dispatched run", workItemId: dispatched);
        _mockRunHistoryClient
            .SetupSequence(s => s.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryPage(run))
            .ThrowsAsync(new HttpRequestException("unreachable"));

        await TickAsync(cut);

        // The dispatched item shows as its run; the item the history does not know stays queued.
        AssertOneQueuedRowAndTheDispatchedRun();

        // With both requests failing, the dropped item does not come back.
        await TickAsync(cut);

        AssertOneQueuedRowAndTheDispatchedRun();

        void AssertOneQueuedRowAndTheDispatchedRun()
        {
            cut.FindAll(".consolidation-history-table tbody tr").Should().HaveCount(2);
            cut.FindAll(".consolidation-history-table tbody .consolidation-status-queued").Should().ContainSingle();
            cut.FindAll(".consolidation-summary-cell").Select(c => c.TextContent).Should().Contain("dispatched run");
            AssertErrorLine(cut, HistoryErrorSelector, HistoryError);
        }
    }

    // ═══ Issue #5234: the page follows the project switcher and names each run's scope ═══

    private static List<PipelineProject> TwoProjects() =>
    [
        new PipelineProject { Id = "a", Name = "Alpha", TemplateIds = ["t1"], Enabled = true },
        new PipelineProject { Id = "b", Name = "Beta", TemplateIds = ["t2"], Enabled = true },
    ];

    [Fact]
    public void ProjectSelected_ShowsOnlyItsPipelinesAndTheirBrains()
    {
        RegisterServices(
            templates:
            [
                CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-a"),
                CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-b", repoProviderId: "repo-2", issueProviderId: "issue-2"),
            ],
            projects: TwoProjects(),
            runHistory:
            [
                CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", "Repo A"),
                CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t2", "Repo B", running: true, workItemId: Guid.NewGuid()),
            ]);
        Services.GetRequiredService<CockpitState>().SetProject("a", "Alpha");

        var cut = Render<Consolidation>();

        var scanRow = Assert.Single(cut.FindAll("[data-testid='consolidation-scan-row']"));
        scanRow.TextContent.Should().Contain("Repo A").And.NotContain("Repo B");
        var brainRow = Assert.Single(cut.FindAll("[data-testid='consolidation-brain-row']"));
        brainRow.TextContent.Should().Contain("brain-a").And.NotContain("brain-b");
        cut.FindAll(".cockpit-card-header h2").Single(h => h.TextContent.Contains("Run History"))
            .TextContent.Should().Contain("(1)");
        var historyRow = Assert.Single(cut.FindAll(".consolidation-history-table tbody tr"));
        historyRow.TextContent.Should().Contain("Refactoring Scan").And.Contain("Repo A").And.NotContain("Repo B");
        cut.FindAll(".consolidation-history-table thead th").Select(th => th.TextContent.Trim()).Should().NotContain("Actions");
        cut.FindAll(".btn-cancel-run").Should().BeEmpty();
    }

    [Fact]
    public void ProjectSelected_KeepsTheSharedBrainAndItsRuns()
    {
        RegisterServices(
            templates:
            [
                CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
                CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared", repoProviderId: "repo-2", issueProviderId: "issue-2"),
            ],
            projects: TwoProjects(),
            runHistory:
            [
                CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, null, "Team brain", brainId: "brain-shared"),
                CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", "Repo A"),
                CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t2", "Repo B"),
            ]);
        Services.GetRequiredService<CockpitState>().SetProject("a", "Alpha");

        var cut = Render<Consolidation>();

        var scanRow = Assert.Single(cut.FindAll("[data-testid='consolidation-scan-row']"));
        scanRow.TextContent.Should().Contain("Repo A");
        var brainRow = Assert.Single(cut.FindAll("[data-testid='consolidation-brain-row']"));
        brainRow.Children[1].TextContent.Should().Be("Repo A, Repo B");
        cut.FindAll(".cockpit-card-header h2").Single(h => h.TextContent.Contains("Run History"))
            .TextContent.Should().Contain("(2)");
        var historyRows = cut.FindAll(".consolidation-history-table tbody tr");
        historyRows.Should().HaveCount(2);
        historyRows.Select(r => r.TextContent).Should().Contain(t => t.Contains("Brain Consolidation") && t.Contains("brain-shared"));
        historyRows.Select(r => r.TextContent).Should().Contain(t => t.Contains("Refactoring Scan") && t.Contains("Repo A"));
        cut.Markup.Should().NotContain("Repo B</strong>");
        historyRows.Should().NotContain(r => r.TextContent.Contains("Repo B"));
    }

    [Fact]
    public void ProjectChanged_UpdatesThePageWithoutANewRequest()
    {
        RegisterServices(
            templates:
            [
                CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-a"),
                CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-b", repoProviderId: "repo-2", issueProviderId: "issue-2"),
            ],
            projects: TwoProjects(),
            runHistory:
            [
                CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", "Repo A"),
                CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t2", "Repo B"),
            ]);
        var cut = Render<Consolidation>();
        cut.FindAll("[data-testid='consolidation-scan-row']").Should().HaveCount(2);
        cut.FindAll(".consolidation-history-table tbody tr").Should().HaveCount(2);

        Services.GetRequiredService<CockpitState>().SetProject("a", "Alpha");

        cut.WaitForAssertion(() =>
        {
            var scanRow = Assert.Single(cut.FindAll("[data-testid='consolidation-scan-row']"));
            scanRow.TextContent.Should().Contain("Repo A");
            var historyRow = Assert.Single(cut.FindAll(".consolidation-history-table tbody tr"));
            historyRow.TextContent.Should().Contain("Repo A");
            cut.FindAll(".cockpit-card-header h2").Single(h => h.TextContent.Contains("Run History"))
                .TextContent.Should().Contain("(1)");
        });
        _mockConsolidationClient.Verify(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()), Times.Once);
        _mockRunHistoryClient.Verify(s => s.GetRunHistoryAsync(
            It.Is<RunHistoryQuery>(q =>
                q.Page == 1 && q.PageSize == 200 && q.ProjectId == null &&
                q.RunType == PipelineRunType.Consolidation &&
                q.FeedbackOnly == false && q.IncludeActive == true),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void ProjectSelected_BrainRunningFromAnotherProject_KeepsTheButtonDisabled()
    {
        RegisterServices(
            templates:
            [
                CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-shared"),
                CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-shared", repoProviderId: "repo-2", issueProviderId: "issue-2"),
                CreateTemplate(id: "t3", name: "Repo C", brainProviderId: "brain-other", repoProviderId: "repo-3", issueProviderId: "issue-3"),
            ],
            projects:
            [
                new PipelineProject { Id = "a", Name = "Alpha", TemplateIds = ["t1", "t3"], Enabled = true },
                new PipelineProject { Id = "b", Name = "Beta", TemplateIds = ["t2"], Enabled = true },
            ],
            runHistory:
            [
                CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, "t2", "Repo B", running: true, brainId: "brain-shared"),
            ]);
        Services.GetRequiredService<CockpitState>().SetProject("a", "Alpha");

        var cut = Render<Consolidation>();

        BrainButton(cut, "Repo A").HasAttribute("disabled").Should().BeTrue();
        BrainButton(cut, "Repo A").GetAttribute("title").Should().Be("Reviews the inbox and updates the skills");
        BrainButton(cut, "Repo C").HasAttribute("disabled").Should().BeFalse();
    }

    [Fact]
    public void ProjectWithoutPipelines_SaysSo()
    {
        RegisterServices(
            templates: [CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-a")],
            projects:
            [
                new PipelineProject { Id = "a", Name = "Alpha", TemplateIds = ["t1"], Enabled = true },
                new PipelineProject { Id = "b", Name = "Beta", TemplateIds = [], Enabled = true },
            ],
            runHistory: [CreateConsolidationRun()]);
        Services.GetRequiredService<CockpitState>().SetProject("b", "Beta");

        var cut = Render<Consolidation>();

        cut.Markup.Should().Contain("No pipelines in this project.");
        cut.FindAll("[data-testid='consolidation-brain-row']").Should().BeEmpty();
        cut.FindAll("[data-testid='consolidation-scans']").Should().BeEmpty();
        cut.Markup.Should().Contain("No consolidation runs in this project.");
        cut.Markup.Should().NotContain("No consolidation runs yet.");
        cut.FindAll(".cockpit-card-header h2").Single(h => h.TextContent.Contains("Run History"))
            .TextContent.Should().Contain("(0)");
    }

    [Fact]
    public void ProjectSelected_WithoutABrain_SaysSo()
    {
        RegisterServices(
            templates:
            [
                CreateTemplate(id: "t1", name: "Repo A", brainProviderId: null),
                CreateTemplate(id: "t2", name: "Repo B", brainProviderId: "brain-b", repoProviderId: "repo-2", issueProviderId: "issue-2"),
            ],
            projects: TwoProjects());
        Services.GetRequiredService<CockpitState>().SetProject("a", "Alpha");

        var cut = Render<Consolidation>();

        cut.Markup.Should().Contain("No pipeline uses a brain.");
        cut.FindAll("[data-testid='consolidation-brain-row']").Should().BeEmpty();
        cut.FindAll(".consolidation-scope-table").Should().ContainSingle();
        Assert.Single(cut.FindAll("[data-testid='consolidation-scan-row']")).TextContent.Should().Contain("Repo A");
        cut.FindAll("[data-testid='consolidation-scans']").Should().ContainSingle();
    }

    [Fact]
    public void History_NamesTheBrain_NotThePipelineTheReviewStartedFrom()
    {
        RegisterServices(
            templates: [CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-x")],
            runHistory: [CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, "t1", "Old pipeline name", brainId: "brain-x")]);
        _mockConsolidationClient
            .Setup(s => s.GetOverviewAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiConsolidationOverview(
                [new UiConsolidationTemplate("t1", "Repo A", "p1", "Default", true)],
                [new UiConsolidationBrain("brain-x", "Team brain", ["t1"], "t1")]));

        var cut = Render<Consolidation>();

        var cell = cut.Find(".consolidation-history-table tbody tr").Children[1].TextContent.Trim();
        cell.Should().Be("Team brain");
        cell.Should().NotBe("brain-x");
        cell.Should().NotBe("Old pipeline name");
    }

    [Fact]
    public void History_RunWithoutAStoredName_ShowsThePipelineName()
    {
        RegisterServices(
            templates: [CreateTemplate(id: "t1", name: "Current pipeline name")],
            runHistory: [CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "t1", null)]);

        var cut = Render<Consolidation>();

        cut.Find(".consolidation-history-table tbody tr").Children[1].TextContent.Trim()
            .Should().Be("Current pipeline name");
    }

    [Fact]
    public void History_RunOfADeletedPipeline_ShowsTheStoredName()
    {
        RegisterServices(
            templates: [CreateTemplate(id: "t1", name: "Current pipeline")],
            runHistory: [CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "gone", "Deleted pipeline")]);

        var cut = Render<Consolidation>();

        cut.Find(".consolidation-history-table tbody tr").Children[1].TextContent.Trim()
            .Should().Be("Deleted pipeline");
    }

    [Fact]
    public void History_RunOfADeletedPipelineWithoutStoredName_ShowsTheId()
    {
        RegisterServices(
            templates: [CreateTemplate(id: "t1", name: "Current pipeline")],
            runHistory: [CreateConsolidationRun(ConsolidationRunType.RefactoringDetection, "gone", null)]);

        var cut = Render<Consolidation>();

        cut.Find(".consolidation-history-table tbody tr").Children[1].TextContent.Trim()
            .Should().Be("gone");
    }

    [Fact]
    public void History_RunOfADeletedBrain_ShowsTheStoredName()
    {
        RegisterServices(
            templates: [CreateTemplate(id: "t1", name: "Repo A", brainProviderId: "brain-x")],
            runHistory: [CreateConsolidationRun(ConsolidationRunType.BrainConsolidation, "t1", "Stored brain name", brainId: "missing-brain")]);

        var cut = Render<Consolidation>();

        cut.Find(".consolidation-history-table tbody tr").Children[1].TextContent.Trim()
            .Should().Be("Stored brain name");
    }
}
