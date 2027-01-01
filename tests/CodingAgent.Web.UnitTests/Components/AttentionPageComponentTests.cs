using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;
using static CodingAgent.Web.UnitTests.Components.TriageTestData;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for <see cref="Attention"/> with overlapping loads (issue #5127): an answer to a request that a
/// project switch overtook is dropped. Each test starts on "All projects" (<c>""</c>) and switches to one project.
/// </summary>
public class AttentionPageComponentTests : BunitContext
{
    private const string Project = "shop";

    private readonly Mock<IUiRunClient> _mockRuns = new();
    private readonly Mock<IUiTriageClient> _mockTriages = new();
    private readonly Mock<IUiBrowseClient> _mockBrowse = new();
    private readonly CockpitState _state = new();

    public AttentionPageComponentTests()
    {
        Services.AddTestAccess();
        Services.AddSingleton(Mock.Of<IJSRuntime>()); // RefreshBar
        _mockRuns.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryOf());
        _mockRuns.Setup(c => c.GetRunsWithClosedIssuesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _mockTriages.Setup(t => t.ListAsync(It.IsAny<TriageListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TriageListPage());
        _mockBrowse.Setup(b => b.GetBacklogAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BacklogResult([], IsTruncated: false));
        Services.AddSingleton(_mockRuns.Object);
        Services.AddSingleton(_mockTriages.Object);
        Services.AddSingleton(_mockBrowse.Object);
        Services.AddSingleton<BlockedIssuesService>();
        Services.AddSingleton(_state);
        Services.AddPipelineNames();
    }

    // ── Runs, triages, MCP problems and the badge ────────────────────────────

    /// <summary>
    /// The load for "All projects" is overtaken while it waits for its first call, the run history, or for its last
    /// one, the closed-issue check. Either way none of its lists and not its count may show.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Load_OlderAnswerArrivesLast_IsDropped(bool waitsAtTheLastCall)
    {
        // Three items for "All projects": a failed run, its MCP problem and a triage.
        var oldRun = FailedRun("11", unavailableMcpServer: "sonarqube");
        var oldTriages = new TriageListPage { Items = [ListItem(TriageStatus.NeedsReview, "Old triage")], Total = 1 };

        var history = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        var closedCheck = new TaskCompletionSource<IReadOnlyList<string>>();
        SetupHistory("", waitsAtTheLastCall ? Task.FromResult(HistoryOf(oldRun)) : history.Task);
        SetupHistory(Project, Task.FromResult(HistoryOf(FailedRun("77"))));
        if (waitsAtTheLastCall)
        {
            _mockRuns.Setup(c => c.GetRunsWithClosedIssuesAsync(
                    It.Is<IReadOnlyList<string>>(ids => ids.Contains(oldRun.RunId)), It.IsAny<CancellationToken>()))
                .Returns(closedCheck.Task);
        }

        var triagePage = oldTriages;
        _mockTriages.Setup(t => t.ListAsync(It.IsAny<TriageListQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => triagePage);

        var cut = Render<Attention>();
        triagePage = new TriageListPage(); // for the newer load
        await SwitchProjectAsync(cut);
        triagePage = oldTriages; // for the older load, when it has not asked for its triages yet

        await cut.InvokeAsync(() =>
        {
            history.TrySetResult(HistoryOf(oldRun));
            closedCheck.TrySetResult([]);
        });
        await cut.InvokeAsync(() => { }); // the older load's continuation has run

        RunRows(cut).Should().Equal("attention-row-77");
        cut.Find("[data-testid='attention-section-count-failed-runs']").TextContent.Should().Be("1");
        cut.FindAll("[data-testid='attention-section-triage']").Should().BeEmpty();
        cut.FindAll("[data-testid='attention-section-mcp']").Should().BeEmpty();
        _state.AttentionCount.Should().Be(1, "the three items of 'All projects' are not the selected project's");
        // Positive control: the older load ran up to its last call.
        _mockRuns.Verify(c => c.GetRunsWithClosedIssuesAsync(
            It.Is<IReadOnlyList<string>>(ids => ids.Contains(oldRun.RunId)), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Load_OlderAnswerArrivesFirst_KeepsLoading()
    {
        var older = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        var newer = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        SetupHistory("", older.Task);
        SetupHistory(Project, newer.Task);

        var cut = Render<Attention>();
        await SwitchProjectAsync(cut);
        await cut.InvokeAsync(() => older.SetResult(HistoryOf(FailedRun("11"), FailedRun("12"))));
        await cut.InvokeAsync(() => { }); // the older load's continuation has run

        cut.Find(".cockpit-empty").TextContent.Should().Be("Loading…");
        _state.AttentionCount.Should().Be(0);

        await cut.InvokeAsync(() => newer.SetResult(HistoryOf(FailedRun("77"))));

        RunRows(cut).Should().Equal("attention-row-77");
        _state.AttentionCount.Should().Be(1);
    }

    [Fact]
    public async Task Load_OlderFailureArrivesLast_ShowsNoError()
    {
        var older = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        SetupHistory("", older.Task);
        SetupHistory(Project, Task.FromResult(HistoryOf(FailedRun("77"))));

        var cut = Render<Attention>();
        await SwitchProjectAsync(cut);
        await cut.InvokeAsync(() => older.SetException(new HttpRequestException("boom")));
        await cut.InvokeAsync(() => { }); // the older load's continuation has run

        cut.Markup.Should().NotContain("Failed to load attention items");
        RunRows(cut).Should().Equal("attention-row-77");
    }

    // ── Plans to approve ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(PipelineRunType.EpicReview, "Epic reviewed — approve the missing parts or close the epic, see its last comment")]
    [InlineData(PipelineRunType.DecompositionAnalysis, "Plan posted — approve by adding agent:epic-approved on the issue")]
    public void PlansSection_TellsWhatToDoForTheRunType(PipelineRunType runType, string subline)
    {
        var run = new PipelineRunSummary
        {
            RunId = "run-7",
            IssueIdentifier = "7",
            IssueTitle = "Epic",
            RunType = runType,
            FinalStep = PipelineStep.Completed,
        };
        SetupHistory("", Task.FromResult(HistoryOf(run)));

        var cut = Render<Attention>();

        cut.Find("[data-testid='attention-row-7']").TextContent.Should().Contain(subline);
    }

    // ── Blocked issues ───────────────────────────────────────────────────────

    [Fact]
    public async Task BlockedIssues_OlderAnswerArrivesLast_IsDropped()
    {
        var (cut, older, newer) = await RenderWithTwoWaitingBlockedRequestsAsync();

        await cut.InvokeAsync(() => newer.SetResult(BlockedBacklogOf("77")));
        await cut.InvokeAsync(() => older.SetResult(BlockedBacklogOf("11", "12")));
        await cut.InvokeAsync(() => { }); // the older request's continuation has run

        BlockedRows(cut).Should().Equal("attention-blocked-row-77");
        cut.Find("[data-testid='attention-blocked-count']").TextContent.Should().Be("1");
    }

    [Fact]
    public async Task BlockedIssues_OlderAnswerArrivesFirst_KeepsChecking()
    {
        var (cut, older, newer) = await RenderWithTwoWaitingBlockedRequestsAsync();

        await cut.InvokeAsync(() => older.SetResult(BlockedBacklogOf("11", "12")));
        await cut.InvokeAsync(() => { }); // the older request's continuation has run

        cut.Find("[data-testid='attention-blocked-count']").TextContent.Should().Be("checking…");
        cut.Markup.Should().Contain("Checking issue dependencies…");
        BlockedRows(cut).Should().BeEmpty();

        await cut.InvokeAsync(() => newer.SetResult(BlockedBacklogOf("77")));

        BlockedRows(cut).Should().Equal("attention-blocked-row-77");
        cut.Find("[data-testid='attention-blocked-count']").TextContent.Should().Be("1");
    }

    [Fact]
    public void RunRow_NamesThePipeline()
    {
        var run = new PipelineRunSummary
        {
            RunId = "run-7",
            IssueIdentifier = "7",
            IssueTitle = "Issue 7",
            RunType = PipelineRunType.Implementation,
            FinalStep = PipelineStep.Failed,
            IssueProviderConfigId = "ip",
        };
        SetupHistory("", Task.FromResult(HistoryOf(run)));
        Services.AddPipelineNames(new UiPipelineName("t1", "alpha-api", true, "Alpha", "ip", "rp"));

        var cut = Render<Attention>();

        var row = cut.Find("[data-testid='attention-row-7']");
        var subline = row.QuerySelector("div")!.QuerySelectorAll("div").Last();
        var expectedSubline = Attention.FailedRunSubline(
            run, CodingAgent.Pipeline.Services.RunDiagnoser.Diagnose(run, [run]));
        subline.TextContent.Should().Be($"alpha-api · {expectedSubline}");
    }

    [Fact]
    public async Task Attention_LoadsPipelineNamesWithThePageCancellationToken()
    {
        CancellationToken? received = null;
        var config = new Mock<IUiConfigClient>();
        config.Setup(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct => received = ct)
            .ReturnsAsync(Array.Empty<UiPipelineName>());
        Services.AddSingleton(new PipelineNames(config.Object, NullLogger<PipelineNames>.Instance));

        var cut = Render<Attention>();

        received.Should().NotBeNull();
        received!.Value.IsCancellationRequested.Should().BeFalse();
        await DisposeComponentsAsync();
        received.Value.IsCancellationRequested.Should().BeTrue();
    }

    // ── helpers ──────────────────────────────────────────────────────────────

    /// <summary>
    /// Renders the page while the blocked-issues request for "All projects" waits, then switches to a project,
    /// whose request waits too. A test answers the two in the order it needs.
    /// </summary>
    private async Task<(IRenderedComponent<Attention> Page, TaskCompletionSource<BacklogResult> Older, TaskCompletionSource<BacklogResult> Newer)>
        RenderWithTwoWaitingBlockedRequestsAsync()
    {
        var older = new TaskCompletionSource<BacklogResult>();
        var newer = new TaskCompletionSource<BacklogResult>();
        _mockBrowse.Setup(b => b.GetBacklogAsync("", It.IsAny<CancellationToken>())).Returns(older.Task);
        _mockBrowse.Setup(b => b.GetBacklogAsync(Project, It.IsAny<CancellationToken>())).Returns(newer.Task);

        var cut = Render<Attention>();
        await SwitchProjectAsync(cut);

        _mockBrowse.Verify(b => b.GetBacklogAsync("", It.IsAny<CancellationToken>()), Times.Once);
        _mockBrowse.Verify(b => b.GetBacklogAsync(Project, It.IsAny<CancellationToken>()), Times.Once);
        return (cut, older, newer);
    }

    private Task SwitchProjectAsync(IRenderedComponent<Attention> cut) =>
        cut.InvokeAsync(() => _state.SetProject(Project, "Web shop"));

    private void SetupHistory(string projectId, Task<PagedResult<PipelineRunSummary>> answer) =>
        _mockRuns.Setup(c => c.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.ProjectId == projectId), It.IsAny<CancellationToken>()))
            .Returns(answer);

    private static IEnumerable<string?> RunRows(IRenderedComponent<Attention> cut) =>
        cut.FindAll("[data-testid^='attention-row-']").Select(r => r.GetAttribute("data-testid"));

    private static IEnumerable<string?> BlockedRows(IRenderedComponent<Attention> cut) =>
        cut.FindAll("[data-testid^='attention-blocked-row-']").Select(r => r.GetAttribute("data-testid"));

    private static PagedResult<PipelineRunSummary> HistoryOf(params PipelineRunSummary[] runs) =>
        new() { Items = runs, Page = 1, PageSize = 100, HasMore = false };

    private static PipelineRunSummary FailedRun(string issue, string? unavailableMcpServer = null) => new()
    {
        RunId = $"run-{issue}",
        IssueIdentifier = issue,
        IssueTitle = $"Issue {issue}",
        RunType = PipelineRunType.Implementation,
        FinalStep = PipelineStep.Failed,
        PhaseBreakdown = unavailableMcpServer is null ? null : new Dictionary<string, PhaseUsage>
        {
            ["codegen"] = new PhaseUsage(0, null)
            {
                UnavailableMcpServers = new Dictionary<string, string> { [unavailableMcpServer] = McpServerStatuses.Failed },
            },
        },
    };

    private static BacklogResult BlockedBacklogOf(params string[] identifiers) => new(
        identifiers.Select(id => new BacklogIssue(id, $"Issue {id}", null, IsReady: false, [99])).ToList(),
        IsTruncated: false);
}
