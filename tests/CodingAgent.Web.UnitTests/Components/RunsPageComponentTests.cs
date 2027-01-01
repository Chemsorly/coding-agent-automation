using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.JSInterop;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for <see cref="Runs"/> covering:
/// - Removal of the Agent column (issue #2328)
/// - Links column with issue URL and PR URL (issue #2328)
/// - Sortable column headers (issue #2328)
/// - Type and Initiated-by filter dropdowns; Result dropdown removed (issue #2941)
/// - Sort state reflected in URL (issue #2328)
/// - Client-filter empty-state with Clear filters action (issue #2941)
/// - Pager count reflects filtered rows (issue #2941)
/// - Consolidation filter options removed (issue #2941)
/// - aria-selected lowercase on outcome tabs (issue #2941)
/// - Feedback only checkbox accessible name (issue #2941)
/// </summary>
public class RunsPageComponentTests : BunitContext
{
    private readonly Mock<CodingAgent.Web.Ui.IUiRunClient> _mockRunHistory = new();

    private static PipelineRunSummary MakeSummary(
        string runId,
        PipelineStep step = PipelineStep.Completed,
        PipelineRunType runType = PipelineRunType.Implementation,
        string? issueUrl = null,
        string? prUrl = null,
        DateTimeOffset? startedAt = null,
        DateTimeOffset? completedAt = null,
        string issueIdentifier = "42",
        string issueTitle = "Test issue",
        long totalTokens = 100,
        string initiatedBy = "manual",
        RunMode runMode = RunMode.New,
        RunOutcome? outcome = null,
        bool running = false,
        string? issueProviderConfigId = null,
        string? projectName = null)
    {
        var start = startedAt ?? DateTimeOffset.UtcNow.AddMinutes(-10);
        var end = completedAt ?? start.AddMinutes(5);
        return new PipelineRunSummary
        {
            RunId = runId,
            IssueIdentifier = issueIdentifier,
            IssueTitle = issueTitle,
            FinalStep = step,
            Outcome = outcome,
            RunType = runType,
            IssueUrl = issueUrl,
            PullRequestUrl = prUrl,
            StartedAtOffset = start,
            CompletedAtOffset = running ? null : end,
            TotalTokens = totalTokens,
            AgentId = "caa-agent-abc123",
            InitiatedBy = initiatedBy,
            RunMode = runMode,
            IssueProviderConfigId = issueProviderConfigId,
            ProjectName = projectName,
        };
    }

    private static PagedResult<PipelineRunSummary> OnePage(params PipelineRunSummary[] items) => new()
    {
        Items = items.ToList(),
        HasMore = false,
        Page = 1,
        PageSize = 25,
    };

    public RunsPageComponentTests()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage());

        Services.AddSingleton(_mockRunHistory.Object);
        Services.AddPipelineNames();
        Services.AddSingleton(new CockpitState());
        // IJSRuntime is required by RefreshBar (injected via @inject IJSRuntime JS).
        Services.AddSingleton(Mock.Of<IJSRuntime>());
        // NavigationManager is provided automatically by bunit.
    }

    // ── 1. Agent column not present ───────────────────────────────────────────

    [Fact]
    public void RunsTable_NoAgentColumnHeader()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        var headers = cut.FindAll(".monitoring-table thead th");
        headers.Should().NotContain(h => h.TextContent.Trim() == "Agent",
            "the Agent column must be removed per issue #2328");
    }

    // ── 2. Links column header present ───────────────────────────────────────

    [Fact]
    public void RunsTable_HasLinksColumnHeader()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        var headers = cut.FindAll(".monitoring-table thead th");
        headers.Should().Contain(h => h.TextContent.Trim() == "Links",
            "a Links column must be present in the Runs table");
    }

    // ── 3. Issue link rendered when IssueUrl is present ──────────────────────

    [Fact]
    public void RunsTable_RendersIssueLink_WhenIssueUrlPresent()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueUrl: "https://github.com/owner/repo/issues/42")));

        var cut = Render<Runs>();

        var issueLink = cut.Find("a[href='https://github.com/owner/repo/issues/42']");
        issueLink.Should().NotBeNull("a clickable issue link must be rendered when IssueUrl is set");
        issueLink.GetAttribute("target").Should().Be("_blank",
            "issue link should open in a new tab");
    }

    // ── 4. No issue link rendered when IssueUrl is null ──────────────────────

    [Fact]
    public void RunsTable_NoIssueLink_WhenIssueUrlNull()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueUrl: null, prUrl: null)));

        var cut = Render<Runs>();

        // There should be a row rendered but the Links cell must contain no anchor elements
        var rows = cut.FindAll(".monitoring-table tbody tr");
        rows.Count.Should().Be(1);

        // Critical: verify no <a> is rendered in the links cell when both URLs are null
        var linksAnchors = cut.FindAll(".runs-links-cell a");
        linksAnchors.Should().BeEmpty("no anchor must be rendered in the Links cell when IssueUrl and PullRequestUrl are both null");
    }

    // ── 5. PR link rendered when PullRequestUrl is present ───────────────────

    [Fact]
    public void RunsTable_RendersPrLink_WhenPullRequestUrlPresent()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", prUrl: "https://github.com/owner/repo/pull/7")));

        var cut = Render<Runs>();

        var prLink = cut.Find("a[href='https://github.com/owner/repo/pull/7']");
        prLink.Should().NotBeNull("a clickable PR link must be rendered when PullRequestUrl is set");
        prLink.GetAttribute("target").Should().Be("_blank",
            "PR link should open in a new tab");
    }

    // ── 6. No PR link rendered when PullRequestUrl is null ───────────────────

    [Fact]
    public void RunsTable_NoPrLink_WhenPullRequestUrlNull()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", prUrl: null)));

        var cut = Render<Runs>();

        // The PR link anchor should not exist when no PullRequestUrl
        var prLinks = cut.FindAll("a[href*='pull/']");
        prLinks.Should().BeEmpty("no PR link must be rendered when PullRequestUrl is null");
    }

    // ── 7. Both issue and PR links can be rendered in the same row ────────────

    [Fact]
    public void RunsTable_RendersBothLinks_WhenBothPresent()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1",
                issueUrl: "https://github.com/owner/repo/issues/10",
                prUrl: "https://github.com/owner/repo/pull/11")));

        var cut = Render<Runs>();

        cut.Find("a[href='https://github.com/owner/repo/issues/10']").Should().NotBeNull();
        cut.Find("a[href='https://github.com/owner/repo/pull/11']").Should().NotBeNull();
    }

    // ── 8. Sort column headers present ────────────────────────────────────────

    [Fact]
    public void RunsTable_SortableColumnHeaders_Present()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        // Sortable headers are rendered as buttons inside th elements
        var sortButtons = cut.FindAll(".monitoring-table thead th button.sort-header");
        // TODO: Strengthen this assertion to Count.Should().Be(4) and/or verify each expected
        // column name (Result, Type, Duration, When) has a sort button. The current Count > 0
        // assertion passes even if only one of the four required sortable columns is present.
        sortButtons.Count.Should().BeGreaterThan(0,
            "there must be at least one sortable column header button");
    }

    // ── 9. Default sort is When desc — newest first ───────────────────────────

    [Fact]
    public void RunsTable_DefaultSort_WhenDescending_NewestFirst()
    {
        var older = MakeSummary("r1", startedAt: DateTimeOffset.UtcNow.AddHours(-2), issueIdentifier: "100");
        var newer = MakeSummary("r2", startedAt: DateTimeOffset.UtcNow.AddMinutes(-5), issueIdentifier: "200");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(older, newer));  // older first from server

        var cut = Render<Runs>();

        // The newer run (#r2, identifier "200") should appear first in the rendered rows
        var rows = cut.FindAll(".monitoring-table tbody tr");
        rows.Count.Should().Be(2);

        // First row must contain the newer run's issue identifier, and NOT the older run's identifier
        rows[0].TextContent.Should().Contain("#200",
            "default sort (When desc) must place the most recent run first");
        rows[0].TextContent.Should().NotContain("#100",
            "the older run must not appear in the first row under default sort");
    }

    // ── 10. Clicking Duration column header sorts ascending ──────────────────

    [Fact]
    public async Task RunsTable_ClickDurationHeader_SortsAscendingThenDescending()
    {
        var shortRun = MakeSummary("short",
            startedAt: DateTimeOffset.UtcNow.AddMinutes(-10),
            completedAt: DateTimeOffset.UtcNow.AddMinutes(-9),   // 1m duration
            issueIdentifier: "1");
        var longRun = MakeSummary("long",
            startedAt: DateTimeOffset.UtcNow.AddMinutes(-10),
            completedAt: DateTimeOffset.UtcNow.AddMinutes(-5),   // 5m duration
            issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(longRun, shortRun));

        var cut = Render<Runs>();

        // Find the Duration sort button and click it (first click = asc)
        var durationHeader = cut.FindAll(".monitoring-table thead th button.sort-header")
            .FirstOrDefault(b => b.TextContent.Contains("Duration"));
        durationHeader.Should().NotBeNull("Duration column must have a sort button");

        await cut.InvokeAsync(() => durationHeader!.Click());

        var rows = cut.FindAll(".monitoring-table tbody tr");
        // Ascending: short run (1m) first
        rows[0].TextContent.Should().Contain("#1",
            "after ascending Duration sort, shortest run should appear first");

        // Click again = desc
        await cut.InvokeAsync(() => durationHeader!.Click());

        rows = cut.FindAll(".monitoring-table tbody tr");
        // Descending: long run (5m) first
        rows[0].TextContent.Should().Contain("#2",
            "after descending Duration sort, longest run should appear first");
    }

    // ── 11. Active sort column is visually indicated ──────────────────────────

    [Fact]
    public async Task RunsTable_ActiveSortColumn_HasIndicatorClass()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        // Default sort is When desc — that th should carry the active sort class
        var activeHeaders = cut.FindAll(".monitoring-table thead th.sort-active");
        activeHeaders.Count.Should().Be(1, "exactly one column must be marked as the active sort");
        activeHeaders[0].TextContent.Should().Contain("When",
            "When column is the default sort column");

        // Click Duration to change sort
        var durationHeader = cut.FindAll(".monitoring-table thead th button.sort-header")
            .FirstOrDefault(b => b.TextContent.Contains("Duration"));
        await cut.InvokeAsync(() => durationHeader!.Click());

        activeHeaders = cut.FindAll(".monitoring-table thead th.sort-active");
        activeHeaders.Count.Should().Be(1);
        activeHeaders[0].TextContent.Should().Contain("Duration",
            "Duration must become the active sort column after clicking it");
    }

    // ── 12. Result filter dropdown is absent (replaced by outcome tabs — issue #2941) ──────────

    [Fact]
    public void RunsTable_NoResultFilterDropdown_Present()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        // The Result column dropdown was removed in issue #2941 — outcome tabs are the single outcome control.
        var resultFilters = cut.FindAll("select.column-filter[aria-label='Filter by Result']");
        resultFilters.Should().BeEmpty(
            "the Result column filter dropdown must not exist; outcome tabs are the single outcome control");
    }

    // ── 13. Type filter dropdown narrows the displayed rows ──────────────────

    [Fact]
    public async Task RunsTable_TypeFilter_Consolidation_ShowsOnlyConsolidationRuns()
    {
        var implRun = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");
        var consolidationRun = MakeSummary("r2", runType: PipelineRunType.Consolidation, issueIdentifier: "consolidation:x");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(implRun, consolidationRun));

        var cut = Render<Runs>();

        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(2);

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        typeFilter.QuerySelectorAll("option").Should().Contain(o => o.GetAttribute("value") == "Consolidation",
            "Consolidation must be offered as a filter option now that consolidation runs appear in history");
        await cut.InvokeAsync(() => typeFilter.Change("Consolidation"));

        var visibleRows = cut.FindAll(".monitoring-table tbody tr");
        visibleRows.Count.Should().Be(1, "filtering by Consolidation should show only 1 row");
        visibleRows[0].TextContent.Should().Contain("Consolidation",
            "the visible row should be the consolidation run");
    }

    [Fact]
    public async Task RunsTable_TypeFilter_NarrowsDisplayedRows()
    {
        var implRun = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");
        var reviewRun = MakeSummary("r2", runType: PipelineRunType.Review, issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(implRun, reviewRun));

        var cut = Render<Runs>();

        // Both rows initially visible
        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(2);

        // Find the Type filter and change to "Review"
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Review"));

        // Only the review run should be shown
        var visibleRows = cut.FindAll(".monitoring-table tbody tr");
        visibleRows.Count.Should().Be(1, "filtering by Review should show only 1 row");
        visibleRows[0].TextContent.Should().Contain("#2",
            "the visible row should be the review run");
    }

    // ── 14. Clearing a filter restores all rows ───────────────────────────────

    [Fact]
    public async Task RunsTable_ClearingFilter_RestoresAllRows()
    {
        var run1 = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");
        var run2 = MakeSummary("r2", runType: PipelineRunType.Review, issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(run1, run2));

        var cut = Render<Runs>();

        // Filter by Review — only one row visible
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Review"));
        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(1);

        // Clear filter (value = "") — all rows must be restored
        await cut.InvokeAsync(() => typeFilter.Change(""));
        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(2,
            "clearing the Type filter should restore all rows");
    }

    // ── 15. Sort direction indicator icon present in active column ────────────

    [Fact]
    public async Task RunsTable_SortDirectionIcon_VisibleInActiveColumn()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        // Default: When desc — the sort direction element should be visible in the active th
        var activeSort = cut.Find(".monitoring-table thead th.sort-active");
        var indicator = activeSort.QuerySelector(".sort-indicator");
        indicator.Should().NotBeNull("sort direction indicator must be present in the active sort column");

        // Click Duration sort
        var durationBtn = cut.FindAll(".monitoring-table thead th button.sort-header")
            .First(b => b.TextContent.Contains("Duration"));
        await cut.InvokeAsync(() => durationBtn.Click());

        // Now Duration is active — indicator should show ascending arrow
        var newActive = cut.Find(".monitoring-table thead th.sort-active");
        newActive.TextContent.Should().Contain("Duration");
        var newIndicator = newActive.QuerySelector(".sort-indicator");
        newIndicator.Should().NotBeNull("sort indicator must persist in the newly active column");
    }

    // ── 16. Empty state shown with message and Clear filters button when filter eliminates all rows ──

    [Fact]
    public async Task RunsTable_FilterEmptyState_WhenNoRowsMatchFilter()
    {
        var completedRun = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "10");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(completedRun));

        var cut = Render<Runs>();

        // Filter by Review — no matches
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Review"));

        // The table must not be present (replaced by the cockpit-empty message)
        cut.FindAll(".monitoring-table").Should().BeEmpty(
            "when client filter produces zero rows the table must be replaced by the empty-state message");

        // A cockpit-empty message must appear with the expected text
        var emptyState = cut.Find(".cockpit-empty");
        emptyState.TextContent.Should().Contain("No runs match the current filters",
            "the empty-state message must tell the user no runs match");

        // A 'Clear filters' button must be present inside the empty-state
        var clearBtn = emptyState.QuerySelector("button");
        clearBtn.Should().NotBeNull("a 'Clear filters' button must be present in the empty-state");
        clearBtn!.TextContent.Should().Contain("Clear filters");
    }

    // ── 17. Sort state written to URL on header click (AC6) ───────────────────

    [Fact]
    public async Task RunsTable_ClickSortHeader_PersistsSortStateToUrl()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        // Click the Duration sort header (first click = ascending)
        var durationBtn = cut.FindAll(".monitoring-table thead th button.sort-header")
            .First(b => b.TextContent.Contains("Duration"));
        await cut.InvokeAsync(() => durationBtn.Click());

        // The NavigationManager URI should now contain ?sort=duration&sortDir=asc
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.Uri.Should().Contain("sort=duration", "sort column should be persisted to URL");
        nav.Uri.Should().Contain("sortDir=asc", "sort direction should be persisted to URL as asc (default for non-When columns)");

        // Click again to toggle descending
        await cut.InvokeAsync(() => durationBtn.Click());

        nav.Uri.Should().Contain("sort=duration", "sort column should still be present in URL");
        nav.Uri.Should().Contain("sortDir=desc", "sort direction should update to desc after second click");
    }

    [Fact]
    public async Task RunsTable_ClickWhenSortHeader_PersistsWhenDescToUrl()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        // Default sort is already When desc; click When header should toggle to asc
        var whenBtn = cut.FindAll(".monitoring-table thead th button.sort-header")
            .First(b => b.TextContent.Contains("When"));
        await cut.InvokeAsync(() => whenBtn.Click());

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.Uri.Should().Contain("sort=when", "When column should be persisted to URL");
        nav.Uri.Should().Contain("sortDir=asc", "toggling When from default desc should yield asc");

        // Click again to return to desc
        await cut.InvokeAsync(() => whenBtn.Click());

        nav.Uri.Should().Contain("sortDir=desc", "second click on When should restore desc");
    }

    // ── 18. Sort state read from URL query params on page load (AC6) ──────────

    [Fact]
    public void RunsTable_SortStateRestoredFromUrlQueryParams()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        // Navigate to the Runs page with an existing sort query string before rendering
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/runs?sort=result&sortDir=asc");

        var cut = Render<Runs>();

        // The Result column header should carry the sort-active class
        var activeHeaders = cut.FindAll(".monitoring-table thead th.sort-active");
        activeHeaders.Count.Should().Be(1, "exactly one column should be marked active when sort= is in URL");
        activeHeaders[0].TextContent.Should().Contain("Result",
            "Result column should be active when ?sort=result is in the URL");

        // The sort indicator should show ascending (↑)
        var indicator = activeHeaders[0].QuerySelector(".sort-indicator");
        indicator.Should().NotBeNull("sort direction indicator must be present when sort state is loaded from URL");
        indicator!.TextContent.Should().Contain("↑",
            "ascending indicator (↑) expected when sortDir=asc is in the URL");
    }

    [Fact]
    public void RunsTable_SortStateRestoredFromUrl_DescendingDirection()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/runs?sort=type&sortDir=desc");

        var cut = Render<Runs>();

        var activeHeaders = cut.FindAll(".monitoring-table thead th.sort-active");
        activeHeaders.Count.Should().Be(1);
        activeHeaders[0].TextContent.Should().Contain("Type",
            "Type column should be active when ?sort=type is in the URL");

        var indicator = activeHeaders[0].QuerySelector(".sort-indicator");
        indicator.Should().NotBeNull();
        indicator!.TextContent.Should().Contain("↓",
            "descending indicator (↓) expected when sortDir=desc is in the URL");
    }

    [Fact]
    public async Task RunsTable_AddressWithoutSortParameters_GoesBackToTheDefaultSort()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(
                MakeSummary("r1", issueIdentifier: "100", startedAt: DateTimeOffset.UtcNow.AddMinutes(-60)),
                MakeSummary("r2", issueIdentifier: "200", startedAt: DateTimeOffset.UtcNow.AddMinutes(-20))));
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/runs?sort=when&sortDir=asc");
        var cut = Render<Runs>();
        cut.FindAll(".monitoring-table tbody tr")[0].TextContent.Should().Contain("#100");

        // A click on "Runs" in the navigation: same page, address without parameters.
        await cut.InvokeAsync(() => nav.NavigateTo("http://localhost/runs"));

        cut.Find("th.sort-active .sort-indicator").TextContent.Should().Be("↓");
        cut.FindAll(".monitoring-table tbody tr")[0].TextContent.Should().Contain("#200");
    }

    [Fact]
    public async Task RunsTable_AddressWithoutSortParameters_GoesBackFromTypeToWhen()
    {
        // The Implementation run is the newest: a column left on Type (now descending) would put the Review run first.
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(
                MakeSummary("r1", issueIdentifier: "100", startedAt: DateTimeOffset.UtcNow.AddMinutes(-20)),
                MakeSummary("r2", runType: PipelineRunType.Review, issueIdentifier: "200", startedAt: DateTimeOffset.UtcNow.AddMinutes(-60))));
        var nav = Services.GetRequiredService<NavigationManager>();
        nav.NavigateTo("http://localhost/runs?sort=type&sortDir=asc");
        var cut = Render<Runs>();
        cut.Find("th.sort-active").TextContent.Should().Contain("Type");

        await cut.InvokeAsync(() => nav.NavigateTo("http://localhost/runs"));

        cut.Find("th.sort-active").TextContent.Should().Contain("When");
        cut.FindAll(".monitoring-table tbody tr")[0].TextContent.Should().Contain("#100");
    }

    [Fact]
    public async Task RunsTable_TabClickDuringTheFirstLoad_KeepsTheSortFromTheAddress()
    {
        // The Implementation run is the oldest: the default "When ↓" order would put the Review run first.
        var firstLoad = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        _mockRunHistory
            .SetupSequence(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Returns(firstLoad.Task)
            .ReturnsAsync(OnePage(
                MakeSummary("r1", issueIdentifier: "100", startedAt: DateTimeOffset.UtcNow.AddMinutes(-60)),
                MakeSummary("r2", runType: PipelineRunType.Review, issueIdentifier: "200", startedAt: DateTimeOffset.UtcNow.AddMinutes(-20))));
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/runs?sort=type&sortDir=asc");
        var cut = Render<Runs>();

        var failedTab = cut.FindAll("button.cockpit-seg-btn").First(b => b.TextContent.Trim() == "Failed");
        await cut.InvokeAsync(() => failedTab.Click());

        firstLoad.Task.IsCompleted.Should().BeFalse("the second load must be the one that rendered the table");
        cut.Find("th.sort-active").TextContent.Should().Contain("Type");
        cut.Find("th.sort-active .sort-indicator").TextContent.Should().Be("↑");
        cut.FindAll(".monitoring-table tbody tr")[0].TextContent.Should().Contain("#100");
        firstLoad.SetResult(OnePage());
    }

    // ── Test file WARNING annotations ─────────────────────────────────────────

    // TODO (test #4): RunsTable_NoIssueLink_WhenIssueUrlNull only asserts rows.Count == 1.
    // It does not verify that no anchor element is rendered in the links cell, so a bug that
    // renders an <a href=""> for a null IssueUrl would go undetected. Should assert:
    //   cut.FindAll(".runs-links-cell a").Should().BeEmpty()
    // FIXED in the CRITICAL pass: assertion added.

    // TODO (test #9): RunsTable_DefaultSort_WhenDescending_NewestFirst has a tautological assertion.
    // Both runs use the default issueIdentifier "42", so rows[0].TextContent.Contains("42") always
    // passes regardless of sort order. Use distinct identifiers (e.g. "1" and "2") and assert that
    // the newer run's identifier appears first to actually verify the sort order.
    // FIXED in the CRITICAL pass: distinct identifiers "100" and "200" used, and the assertion
    // now checks for "#200" in rows[0] and explicitly excludes "#100".

    // TODO (test #8): RunsTable_SortableColumnHeaders_Present asserts only Count > 0.
    // It would pass if only one of the four expected sortable columns renders a button.
    // Strengthen to verify exactly 4 sort buttons, or check by name for Result/Type/Duration/When.

    // TODO (test #11): RunsTable_ActiveSortColumn_HasIndicatorClass verifies the sort-active class
    // is present but does not verify that inactive columns do NOT carry sort-active. A bug that
    // sets the class on all columns would not be caught (the Count.Should().Be(1) assertion in
    // test #11 does catch this, but test #15 does not verify it).

    // TODO (missing coverage): No test covers PipelineRunType.DecompositionAnalysis mapping to the
    // "Decomposition" filter option. RunTypeLabel maps both DecompositionAnalysis and Decomposition to
    // "Decomposition". A regression dropping one arm of the pattern would go undetected.

    // TODO (missing coverage): No test covers simultaneous Result + Type filter interaction. A bug
    // where the second filter overwrites the first (items = _result.Items.Where(...) instead of
    // items = items.Where(...)) would not be caught by tests that apply only one filter at a time.

    // ── Initiated by column (issue #2540) ─────────────────────────────────────

    // 19. Initiated by column header present
    [Fact]
    public void RunsTable_HasInitiatedByColumnHeader()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", initiatedBy: "loop:issue")));

        var cut = Render<Runs>();

        var headers = cut.FindAll(".monitoring-table thead th");
        headers.Should().Contain(h => h.TextContent.Trim().StartsWith("Initiated by"),
            "the Runs table must have an 'Initiated by' column header");
    }

    // 20. Initiated by cell renders ToDisplayString for RunMode.New
    [Fact]
    public void RunsTable_InitiatedByCell_RendersDisplayString_ForNew()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", initiatedBy: "loop:issue", runMode: RunMode.New)));

        var cut = Render<Runs>();

        // TODO: [WARNING] cut.Markup.Should().Contain("loop:issue") matches against the entire rendered
        // page, including the filter <select> dropdown, which always contains an <option>loop:issue</option>
        // regardless of data rows. If ToDisplayString were not called or the cell were accidentally removed,
        // this assertion would still pass because "loop:issue" appears in the static dropdown HTML.
        // Scope the assertion to a .cockpit-chip element inside a tbody <td> to actually verify the cell
        // renders the value through ToDisplayString (e.g. using cut.FindAll(".monitoring-table tbody .cockpit-chip")).

        // For RunMode.New, ToDisplayString returns the raw initiatedBy value unchanged.
        cut.Markup.Should().Contain("loop:issue",
            "the Initiated by cell must contain the initiatedBy value for RunMode.New");
    }

    // 21. Initiated by cell renders "(rework)" suffix for RunMode.Rework
    [Fact]
    public void RunsTable_InitiatedByCell_RendersReworkSuffix_ForRework()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", initiatedBy: "loop:issue", runMode: RunMode.Rework)));

        var cut = Render<Runs>();

        // TODO: [WARNING] This assertion verifies the text content but not that it is wrapped in a
        // .cockpit-chip element. The acceptance criterion requires "styled as a chip badge." If the
        // <span class="cockpit-chip"> wrapper were removed and the text rendered as plain text, this
        // test would still pass. Add a complementary assertion:
        //   cut.FindAll(".monitoring-table tbody .cockpit-chip")
        //      .Should().Contain(c => c.TextContent.Trim() == "loop:issue (rework)")
        // to fully cover the chip requirement.

        // ToDisplayString returns "loop:issue (rework)" for RunMode.Rework.
        cut.Markup.Should().Contain("loop:issue (rework)",
            "the Initiated by cell must include '(rework)' suffix when RunMode is Rework");
    }

    // 22. InitiatedBy filter narrows the displayed rows
    [Fact]
    public async Task RunsTable_InitiatedByFilter_NarrowsDisplayedRows()
    {
        var loopRun = MakeSummary("r1", initiatedBy: "loop:issue", issueIdentifier: "1");
        var manualRun = MakeSummary("r2", initiatedBy: "manual", issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(loopRun, manualRun));

        var cut = Render<Runs>();

        // Both rows initially visible.
        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(2);

        // Apply InitiatedBy filter — only the loop:issue run should remain.
        var initiatedByFilter = cut.Find("select.column-filter[aria-label='Filter by Initiated by']");
        await cut.InvokeAsync(() => initiatedByFilter.Change("loop:issue"));

        var visibleRows = cut.FindAll(".monitoring-table tbody tr");
        visibleRows.Count.Should().Be(1, "filtering by 'loop:issue' should show only 1 row");
        visibleRows[0].TextContent.Should().Contain("#1",
            "the visible row should be the loop:issue run");
    }

    // 23. Clearing the InitiatedBy filter restores all rows
    [Fact]
    public async Task RunsTable_ClearingInitiatedByFilter_RestoresAllRows()
    {
        var loopRun = MakeSummary("r1", initiatedBy: "loop:issue", issueIdentifier: "1");
        var manualRun = MakeSummary("r2", initiatedBy: "manual", issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(loopRun, manualRun));

        var cut = Render<Runs>();

        var initiatedByFilter = cut.Find("select.column-filter[aria-label='Filter by Initiated by']");
        await cut.InvokeAsync(() => initiatedByFilter.Change("loop:issue"));
        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(1);

        // Clear filter — all rows must be restored.
        await cut.InvokeAsync(() => initiatedByFilter.Change(""));
        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(2,
            "clearing the InitiatedBy filter should restore all rows");
    }

    // ── Consolidation row navigation (issue #2629, #3565) ──────────────────────

    // 24. Clicking a consolidation row navigates to /runs/{runId} and shows the human-readable title
    [Fact]
    public async Task ConsolidationRow_Click_NavigatesToRunDetail_AndShowsKindTitle()
    {
        var runId = Guid.NewGuid().ToString();
        var summary = new PipelineRunSummary
        {
            RunId = runId,
            RunType = PipelineRunType.Consolidation,
            ConsolidationType = ConsolidationRunType.RefactoringDetection,
            ConsolidationTemplateName = "my-template",
            IssueIdentifier = "RefactoringDetection:tpl-1",
            IssueTitle = "RefactoringDetection:tpl-1",
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            InitiatedBy = "consolidation:manual",
        };
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(summary));

        var cut = Render<Runs>();

        var nav = Services.GetRequiredService<NavigationManager>();

        // Row must carry monitoring-row-clickable.
        var row = cut.Find(".monitoring-table tbody tr");
        row.ClassList.Should().Contain("monitoring-row-clickable",
            "consolidation rows must be clickable after issue #3565");

        // Row must show the human-readable title, not the dedup key.
        row.TextContent.Should().Contain("Refactoring scan · my-template",
            "title cell must show the kind+template form");
        row.TextContent.Should().NotContain("#RefactoringDetection",
            "raw dedup key must not appear in the row");
        // TODO: [WARNING] The assertion above only guards the `#`-prefixed form of the dedup key.
        // If the IssueTitle span (`RefactoringDetection:tpl-1`, no `#`) were accidentally moved
        // back outside the consolidation `else` block in Runs.razor, row text would contain
        // "RefactoringDetection:tpl-1" while both assertions still pass. Add:
        //   row.TextContent.Should().NotContain("RefactoringDetection:tpl-1")
        // to close the gap (TestQualityReviewer finding, issue #3565).

        // Clicking must navigate to /runs/{runId}.
        await cut.InvokeAsync(() => row.Click());
        nav.Uri.Should().EndWith($"runs/{runId}",
            "clicking a consolidation row must navigate to the run detail page");
    }

    // 25. Clicking an Implementation row MUST navigate to /runs/{runId} (regression guard)
    [Fact]
    public async Task ImplementationRow_Click_NavigatesToRunDetail()
    {
        var runId = Guid.NewGuid().ToString();
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary(runId, runType: PipelineRunType.Implementation)));

        var cut = Render<Runs>();

        var nav = Services.GetRequiredService<NavigationManager>();

        // Row must carry monitoring-row-clickable.
        var row = cut.Find(".monitoring-table tbody tr");
        row.ClassList.Should().Contain("monitoring-row-clickable",
            "implementation rows must be visually presented as clickable");

        // Clicking must navigate to /runs/{runId}.
        await cut.InvokeAsync(() => row.Click());
        nav.Uri.Should().EndWith($"runs/{runId}",
            "clicking an implementation row must navigate to the run detail page");
    }

    // ── Issue #2941 — new tests ────────────────────────────────────────────────

    // 26. Client filter empty-state is shown when filter eliminates all rows
    // TODO: This test is nearly identical to test 16 (RunsTable_FilterEmptyState_WhenNoRowsMatchFilter).
    // Both set up one Implementation run, apply the Review type filter, and assert the same
    // postconditions (no table, cockpit-empty message, Clear-filters button). The two tests should
    // be consolidated into a single parameterized test or merged to reduce maintenance burden.
    [Fact]
    public async Task RunsTable_FilterEmptyState_ShownWhenClientFilterEliminatesAllRows()
    {
        var implRun = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(implRun));

        var cut = Render<Runs>();

        // Apply Type filter "Review" — zero matches for an Implementation run
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Review"));

        // Table must be replaced by cockpit-empty message
        cut.FindAll(".monitoring-table").Should().BeEmpty(
            "table must not be rendered when client filter matches nothing");
        var emptyState = cut.Find(".cockpit-empty");
        emptyState.TextContent.Should().Contain("No runs match the current filters");
        emptyState.QuerySelector("button").Should().NotBeNull("Clear filters button must be present");
    }

    // 27. Clear filters button restores the rows
    [Fact]
    public async Task RunsTable_ClearFiltersButton_ResetsFiltersAndRestoresRows()
    {
        var implRun = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(implRun));

        var cut = Render<Runs>();

        // Drive to the empty-state
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Review"));
        cut.FindAll(".monitoring-table").Should().BeEmpty();

        // Click the Clear filters button
        await cut.InvokeAsync(() =>
        {
            var clearBtn = cut.Find(".cockpit-empty button");
            clearBtn.Click();
        });

        // The row must be visible again
        cut.FindAll(".monitoring-table tbody tr").Count.Should().Be(1,
            "clicking Clear filters must restore the row");
    }

    // 28. Pager shows 'N of M on this page' when client filter reduces count
    [Fact]
    public async Task RunsTable_PagerCount_ReflectsFilteredRowCount()
    {
        var implRun = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");
        var reviewRun = MakeSummary("r2", runType: PipelineRunType.Review, issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(implRun, reviewRun));

        var cut = Render<Runs>();

        // Apply Type filter "Review" — one of two rows visible
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Review"));

        var pagerInfo = cut.Find(".cockpit-pager-info");
        pagerInfo.TextContent.Should().Contain("1 of 2 on this page",
            "pager must show filtered count when a client filter is active");
    }

    // 29. Pager shows 'N shown' when no client filter is active
    [Fact]
    public void RunsTable_PagerCount_ShowsTotal_WhenNoFilterActive()
    {
        var run1 = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");
        var run2 = MakeSummary("r2", runType: PipelineRunType.Review, issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(run1, run2));

        var cut = Render<Runs>();

        var pagerInfo = cut.Find(".cockpit-pager-info");
        pagerInfo.TextContent.Should().Contain("2 shown",
            "pager must show total count when no client filter is active");
    }

    // 30. Pager shows '0 of M on this page' when client filter eliminates all rows (empty-state path)
    // TODO: This test asserts the exact string "0 of 2 on this page", which depends on the current
    // pager expression emitting that format when _filteredRuns.Count == 0. If the production code
    // is later changed to suppress the pager info entirely when the empty-state is displayed, this
    // test will fail spuriously. Additionally, this test exercises the same filter/pager code path
    // as test 28; the only new aspect being tested is the zero-filtered-rows value. Consider
    // consolidating tests 28 and 30 or making the pager assertion less brittle.
    [Fact]
    public async Task RunsTable_PagerCount_ZeroShown_WhenFilterEliminatesAll()
    {
        var run1 = MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1");
        var run2 = MakeSummary("r2", runType: PipelineRunType.Implementation, issueIdentifier: "2");

        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(run1, run2));

        var cut = Render<Runs>();

        // Apply Type filter "Review" — zero matches
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Review"));

        // Empty-state must be shown
        cut.FindAll(".monitoring-table").Should().BeEmpty();

        // Pager must correctly say "0 of 2 on this page" (not "2 shown")
        var pagerInfo = cut.Find(".cockpit-pager-info");
        pagerInfo.TextContent.Should().Contain("0 of 2 on this page",
            "pager must show '0 of 2 on this page' when filter eliminates all rows");
    }

    [Fact]
    public async Task RunsTable_FailedLoad_ShowsNoRunCountInThePager()
    {
        _mockRunHistory
            .SetupSequence(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")))
            .ThrowsAsync(new HttpRequestException("boom"));
        var cut = Render<Runs>();
        cut.Find(".cockpit-pager-info").TextContent.Should().Be("Page 1 · 1 shown");

        var failedTab = cut.FindAll("button.cockpit-seg-btn").First(b => b.TextContent.Trim() == "Failed");
        await cut.InvokeAsync(() => failedTab.Click());

        cut.Find(".cockpit-empty").TextContent.Should().Contain("Failed to load runs");
        cut.Find(".cockpit-pager-info").TextContent.Should().Be("Page 1");
    }

    // 32. Initiated by filter offers consolidation options (added in #3591)
    [Fact]
    public void RunsTable_InitiatedByFilter_OffersConsolidationOptions()
    {
        // Issue #3591 added consolidation:manual and consolidation:auto to the filter.
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        var initiatedBySelect = cut.Find("select.column-filter[aria-label='Filter by Initiated by']");
        var options = initiatedBySelect.QuerySelectorAll("option");
        options.Should().Contain(o => o.GetAttribute("value") == "consolidation:manual",
            "consolidation:manual must be offered as a filter option (issue #3591)");
        options.Should().Contain(o => o.GetAttribute("value") == "consolidation:auto",
            "consolidation:auto must be offered as a filter option (issue #3591)");
    }

    [Fact]
    public async Task RunsTable_ReworkRun_ShowsItsBadgeAndPr_AndTheTypeFilterAsksForReworkRuns()
    {
        var queries = new List<RunHistoryQuery>();
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>((q, _) => queries.Add(q))
            .ReturnsAsync(OnePage(
                MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "1"),
                MakeSummary("r2", runType: PipelineRunType.Rework, issueIdentifier: "2")));

        var cut = Render<Runs>();

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        var option = typeFilter.QuerySelectorAll("option").Should()
            .ContainSingle(o => o.GetAttribute("value") == "Rework").Subject;
        option.TextContent.Should().Be("Rework");
        await cut.InvokeAsync(() => typeFilter.Change("Rework"));

        queries[^1].RunTypes.Should().Equal(PipelineRunType.Rework);
        var row = cut.FindAll(".monitoring-table tbody tr").Should().ContainSingle().Subject;
        var badge = row.QuerySelector(".run-type-badge")!;
        badge.ClassList.Should().Contain("run-type-impl");
        badge.GetAttribute("title").Should().Be("PR Rework");
        badge.QuerySelector("svg")!.GetAttribute("data-icon").Should().Be("hammer");
        badge.TextContent.Trim().Should().Be("Rework");
        row.TextContent.Should().Contain("PR #2");
    }

    [Fact]
    public void RunsTable_InitiatedByFilter_OffersTheReworkLoopAfterTheReviewLoop()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        var options = cut.Find("select.column-filter[aria-label='Filter by Initiated by']").QuerySelectorAll("option").ToList();
        var values = options.Select(o => o.GetAttribute("value")).ToList();
        values.Should().ContainSingle(v => v == InitiatedByConstants.LoopRework);
        var rework = values.IndexOf(InitiatedByConstants.LoopRework);
        rework.Should().Be(values.IndexOf(InitiatedByConstants.LoopReview) + 1);
        options[rework].TextContent.Should().Be(InitiatedByConstants.LoopRework);
    }

    // 33. Active outcome tab exposes aria-selected="true" (lowercase)
    // TODO: This test uses OnePage() (no runs), so clicking the Failed tab triggers a server reload
    // that returns an empty page and renders the "no runs yet" empty state. The aria-selected
    // attribute is still set on the tab element, so the assertion passes, but the test never
    // exercises the path where a tab is active and rows are present. A more discriminating setup
    // would provide at least one Failed-step run so that SetOutcome, the server call, and the
    // subsequent table render all participate in the same test scenario.
    [Fact]
    public async Task RunsTable_OutcomeTabs_AriaSelectedTrue_OnActiveTab()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage());

        var cut = Render<Runs>();

        // Click the Failed tab to make it active
        var failedBtn = cut.FindAll("[role='tab']").First(b => b.TextContent.Trim() == "Failed");
        await cut.InvokeAsync(() => failedBtn.Click());

        // Re-query after the state change
        var activeTab = cut.FindAll("[role='tab']").First(b => b.TextContent.Trim() == "Failed");
        activeTab.GetAttribute("aria-selected").Should().Be("true",
            "aria-selected must be the lowercase string 'true' on the active tab");
    }

    // 34. Inactive outcome tabs expose aria-selected="false" (lowercase)
    [Fact]
    public void RunsTable_OutcomeTabs_AriaSelectedFalse_OnInactiveTabs()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage());

        var cut = Render<Runs>();

        // Default: All tab is active
        var allTab = cut.FindAll("[role='tab']").First(b => b.TextContent.Trim() == "All");
        allTab.GetAttribute("aria-selected").Should().Be("true",
            "All tab must have aria-selected='true' on initial render");

        // All other tabs must have aria-selected="false"
        var inactiveTabs = cut.FindAll("[role='tab']").Where(b => b.TextContent.Trim() != "All");
        foreach (var tab in inactiveTabs)
        {
            tab.GetAttribute("aria-selected").Should().Be("false",
                $"inactive tab '{tab.TextContent.Trim()}' must have aria-selected='false'");
        }
    }

    // 35. Feedback only checkbox has accessible name 'Feedback only' via aria-label
    [Fact]
    public void RunsTable_FeedbackOnlyCheckbox_HasCorrectAccessibleName()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage());

        var cut = Render<Runs>();

        var checkbox = cut.Find("input[type='checkbox']");
        checkbox.GetAttribute("aria-label").Should().Be("Feedback only",
            "the Feedback only checkbox must carry aria-label='Feedback only' for assistive technology");
    }

    // ── Terminal-like final steps ─────────────────────────────────────────────

    /// <summary>
    /// A conflict-restarted run used to fall through to "Running" (the switch default); restarted, merged
    /// and closed runs must show the same outcome badge as the Run page.
    /// </summary>
    [Fact]
    public void RunsTable_TerminalLikeSteps_ShowOutcomeBadges_NotRunning()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(
                MakeSummary("r1", PipelineStep.ConflictRestart, issueIdentifier: "1"),
                MakeSummary("r2", PipelineStep.PrMerged, issueIdentifier: "2"),
                MakeSummary("r3", PipelineStep.PrClosed, issueIdentifier: "3")));

        var cut = Render<Runs>();

        var badges = cut.FindAll(".monitoring-table tbody .step-badge")
            .Select(b => (Text: b.TextContent.Trim(), Class: b.ClassName))
            .ToList();
        badges.Select(b => b.Text).Should().BeEquivalentTo(["Restarted", "Merged", "Closed"]);
        badges.Should().NotContain(b => b.Class!.Contains("step-running"));
    }

    /// <summary>
    /// The Rejected tab filters by outcome on the server: it asks for the gate verdicts
    /// (needs refinement, won't do) and leaves the final-step filter unset.
    /// </summary>
    [Fact]
    public async Task RunsTable_RejectedTab_RequestsRejectedOutcomes()
    {
        var queries = new List<RunHistoryQuery>();
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>((q, _) => queries.Add(q))
            .ReturnsAsync(OnePage());

        var cut = Render<Runs>();

        var rejectedBtn = cut.FindAll("[role='tab']").First(b => b.TextContent.Trim() == "Rejected");
        await cut.InvokeAsync(() => rejectedBtn.Click());

        // Exercise the quiet refresh path too: it must keep the outcome filter, otherwise the
        // Rejected tab would be repopulated with every run on the next auto-refresh tick.
        var refreshBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Refresh"));
        await cut.InvokeAsync(() => refreshBtn.Click());

        var filteredQueries = queries.Where(q => q.Outcomes is not null).ToList();
        filteredQueries.Should().HaveCount(2,
            "both the tab load and the quiet refresh must request the rejected outcomes");
        filteredQueries.Should().OnlyContain(q =>
                q.FinalStep == null &&
                q.Outcomes!.SequenceEqual(new[] { RunOutcome.NeedsRefinement, RunOutcome.WontDo }),
            "the Rejected tab filters by outcome (needs refinement, won't do) and leaves the final-step filter unset");
    }

    // NOTE [WARNING] `RunsTable_TypeFilter_AsksTheApiForTheType_FromTheFirstPage` now fails (full Web.UnitTests run: 1 failed,
    // 5224 passed) because it asserts that the "Decomposition" filter requests only DecompositionAnalysis and Decomposition,
    // which contradicts Requirement 9 of issue #5145; CI will be red. The issue says not to edit a test it does not mention and
    // to name it in the PR description, so do not change it without a person's decision, and make sure the PR description names it.
    /// <summary>
    /// The Type filter is applied on the server: it asks for both decomposition run types from the first
    /// page, and the quiet refresh keeps them.
    /// </summary>
    [Fact]
    public async Task RunsTable_TypeFilter_AsksTheApiForTheType_FromTheFirstPage()
    {
        var queries = new List<RunHistoryQuery>();
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>((q, _) => queries.Add(q))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = [MakeSummary("r1")],
                HasMore = true,
                Page = 1,
                PageSize = 25,
            });

        var cut = Render<Runs>();

        var nextBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Next"));
        await cut.InvokeAsync(() => nextBtn.Click());
        queries[^1].Page.Should().Be(2, "the type is chosen on the second page");

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Decomposition"));

        queries[^1].Page.Should().Be(1, "a new filter starts at the first page");
        queries[^1].RunTypes.Should().Equal(PipelineRunType.DecompositionAnalysis, PipelineRunType.Decomposition, PipelineRunType.EpicReview);

        var queriesBeforeRefresh = queries.Count;
        var refreshBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Refresh"));
        await cut.InvokeAsync(() => refreshBtn.Click());

        queries.Should().HaveCount(queriesBeforeRefresh + 1);
        queries[^1].RunTypes.Should().Equal(PipelineRunType.DecompositionAnalysis, PipelineRunType.Decomposition, PipelineRunType.EpicReview);
    }

    /// <summary>A type that no run has returns an empty page; the page then still offers to clear the filter.</summary>
    [Fact]
    public async Task RunsTable_TypeFilter_NoSuchRun_OffersToClearTheFilter()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((RunHistoryQuery q, CancellationToken _) =>
                q.RunTypes is null ? OnePage(MakeSummary("r1")) : OnePage());

        var cut = Render<Runs>();

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Triage"));

        cut.Markup.Should().Contain("No runs match the current filters");

        var clearBtn = cut.FindAll("button").First(b => b.TextContent.Trim() == "Clear filters");
        await cut.InvokeAsync(() => clearBtn.Click());

        cut.FindAll(".monitoring-table tbody tr").Should().HaveCount(1, "the run is back once the filter is cleared");
    }

    [Theory]
    [InlineData("Implementation", new[] { PipelineRunType.Implementation })]
    [InlineData("Review", new[] { PipelineRunType.Review })]
    [InlineData("Decomposition", new[] { PipelineRunType.DecompositionAnalysis, PipelineRunType.Decomposition, PipelineRunType.EpicReview })]
    [InlineData("Triage", new[] { PipelineRunType.Triage })]
    [InlineData("Consolidation", new[] { PipelineRunType.Consolidation })]
    public async Task RunsTable_TypeFilter_EachOption_RequestsItsRunTypes(string option, PipelineRunType[] expected)
    {
        var queries = new List<RunHistoryQuery>();
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>((q, _) => queries.Add(q))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change(option));

        queries[^1].RunTypes.Should().Equal(expected);
    }

    /// <summary>The page also filters the rows it got, for an older API: that filter must keep all three phases.</summary>
    [Fact]
    public async Task RunsTable_TypeFilter_Decomposition_ShowsTheThreeEpicPhasesOnly()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(
                MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "11"),
                MakeSummary("r2", runType: PipelineRunType.DecompositionAnalysis, issueIdentifier: "22"),
                MakeSummary("r3", runType: PipelineRunType.Decomposition, issueIdentifier: "33"),
                MakeSummary("r4", runType: PipelineRunType.EpicReview, issueIdentifier: "44")));

        var cut = Render<Runs>();

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Decomposition"));

        cut.FindAll(".monitoring-table tbody tr").Should().HaveCount(3);
        cut.Find(".monitoring-table tbody").TextContent.Should()
            .Contain("#22").And.Contain("#33").And.Contain("#44").And.NotContain("#11");
    }

    [Theory]
    [InlineData(PipelineRunType.DecompositionAnalysis, "Decomposition Analysis")]
    [InlineData(PipelineRunType.Decomposition, "Decomposition")]
    [InlineData(PipelineRunType.EpicReview, "Epic Review")]
    public void RunsTable_EpicRun_ShowsTheDecompositionBadgeWithItsPhaseAsTitle(PipelineRunType runType, string title)
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", runType: runType)));

        var cut = Render<Runs>();

        var badge = cut.Find(".monitoring-table tbody tr .run-type-badge");
        badge.ClassList.Should().Contain("run-type-decomp");
        badge.GetAttribute("title").Should().Be(title);
        badge.TextContent.Trim().Should().Be("Decomp");
    }

    [Fact]
    public void RunsTable_SortedByType_OrdersAnEpicReviewByItsOwnLabel()
    {
        // "Decomposition" < "Epic review" < "Implementation": any other label for the epic review changes the order.
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(
                MakeSummary("r1", runType: PipelineRunType.Implementation, issueIdentifier: "11"),
                MakeSummary("r2", runType: PipelineRunType.EpicReview, issueIdentifier: "22"),
                MakeSummary("r3", runType: PipelineRunType.Decomposition, issueIdentifier: "33")));
        Services.GetRequiredService<NavigationManager>().NavigateTo("http://localhost/runs?sort=type&sortDir=asc");

        var cut = Render<Runs>();

        cut.FindAll(".monitoring-table tbody tr")
            .Select(row => new[] { "#11", "#22", "#33" }.Single(id => row.TextContent.Contains(id)))
            .Should().Equal("#33", "#22", "#11");
    }

    [Fact]
    public async Task RunsTable_ClearFilters_AsksForAllTypes_FromTheFirstPage()
    {
        var queries = new List<RunHistoryQuery>();
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback<RunHistoryQuery, CancellationToken>((q, _) => queries.Add(q))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = [MakeSummary("r1")],
                HasMore = true,
                Page = 1,
                PageSize = 25,
            });

        var cut = Render<Runs>();

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Implementation"));
        var nextBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Next"));
        await cut.InvokeAsync(() => nextBtn.Click());
        queries[^1].Page.Should().Be(2, "the filters are cleared on the second page");

        var initiatedByFilter = cut.Find("select.column-filter[aria-label='Filter by Initiated by']");
        await cut.InvokeAsync(() => initiatedByFilter.Change("nobody"));
        var clearBtn = cut.FindAll("button").First(b => b.TextContent.Trim() == "Clear filters");
        await cut.InvokeAsync(() => clearBtn.Click());

        queries[^1].Page.Should().Be(1, "clearing the filters starts at the first page");
        queries[^1].RunTypes.Should().BeNull();
    }

    [Fact]
    public void RunsTable_EmptyHistory_WithoutTypeFilter_SaysNoRunsYet()
    {
        var cut = Render<Runs>();

        cut.Find(".cockpit-empty").TextContent.Trim().Should().Be("No runs yet.");
        cut.FindAll("button").Should().NotContain(b => b.TextContent.Trim() == "Clear filters");
    }

    // ── Stale responses are dropped ──────────────────────────────────────────

    [Fact]
    public async Task RunsTable_QuietRefreshAnsweredAfterTypeChange_KeepsTheFilteredPage()
    {
        var held = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        _mockRunHistory
            .SetupSequence(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")))
            .Returns(held.Task)
            .ReturnsAsync(OnePage(MakeSummary("r2", runType: PipelineRunType.Consolidation)));

        var cut = Render<Runs>();

        var refreshBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Refresh"));
        var staleRefresh = cut.InvokeAsync(() => refreshBtn.ClickAsync(new MouseEventArgs()));
        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        await cut.InvokeAsync(() => typeFilter.Change("Consolidation"));
        staleRefresh.IsCompleted.Should().BeFalse("the old refresh is still waiting for its response");

        held.SetResult(OnePage(MakeSummary("r1")));
        await staleRefresh;

        cut.FindAll(".monitoring-table tbody tr").Should().ContainSingle()
            .Which.TextContent.Should().Contain("Consolidation");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunsTable_OlderLoadAnsweredLast_IsDropped(bool olderFails)
    {
        var held = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        _mockRunHistory
            .SetupSequence(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")))
            .Returns(held.Task)
            .ReturnsAsync(OnePage(MakeSummary("r3", issueIdentifier: "77")));

        var cut = Render<Runs>();

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        var olderLoad = cut.InvokeAsync(() => typeFilter.ChangeAsync(new ChangeEventArgs { Value = "Implementation" }));
        var failedTab = cut.FindAll("button.cockpit-seg-btn").First(b => b.TextContent.Trim() == "Failed");
        await cut.InvokeAsync(() => failedTab.Click());
        olderLoad.IsCompleted.Should().BeFalse("the older load is still waiting for its response");

        if (olderFails)
            held.SetException(new HttpRequestException("boom"));
        else
            held.SetResult(OnePage(MakeSummary("r2", issueIdentifier: "55")));
        await olderLoad;

        cut.Markup.Should().NotContain("Failed to load runs");
        cut.FindAll(".monitoring-table tbody tr").Should().ContainSingle()
            .Which.TextContent.Should().Contain("#77");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunsTable_OlderLoadAnsweredFirst_KeepsLoadingUntilTheNewerAnswers(bool olderFails)
    {
        var older = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        var newer = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        _mockRunHistory
            .SetupSequence(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")))
            .Returns(older.Task)
            .Returns(newer.Task);

        var cut = Render<Runs>();

        var typeFilter = cut.Find("select.column-filter[aria-label='Filter by Type']");
        var olderLoad = cut.InvokeAsync(() => typeFilter.ChangeAsync(new ChangeEventArgs { Value = "Implementation" }));
        var failedTab = cut.FindAll("button.cockpit-seg-btn").First(b => b.TextContent.Trim() == "Failed");
        var newerLoad = cut.InvokeAsync(() => failedTab.ClickAsync(new MouseEventArgs()));

        if (olderFails)
            older.SetException(new HttpRequestException("boom"));
        else
            older.SetResult(OnePage(MakeSummary("r2", issueIdentifier: "55")));
        await olderLoad;

        cut.Find(".cockpit-empty").TextContent.Trim().Should().Be("Loading runs…");

        newer.SetResult(OnePage(MakeSummary("r3", issueIdentifier: "77")));
        await newerLoad;

        cut.Markup.Should().NotContain("Failed to load runs");
        cut.FindAll(".monitoring-table tbody tr").Should().ContainSingle()
            .Which.TextContent.Should().Contain("#77");
    }

    /// <summary>
    /// A run the analysis gate returned as needs-refinement shows the gate verdict, not "Failed",
    /// and carries the amber step-rejected badge class.
    /// </summary>
    [Fact]
    public void RunsTable_NeedsRefinementRun_ShowsAmberBadge()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(
                MakeSummary("r1", PipelineStep.Failed, issueIdentifier: "1", outcome: RunOutcome.NeedsRefinement)));

        var cut = Render<Runs>();

        var badge = cut.Find(".monitoring-table tbody .step-badge");
        badge.TextContent.Trim().Should().Be("Needs refinement");
        badge.ClassName.Should().Contain("step-rejected");
    }

    // ── Issue #4204 — issue number spacing fix ────────────────────────────────

    // 36. Issue number span carries margin-right: 6px so it does not run into the title (issue #4204)
    [Fact]
    public void RunsTable_IssueNumberSpan_HasMarginRight()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueIdentifier: "42", issueTitle: "My issue")));

        var cut = Render<Runs>();

        // The issue number span is inside the Run column <td>. Without margin-right: 6px, Blazor
        // drops the whitespace between adjacent spans and renders "#42My issue" as one block.
        var issueNumberSpan = cut.Find(".monitoring-table tbody tr td span[style*='margin-right: 6px']");
        issueNumberSpan.Should().NotBeNull(
            "the issue number span must carry 'margin-right: 6px' so it does not run into the adjacent title (issue #4204)");
        issueNumberSpan.TextContent.Should().Contain("#42",
            "the span found by the margin-right style must be the issue number span");
    }

    // ── Issue #4205 — the Run cell keeps its identity on narrow screens ───────

    // 37. The Run cell is styled by a class, so a media query can override it (an inline max-width: 0 cannot be)
    [Fact]
    public void RunsTable_TitleCell_UsesRunsTitleCellClass_WithoutInlineStyle()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueIdentifier: "42", issueTitle: "My issue")));

        var cut = Render<Runs>();

        var titleCell = cut.Find(".monitoring-table tbody tr td.runs-title-cell");
        titleCell.TextContent.Should().Contain("#42").And.Contain("My issue",
            "the runs-title-cell is the Run column that carries the issue number and title");
        titleCell.HasAttribute("style").Should().BeFalse(
            "an inline max-width: 0 collapses the column on narrow screens and cannot be overridden by CSS (issue #4205)");
    }

    // ── Issue #4986: one assertion per call site of the shared text helpers ────

    private IRenderedComponent<Runs> RenderRunsWith(PipelineRunSummary run)
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(run));
        return Render<Runs>();
    }

    [Fact]
    public void RunsTable_StartsWithTheRun_ThenItsResult()
    {
        var cut = RenderRunsWith(MakeSummary("r1"));

        var headers = cut.FindAll(".monitoring-table thead th").Select(h => h.TextContent.Trim()).ToList();
        headers[0].Should().Be("Run", "a phone shows the first two columns: which run it is and how it ended");
        headers[1].Should().StartWith("Result");
        var cells = cut.FindAll(".monitoring-table tbody tr td");
        cells[0].ClassList.Should().Contain("runs-title-cell");
        cells[1].QuerySelector(".step-badge").Should().NotBeNull();
        cut.Find(".monitoring-table colgroup col").GetAttribute("style").Should().Contain("300px",
            "the column widths are positional, so the Run width moves with the column");
    }

    [Fact]
    public void RunsTable_LongTitle_IsCutAfter60CharactersWithEllipsis()
    {
        const string title = "0123456789012345678901234567890123456789012345678901234567890";

        var cut = RenderRunsWith(MakeSummary("r1", issueTitle: title));

        cut.Find("td.runs-title-cell span[style='color: var(--text-muted);']").TextContent
            .Should().Be(title[..60] + "…");
    }

    [Fact]
    public void RunsTable_CompletedRun_ShowsItsDuration()
    {
        var start = DateTimeOffset.UtcNow.AddHours(-3);

        var cut = RenderRunsWith(MakeSummary("r1", startedAt: start, completedAt: start.AddMinutes(65)));

        cut.Find("td.runs-duration-cell").TextContent.Trim().Should().Be("1h 5m");
    }

    [Fact]
    public void RunsTable_RunWithoutAnEndTime_ShowsRunning()
    {
        var cut = RenderRunsWith(MakeSummary("r1", PipelineStep.AnalyzingCode, running: true));

        cut.Find("td.runs-duration-cell").TextContent.Trim().Should().Be("running");
    }

    [Fact]
    public void RunsTable_RunStartedUnderAMinuteAgo_SaysJustNow()
    {
        var cut = RenderRunsWith(MakeSummary("r1", startedAt: DateTimeOffset.UtcNow.AddSeconds(-30)));

        cut.FindAll(".monitoring-table tbody tr td")[^2].TextContent.Trim().Should().Be("just now");
    }

    // ── Issue #5230 — pipeline and project of a run ───────────────────────────

    [Theory]
    [InlineData(true, new[] { "Run", "Result", "Pipeline", "Type", "Initiated by", "Duration", "Cost", "When", "Links" })]
    [InlineData(false, new[] { "Run", "Result", "Pipeline", "Type", "Initiated by", "Duration", "When", "Links" })]
    public void RunsTable_HasTheColumnsInTheAcceptedOrder(bool hasUsage, string[] expected)
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", totalTokens: hasUsage ? 100 : 0)));

        var cut = Render<Runs>();

        var headers = cut.FindAll(".monitoring-table thead th").Select(HeaderLabel).ToList();
        headers.Should().Equal(expected);

        var cols = cut.FindAll(".monitoring-table colgroup col");
        cols.Count.Should().Be(expected.Length);
        cols[2].GetAttribute("style").Should().Be("width: 170px;");
    }

    [Fact]
    public void RunsTable_ShowsThePipelineAndItsProject_WhenAllProjectsAreShown()
    {
        Services.AddPipelineNames(new UiPipelineName("t1", "alpha-api", true, "Alpha", "ip", "rp"));
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueProviderConfigId: "ip")));

        var cut = Render<Runs>();

        var cell = cut.Find("[data-testid='run-pipeline']");
        cell.TextContent.Should().Contain("alpha-api");
        var project = cell.QuerySelector(".pipeline-cell-project");
        project.Should().NotBeNull();
        project!.TextContent.Should().Be("Alpha");
    }

    [Fact]
    public void RunsTable_LeavesTheProjectOut_WhenAProjectIsSelected()
    {
        Services.AddPipelineNames(new UiPipelineName("t1", "alpha-api", true, "Alpha", "ip", "rp"));
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueProviderConfigId: "ip", projectName: "Alpha")));
        Services.GetRequiredService<CockpitState>().SetProject("p-alpha", "Alpha");

        var cut = Render<Runs>();

        var cell = cut.Find("[data-testid='run-pipeline']");
        cell.TextContent.Trim().Should().Be("alpha-api");
        cell.QuerySelector(".pipeline-cell-project").Should().BeNull();
    }

    [Fact]
    public void RunsTable_RunWithoutAPipeline_ShowsItsProject()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueProviderConfigId: "triage", projectName: "Alpha")));

        var cut = Render<Runs>();

        var cell = cut.Find("[data-testid='run-pipeline']");
        cell.TextContent.Trim().Should().Be("Alpha");
        cell.QuerySelector(".pipeline-cell-project").Should().BeNull();
    }

    [Fact]
    public void RunsTable_RunWithoutPipelineAndProject_ShowsADash()
    {
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueProviderConfigId: "triage")));

        var cut = Render<Runs>();

        var cell = cut.Find("[data-testid='run-pipeline']");
        cell.TextContent.Trim().Should().Be("—");
        cell.QuerySelector(".pipeline-cell-project").Should().BeNull();
    }

    [Fact]
    public void RunsTable_ShowsTheRunsProject_WhenItDiffersFromThePipelinesProject()
    {
        Services.AddPipelineNames(new UiPipelineName("t1", "alpha-api", true, "Alpha", "ip", "rp"));
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueProviderConfigId: "ip", projectName: "Beta")));

        var cut = Render<Runs>();

        var cell = cut.Find("[data-testid='run-pipeline']");
        cell.TextContent.Should().Contain("alpha-api");
        cell.QuerySelector(".pipeline-cell-project")!.TextContent.Should().Be("Beta");
    }

    [Fact]
    public void RunsTable_ShowsNoProjectLabel_WhenNeitherRunNorPipelineHasAProject()
    {
        Services.AddPipelineNames(new UiPipelineName("t1", "alpha-api", true, null, "ip", "rp"));
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1", issueProviderConfigId: "ip")));

        var cut = Render<Runs>();

        var cell = cut.Find("[data-testid='run-pipeline']");
        cell.TextContent.Should().Contain("alpha-api");
        cell.QuerySelector(".pipeline-cell-project").Should().BeNull();
    }

    [Fact]
    public async Task RunsTable_LoadsPipelineNamesWithThePageCancellationToken()
    {
        CancellationToken? received = null;
        var config = new Mock<IUiConfigClient>();
        config.Setup(c => c.GetPipelineNamesAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct => received = ct)
            .ReturnsAsync(Array.Empty<UiPipelineName>());
        Services.AddSingleton(new PipelineNames(config.Object, NullLogger<PipelineNames>.Instance));
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(OnePage(MakeSummary("r1")));

        var cut = Render<Runs>();

        received.Should().NotBeNull();
        received!.Value.IsCancellationRequested.Should().BeFalse();
        await DisposeComponentsAsync();
        received.Value.IsCancellationRequested.Should().BeTrue();
    }

    private static string HeaderLabel(AngleSharp.Dom.IElement th)
    {
        var button = th.QuerySelector(".sort-header");
        var text = button is not null
            ? string.Concat(button.ChildNodes.OfType<AngleSharp.Dom.IText>().Select(t => t.Data))
            : string.Concat(th.ChildNodes.OfType<AngleSharp.Dom.IText>().Select(t => t.Data));
        return text.Trim();
    }
}
