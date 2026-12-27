using AwesomeAssertions;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Ui;
using Bunit;
using Bunit.TestDoubles;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Api.Client;
using CodingAgent.Web.Components.Layout;
using CodingAgent.Web.Models;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Microsoft.JSInterop;
using Moq;
using Serilog;
using System.Reflection;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Smoke tests for the cockpit shell — the app's default layout since the legacy MainLayout was retired.
/// Verifies the shell renders its brand, primary nav, project switcher and theme toggle without throwing.
/// Also covers localStorage persistence of the selected project scope (issue #2491).
/// </summary>
public class CockpitLayoutComponentTests : BunitContext
{
    private readonly Mock<IJSRuntime> _mockJs = new();
    private readonly Mock<IPipelineApiConfigClient> _mockConfigClient = new();
    private readonly Mock<IUiConfigClient> _mockUiConfig = new();
    private readonly Mock<CodingAgent.Web.Ui.IUiRunClient> _mockRunHistory = new();
    private readonly CockpitState _state = new();

    public CockpitLayoutComponentTests()
    {
        var mockLogger = new Mock<ILogger>();

        // Config client: projects (scope switcher) + the keys FirstRunBanner reads.
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject>());
        Services.AddSingleton(_mockConfigClient.Object);
        Services.AddSingleton(_mockUiConfig.Object);

        // Run-history client: the top-bar attention-count query.
        _mockRunHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = Array.Empty<PipelineRunSummary>(),
                Page = 1,
                PageSize = 100,
                HasMore = false
            });
        Services.AddSingleton(_mockRunHistory.Object);
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiTriageClient>());

        Services.AddSingleton(_state);
        Services.AddSingleton(new CodingAgent.Web.Services.VersionWatch());

        // Faro frontend observability — no-op mocks (ported into the cockpit shell from MainLayout).
        Services.AddSingleton<IFaroService>(Mock.Of<IFaroService>());
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new NotificationFaroBridge(
            sp.GetRequiredService<NotificationService>(),
            sp.GetRequiredService<IFaroService>()));

        // SidebarHealthIndicators dependencies.
        Services.AddSingleton<CodingAgent.Web.Ui.IUiHealthClient>(new FakeUiHealthClient());
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiSettingsClient>(s =>
            s.GetFirstRunStateAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new CodingAgent.Contracts.Ui.UiFirstRunState(true, false))));
        Services.AddSingleton(CodingAgent.Web.UnitTests.TestUtilities.UiAgentClientStub.With().Object);

        // JS runtime — shared mock; configure per-test for specific return values.
        Services.AddSingleton<IJSRuntime>(_mockJs.Object);
        Services.AddSingleton(new BuildInfo());
        Services.AddSingleton(TimeProvider.System);

        // Spec 049: the layout renders by access; global admin keeps every link and control.
        Services.AddTestAccess();
        Services.AddNoCredentials();
    }

    [Fact]
    public void Renders_BrandAndPrimaryNav()
    {
        var cut = Render<CockpitLayout>();

        Assert.Contains("Coding Agent", cut.Markup);
        Assert.NotNull(cut.Find("a[href='overview']"));
        Assert.NotNull(cut.Find("a[href='fleet']"));
        Assert.NotNull(cut.Find("a[href='pipelines']"));
        // About migrated into the cockpit nav when the legacy shell was retired.
        Assert.NotNull(cut.Find("a[href='about']"));
    }

    [Fact]
    public void Renders_ProjectSwitcherAndThemeToggle()
    {
        var cut = Render<CockpitLayout>();

        Assert.NotNull(cut.Find(".cockpit-project-switcher"));
        Assert.NotNull(cut.Find(".cockpit-theme-toggle"));
    }

    // ── Narrow-screen top bar (issue #4205) ──────────────────────────────────
    // bUnit does not evaluate CSS: these tests pin the markup hooks that the ≤640px rules in cockpit.css
    // hide, and that the words stay in the DOM (tests and the E2E page object read the badge text).

    [Fact]
    public async Task AttentionBadge_WithCount_PutsOnlyTheWordsInTheHideableLabel()
    {
        var cut = Render<CockpitLayout>();
        cut.WaitForAssertion(() => cut.Find("[data-testid=topbar-attention-badge]"));

        await cut.InvokeAsync(() => _state.SetAttentionCount(3));

        cut.WaitForAssertion(() =>
        {
            var badge = cut.Find("[data-testid=topbar-attention-badge]");
            var label = badge.QuerySelector(".cockpit-attention-label");
            label.Should().NotBeNull("the words 'need attention' sit in a span that the phone layout hides");
            label!.TextContent.Should().Be("need attention", "the count stays outside the label so it remains visible");
            badge.TextContent.Trim().Should().Be("3 need attention",
                "the text must still read '<count> need attention': AttentionPage.GetTopBarBadgeCountAsync parses it");
            badge.ClassList.Should().NotContain("is-disabled");
            badge.GetAttribute("aria-label").Should().Be("3 need attention",
                "the phone layout hides the words, so the link keeps an accessible name that repeats them");
        });
    }

    [Fact]
    public async Task AttentionBadge_WithOneItem_UsesTheSingular()
    {
        var cut = Render<CockpitLayout>();
        cut.WaitForAssertion(() => cut.Find("[data-testid=topbar-attention-badge]"));

        await cut.InvokeAsync(() => _state.SetAttentionCount(1));

        cut.WaitForAssertion(() =>
        {
            var badge = cut.Find("[data-testid=topbar-attention-badge]");
            badge.TextContent.Trim().Should().Be("1 needs attention");
            badge.GetAttribute("aria-label").Should().Be("1 needs attention");
        });
    }

    [Fact]
    public void AttentionBadge_WithZeroCount_HidesTheWordOnAPhone_AndKeepsItsName()
    {
        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() =>
        {
            var badge = cut.Find("[data-testid=topbar-attention-badge]");
            badge.TextContent.Trim().Should().Be("Attention");
            badge.QuerySelector(".cockpit-attention-label")!.TextContent.Should().Be("Attention",
                "on a phone the word took the room of the project name; the icon, its title and the aria-label stay");
            badge.QuerySelector(":scope > svg[data-icon='alert-triangle']").Should().NotBeNull(
                "the icon is all the badge shows on a phone, so it must not sit inside the hidden span");
            badge.GetAttribute("title").Should().Be("Attention inbox");
            badge.ClassList.Should().Contain("is-disabled");
            badge.GetAttribute("aria-label").Should().Be("Attention");
        });
    }

    // ── Narrow tables (issue #5070) ──────────────────────────────────────────

    [Fact]
    public void RoutesTableOnInsights_CarriesTheClassThatKeepsTheRouteColumnReadable()
    {
        var run = new PipelineRunSummary
        {
            RunId = "run-1",
            IssueIdentifier = "1",
            IssueTitle = "t",
            FinalStep = PipelineStep.Completed,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            AgentProfileName = "claude",
            ModelName = "opus",
            AgentEffort = "auto",
        };
        _mockRunHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [run], Page = 1, PageSize = 500, HasMore = false });

        var cut = Render<CodingAgent.Web.Components.Pages.Insights>();

        cut.WaitForAssertion(() =>
        {
            cut.Find("[data-testid='insights-routes'] table").ClassList.Should().Contain("insights-routes-table",
                "the stylesheet gives the route column its width through this class");
            cut.Find(".insights-routes-table tbody td:first-child").TextContent.Should().Contain("claude · opus · auto",
                "the width is for the first column, which holds the route");
        });
    }

    /// <summary>
    /// Issue #4585: the top-bar badge must drop runs whose issue is closed, like the Attention page.
    /// </summary>
    [Fact]
    public void AttentionBadge_ClosedIssueRun_IsDroppedFromTheCount()
    {
        var run = new PipelineRunSummary
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "owner/repo#closed",
            IssueTitle = "Closed issue",
            RunType = PipelineRunType.Implementation,
            FinalStep = PipelineStep.Cancelled,
            StartedAtOffset = DateTimeOffset.UtcNow.AddHours(-1),
            AnalysisRecommendation = AnalysisGateResult.NotReady,
        };
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary>
            {
                Items = [run],
                Page = 1,
                PageSize = 100,
                HasMore = false
            });
        _mockRunHistory
            .Setup(c => c.GetRunsWithClosedIssuesAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([run.RunId]);

        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() => _state.AttentionCount.Should().Be(0,
            "the run's issue is closed, so it must not count towards the badge"));
        _mockRunHistory.Verify(c => c.GetRunsWithClosedIssuesAsync(
            It.Is<IReadOnlyList<string>>(ids => ids.Contains(run.RunId)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Issue #4587: the top-bar Attention count must be recomputed every AttentionRefreshInterval
    /// while the layout is alive, without a project change.
    /// </summary>
    [Fact]
    public void AttentionCount_RefreshesEveryInterval_WithoutProjectChange()
    {
        var time = new FakeTimeProvider();
        Services.AddSingleton<TimeProvider>(time);

        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() => _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once()));

        time.Advance(CockpitLayout.AttentionRefreshInterval - TimeSpan.FromSeconds(1));
        _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once());

        time.Advance(TimeSpan.FromSeconds(1));
        cut.WaitForAssertion(() => _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2)));

        time.Advance(CockpitLayout.AttentionRefreshInterval);
        cut.WaitForAssertion(() => _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Exactly(3)));
    }

    /// <summary>
    /// Issue #4587: disposing the layout stops the attention refresh timer.
    /// </summary>
    [Fact]
    public async Task AttentionCount_StopsRefreshing_AfterLayoutIsDisposed()
    {
        var time = new FakeTimeProvider();
        Services.AddSingleton<TimeProvider>(time);

        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() => _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once()));

        await cut.InvokeAsync(async () => await cut.Instance.DisposeAsync());

        time.Advance(CockpitLayout.AttentionRefreshInterval * 3);
        _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once());
    }

    // ── localStorage project persistence tests (issue #2491) ─────────────────

    /// <summary>
    /// When a valid project ID is stored in localStorage, the project scope must be
    /// restored on first render and reflected in CockpitState.SelectedProjectId.
    /// </summary>
    [Fact]
    public void CockpitLayout_WithSavedProjectId_RestoresProjectOnFirstRender()
    {
        // Arrange: projects list includes the saved project
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject>
            {
                new("proj-123", "My Project", true)
            });

        // localStorage returns the saved project ID.
        // Use the no-CT overload (object[]?) — that is what JS.InvokeAsync<T>(id, args) calls.
        _mockJs
            .Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>()))
            .ReturnsAsync("proj-123");

        // Act
        var cut = Render<CockpitLayout>();

        // Assert: CockpitState was updated with the restored project.
        // Use WaitForAssertion because the restore runs inside OnAfterRenderAsync, which
        // completes asynchronously after Render() returns. WaitForAssertion retries until
        // the assertion passes or the timeout (default 1 s) expires, making the test robust
        // regardless of how quickly the mock resolves.
        cut.WaitForAssertion(() =>
            _state.SelectedProjectId.Should().Be("proj-123",
                "the stored project ID must be restored into CockpitState on first render"));
    }

    /// <summary>
    /// When the stored value is "" (empty string), it means the user explicitly selected
    /// "All projects". This must be treated as a valid stored state, not as an absent key.
    /// </summary>
    [Fact]
    public void CockpitLayout_WithSavedEmptyProjectId_RestoresAllProjects()
    {
        // Arrange: localStorage returns "" — explicit "All projects" selection.
        // Use the no-CT overload — what JS.InvokeAsync<T>(id, args) calls.
        _mockJs
            .Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>()))
            .ReturnsAsync("");

        // Act
        var cut = Render<CockpitLayout>();

        // Assert: SelectedProjectId stays "" (All projects).
        // Use WaitForAssertion — restore runs inside the async OnAfterRenderAsync continuation
        // and may not have completed by the time Render() returns.
        // TODO [WARNING]: This assertion is tautological — CockpitState.SelectedProjectId
        // defaults to "" and the SetProject("", null) call is a no-op when already "". The test
        // passes even if the entire restore block is deleted. To make it load-bearing, seed the
        // state with a non-empty project first, then restore "" and assert the fallback.
        cut.WaitForAssertion(() =>
            _state.SelectedProjectId.Should().Be("",
                "stored empty string means 'All projects' was explicitly selected and must be restored as-is"));
    }

    /// <summary>
    /// When the stored project ID no longer exists in the project list (project was deleted),
    /// the layout must fall back to "All projects" and clear the stale localStorage key.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CockpitLayout_WithDeletedProjectId_ClearsStaleKeyAndFallsBackToAll(bool otherProjectLoaded)
    {
        // Arrange: the loaded list, empty or not, lacks the stored ID (project was deleted)
        List<UiProject> projects = otherProjectLoaded ? [new("other-proj", "Other", true)] : [];
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(projects);

        _mockJs
            .Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>()))
            .ReturnsAsync("stale-proj-id");

        // Act
        var cut = Render<CockpitLayout>();

        // Assert: stale key was cleared by writing "" to localStorage.
        // Use WaitForAssertion — the stale-branch localStorageSet call happens inside the
        // async OnAfterRenderAsync continuation, which may not have completed when Render() returns.
        // InvokeVoidAsync maps to InvokeAsync<IJSVoidResult> with the no-CT overload.
        // TODO [WARNING]: The _state.SelectedProjectId assertion below is trivially true because
        // "" is the default and the stale branch never calls SetProject. Only the Verify is
        // load-bearing. Consider seeding _state with a non-empty project first so the fallback
        // is genuinely observable as a state transition.
        cut.WaitForAssertion(() =>
            _mockJs.Verify(
                j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                    "localStorageSet",
                    It.Is<object[]?>(args => args != null && args.Length == 2
                        && args[0].ToString() == "cockpit.selectedProjectId"
                        && args[1].ToString() == "")),
                Times.Once,
                "localStorageSet must be called to clear the stale project key"));

        // Confirm the visible state also reflects "All projects".
        _state.SelectedProjectId.Should().Be("",
            "a stale project ID that no longer exists must fall back to 'All projects'");
    }

    /// <summary>
    /// Issue #5016: a failed project request says nothing about the stored project, so its ID must be kept
    /// while this page load shows "All projects".
    /// </summary>
    [Fact]
    public void CockpitLayout_WhenProjectRequestFails_KeepsSavedProjectId()
    {
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("config API restarting"));
        _mockJs
            .Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>()))
            .ReturnsAsync("proj-123");

        var cut = Render<CockpitLayout>();

        // The attention query starts only after the restore has returned, so the write check below is not early.
        cut.WaitForAssertion(() => _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.Is<RunHistoryQuery>(q => q.ProjectId == ""), It.IsAny<CancellationToken>()),
            Times.Once));
        _mockJs.Verify(
            j => j.InvokeAsync<string?>(
                "localStorageGet",
                It.Is<object[]?>(args => args != null && args.Length == 1
                    && args[0].ToString() == "cockpit.selectedProjectId")),
            Times.Once);
        _mockJs.Verify(
            j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "localStorageSet", It.IsAny<object[]?>()),
            Times.Never,
            "a failed project request must not overwrite the stored selection");
        _state.SelectedProjectId.Should().Be("");
        cut.FindAll(".cockpit-project-switcher option").Select(o => o.GetAttribute("value")).Should().Equal("");
    }

    /// <summary>
    /// When the user changes the project selection, the new ID must be written to localStorage.
    /// </summary>
    [Fact]
    public async Task CockpitLayout_OnProjectChanged_WritesToLocalStorage()
    {
        // Arrange: project available in the list
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject>
            {
                new("proj-abc", "Alpha", true)
            });

        var cut = Render<CockpitLayout>();

        // Act: change the project select to "proj-abc"
        var select = cut.Find("select[aria-label='Project scope']");
        await cut.InvokeAsync(() => select.Change("proj-abc"));

        // Assert: localStorage was updated with the selected project ID
        _mockJs.Verify(
            j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "localStorageSet",
                It.Is<object[]?>(args => args != null && args.Length == 2
                    && args[0].ToString() == "cockpit.selectedProjectId"
                    && args[1].ToString() == "proj-abc")),
            Times.Once,
            "localStorageSet must be called with the project key and selected ID when project changes");
    }

    private IRenderedComponent<CockpitLayout> RenderAt(string page)
    {
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject> { new("shop", "Web shop", true), new("pay", "Payments", true) });
        Services.GetRequiredService<NavigationManager>().NavigateTo(page);
        return Render<CockpitLayout>();
    }

    [Theory]
    [InlineData("projects/shop?tab=pipelines", "pay", "/projects/pay?tab=pipelines")]
    [InlineData("projects/shop/pipelines/new", "pay", "/projects/pay/pipelines/new")]
    [InlineData("projects/shop?tab=pipelines", "", "/projects/shop?tab=pipelines")]
    [InlineData("runs", "pay", "/runs")]
    public async Task AnotherProjectAtTheTop_OpensItsPage_OnTheSameTab(string page, string chosen, string expected)
    {
        var cut = RenderAt(page);
        _state.SetProject("shop", "Web shop");

        await cut.InvokeAsync(() => cut.Find("select[aria-label='Project scope']").Change(chosen));

        Services.GetRequiredService<NavigationManager>().Uri.Should().EndWith(expected);
        _state.SelectedProjectId.Should().Be(chosen);
    }

    [Fact]
    public async Task ALinkToAnotherProject_MovesTheSwitcherAlong_ButNotFromAllProjects()
    {
        var cut = RenderAt("runs");
        var nav = Services.GetRequiredService<NavigationManager>();

        await cut.InvokeAsync(() => nav.NavigateTo("projects/pay"));
        _state.SelectedProjectId.Should().BeEmpty("all projects include this one");

        _state.SetProject("shop", "Web shop");
        await cut.InvokeAsync(() => nav.NavigateTo("projects/unknown"));
        _state.SelectedProjectId.Should().Be("shop");
        await cut.InvokeAsync(() => nav.NavigateTo("projects/pay"));

        cut.WaitForAssertion(() => _state.SelectedProjectName.Should().Be("Payments"));
    }

    /// <summary>
    /// When the user explicitly selects "All projects" (empty string), an empty string
    /// must be written to localStorage to distinguish it from an absent key on next load.
    /// </summary>
    [Fact]
    public async Task CockpitLayout_OnProjectChangedToAll_WritesEmptyStringToLocalStorage()
    {
        // Arrange: start with a project available
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject>
            {
                new("proj-abc", "Alpha", true)
            });

        var cut = Render<CockpitLayout>();

        // Act: change to "All projects" (value = "")
        var select = cut.Find("select[aria-label='Project scope']");
        await cut.InvokeAsync(() => select.Change(""));

        // Assert: "" was written to localStorage
        _mockJs.Verify(
            j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "localStorageSet",
                It.Is<object[]?>(args => args != null && args.Length == 2
                    && args[0].ToString() == "cockpit.selectedProjectId"
                    && args[1].ToString() == "")),
            Times.Once,
            "selecting 'All projects' must write empty string to localStorage (not skip the write)");
    }

    // ── Badge project-scope tests (issue #2935) ────────────────────────────

    /// <summary>
    /// When the project scope changes, RefreshAttentionCountAsync must be called again
    /// with the new projectId. This verifies GetRunHistoryAsync is invoked with the
    /// selected project ID — covering the "Badge respects project scope"
    /// acceptance criterion from issue #2935.
    /// </summary>
    [Fact]
    public async Task RefreshAttentionCount_OnProjectChanged_CallsApiWithNewProjectId()
    {
        // Arrange: a project that will be selected.
        const string projectId = "proj-scoped";
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject>
            {
                new(projectId, "Scoped Project", true)
            });

        var cut = Render<CockpitLayout>();

        // Act: change the project select — this triggers OnProjectChanged which calls
        // RefreshAttentionCountAsync with the new project scope.
        var select = cut.Find("select[aria-label='Project scope']");
        await cut.InvokeAsync(() => select.Change(projectId));

        // Assert: GetRunHistoryAsync was called with the new projectId.
        // The field-level _mockRunHistory is the shared mock registered in the ctor.
        // Initial call in OnInitializedAsync uses "" (All projects).
        // The OnProjectChanged handler must call it again with the selected projectId.
        // TODO: [WARNING] This test only verifies the API was called with the correct projectId.
        // It does not assert that State.AttentionCount was updated to reflect the aggregated result.
        // An implementation that calls the API correctly but discards the result (e.g. a bug in
        // SetAttentionCount) would still pass this test. Consider adding an assertion on
        // _state.AttentionCount after the project change to fully cover the acceptance criterion
        // "Badge == sum of the Attention sections for a specific project".
        _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(
                It.Is<RunHistoryQuery>(q => q.ProjectId == projectId),
                It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "after a project change, GetRunHistoryAsync must be called with the selected projectId");
    }

    // ── First count runs behind the page (issue #4826) ─────────────────────

    private static PipelineRunSummary FailedRun(string issueIdentifier) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = issueIdentifier,
        IssueTitle = "Failed issue",
        RunType = PipelineRunType.Implementation,
        FinalStep = PipelineStep.Failed,
        StartedAtOffset = DateTimeOffset.UtcNow.AddHours(-1),
    };

    private static PagedResult<PipelineRunSummary> HistoryPage(params PipelineRunSummary[] runs) => new()
    {
        Items = runs,
        Page = 1,
        PageSize = 100,
        HasMore = false
    };

    [Fact]
    public async Task FirstPage_RendersBeforeTheAttentionCountIsThere()
    {
        // The pending projects task makes the layout's first render happen before the count starts.
        var projects = new TaskCompletionSource<IReadOnlyList<UiProject>>();
        var history = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .Returns(projects.Task);
        _mockRunHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Returns(history.Task);

        var cut = Render<CockpitLayout>(p => p.Add(x => x.Body,
            b => b.AddMarkupContent(0, "<p data-testid=\"page-body\">page</p>")));
        cut.Find(".auth-authorizing");

        await cut.InvokeAsync(() => projects.SetResult([]));

        cut.WaitForAssertion(() =>
        {
            cut.Find("[data-testid=page-body]");
            cut.FindAll(".auth-authorizing").Should().BeEmpty();
        });

        await cut.InvokeAsync(() => history.SetResult(HistoryPage(FailedRun("owner/repo#1"))));

        cut.WaitForAssertion(() => _state.AttentionCount.Should().Be(1));
    }

    [Fact]
    public async Task AttentionCount_OfThePreviousProject_DoesNotOverwriteTheNewOne()
    {
        var allProjectsHistory = new TaskCompletionSource<PagedResult<PipelineRunSummary>>();
        var staleRun = FailedRun("owner/repo#stale");
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject> { new("proj-abc", "Alpha", true) });
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.Is<RunHistoryQuery>(q => q.ProjectId == "proj-abc"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(HistoryPage(FailedRun("owner/repo#1"), FailedRun("owner/repo#2")));
        _mockRunHistory
            .Setup(c => c.GetRunHistoryAsync(It.Is<RunHistoryQuery>(q => q.ProjectId == ""), It.IsAny<CancellationToken>()))
            .Returns(allProjectsHistory.Task);

        var cut = Render<CockpitLayout>();
        var select = cut.Find("select[aria-label='Project scope']");
        await cut.InvokeAsync(() => select.Change("proj-abc"));
        cut.WaitForAssertion(() => _state.AttentionCount.Should().Be(2));

        await cut.InvokeAsync(() => allProjectsHistory.SetResult(HistoryPage(staleRun)));
        await cut.InvokeAsync(() => { });

        _state.AttentionCount.Should().Be(2, "the count of 'All projects' started before the user switched the project");
        // Positive control: that older count did run to its end.
        _mockRunHistory.Verify(c => c.GetRunsWithClosedIssuesAsync(
            It.Is<IReadOnlyList<string>>(ids => ids.Contains(staleRun.RunId)),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void RestoredProject_StartsOneAttentionCount()
    {
        _mockUiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<UiProject>
            {
                new("proj-123", "My Project", true)
            });
        _mockJs
            .Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>()))
            .ReturnsAsync("proj-123");

        var cut = Render<CockpitLayout>();

        cut.WaitForAssertion(() => _state.SelectedProjectId.Should().Be("proj-123"));
        _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockRunHistory.Verify(
            c => c.GetRunHistoryAsync(It.Is<RunHistoryQuery>(q => q.ProjectId == "proj-123"), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── Responsive sidebar tests (issue #2946) ─────────────────────────────

    /// <summary>
    /// The hamburger button must be present in the DOM even when hidden by CSS.
    /// This verifies the button was correctly added to the Razor markup.
    /// Note: CSS visibility (display:none at desktop) cannot be tested in bUnit;
    /// this test only verifies DOM presence and accessible label.
    /// </summary>
    [Fact]
    public void Renders_HamburgerButton()
    {
        var cut = Render<CockpitLayout>();

        var hamburger = cut.Find(".cockpit-hamburger");
        Assert.NotNull(hamburger);
        Assert.Equal("Toggle navigation menu", hamburger.GetAttribute("aria-label"));
        // Button must reference the nav for aria-controls (screen reader context).
        Assert.Equal("cockpit-nav", hamburger.GetAttribute("aria-controls"));
    }

    /// <summary>
    /// Clicking the hamburger button toggles the is-open CSS class on the sidebar.
    /// Clicking again removes it.
    /// </summary>
    [Fact]
    public void HamburgerButton_Click_TogglesSidebarOpenClass()
    {
        var cut = Render<CockpitLayout>();

        var hamburger = cut.Find(".cockpit-hamburger");

        // Click once — sidebar should open.
        hamburger.Click();
        // TODO [WARNING]: Assert.Contains on cut.Markup is a coarse substring match against the full
        // rendered HTML. A more precise assertion would be:
        //   cut.Find(".cockpit-sidebar").ClassList.Contains("is-open")
        // The current form would pass falsely if any other element ever contains "cockpit-sidebar is-open"
        // in its text or attributes. The DoesNotContain inverse has the same weakness.
        cut.WaitForAssertion(() =>
            Assert.Contains("cockpit-sidebar is-open", cut.Markup));

        // Click again — sidebar should close.
        cut.Find(".cockpit-hamburger").Click();
        cut.WaitForAssertion(() =>
            Assert.DoesNotContain("cockpit-sidebar is-open", cut.Markup));
    }

    /// <summary>
    /// Clicking the backdrop overlay closes the sidebar.
    /// </summary>
    [Fact]
    public void BackdropClick_ClosesSidebar()
    {
        var cut = Render<CockpitLayout>();

        // Open sidebar via hamburger.
        cut.Find(".cockpit-hamburger").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains("cockpit-sidebar is-open", cut.Markup));

        // Click the backdrop.
        cut.Find(".cockpit-sidebar-backdrop").Click();
        cut.WaitForAssertion(() =>
            Assert.DoesNotContain("cockpit-sidebar is-open", cut.Markup));
        // TODO [WARNING]: This test does not assert that the backdrop element itself is removed from the
        // DOM after close. The backdrop is rendered conditionally (@if (_sidebarOpen)), so a regression
        // that leaves it permanently in the DOM (with sidebar closed) would not be caught here.
        // Add: Assert.Throws<ElementNotFoundException>(() => cut.Find(".cockpit-sidebar-backdrop"));
    }

    /// <summary>
    /// Spec 052 Req 5.2, D7: once a newer build runs, the next in-app navigation loads the page it
    /// navigated to from the web host instead of rendering it with the old client.
    /// </summary>
    [Fact]
    public async Task OutdatedClient_NextNavigation_ReloadsThePage()
    {
        var cut = Render<CockpitLayout>();
        var nav = (BunitNavigationManager)Services.GetRequiredService<NavigationManager>();
        var version = Services.GetRequiredService<VersionWatch>();

        await cut.InvokeAsync(() => nav.NavigateTo("runs"));
        nav.History.Should().ContainSingle("a current client navigates in the app");

        version.SetBoot("aaaaaaa");
        version.Report("bbbbbbb");
        await cut.InvokeAsync(() => nav.NavigateTo("work"));

        var reload = nav.History.First();
        reload.Uri.Should().EndWith("/work");
        reload.Options.ForceLoad.Should().BeTrue();
    }

    /// <summary>
    /// Navigating to a new page via NavigationManager automatically closes the sidebar.
    /// bUnit's FakeNavigationManager fires LocationChanged, which CockpitLayout subscribes to.
    /// </summary>
    [Fact]
    public void Navigation_ClosesSidebar()
    {
        var cut = Render<CockpitLayout>();

        // Open sidebar.
        cut.Find(".cockpit-hamburger").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains("cockpit-sidebar is-open", cut.Markup));

        // Navigate — bUnit's NavigationManager fires LocationChanged which should close the sidebar.
        var navManager = Services.GetRequiredService<NavigationManager>();
        // TODO [WARNING]: cut.InvokeAsync return value is not awaited. The LocationChanged event and
        // subsequent InvokeAsync(StateHasChanged) inside HandleLocationChanged may not have been flushed
        // through the render loop by the time WaitForAssertion polls. This is a race condition: the test
        // may pass spuriously in fast environments. Use: await cut.InvokeAsync(() => navManager.NavigateTo("runs"));
        // and then assert directly (without WaitForAssertion) for a deterministic test.
        // TODO [WARNING]: Missing negative case — no test verifies that a LocationChanged event when
        // _sidebarOpen=false does NOT trigger a spurious re-render. The guard `if (_sidebarOpen)` in
        // HandleLocationChanged is not covered by any test in its false branch.
        cut.InvokeAsync(() => navManager.NavigateTo("runs"));

        cut.WaitForAssertion(() =>
            Assert.DoesNotContain("cockpit-sidebar is-open", cut.Markup));
    }

    /// <summary>
    /// Pressing Escape when the sidebar is open closes the sidebar and does NOT fire OnEscapePressed.
    /// This verifies the Escape key priority: sidebar > shortcut help > pages.
    /// </summary>
    [Fact]
    public async Task EscapeKey_ClosesSidebar_WhenOpen_AndDoesNotFireEscapePressed()
    {
        var cut = Render<CockpitLayout>();

        // Track whether OnEscapePressed fires.
        var escapeFired = false;
        cut.Instance.OnEscapePressed += () => escapeFired = true;

        // Open sidebar.
        cut.Find(".cockpit-hamburger").Click();
        cut.WaitForAssertion(() =>
            Assert.Contains("cockpit-sidebar is-open", cut.Markup));

        // Press Escape via the [JSInvokable] handler (same path as the real JS call).
        await cut.InvokeAsync(() => cut.Instance.HandleGlobalKey("Escape"));

        // Sidebar must be closed.
        Assert.DoesNotContain("cockpit-sidebar is-open", cut.Markup);

        // OnEscapePressed must NOT have fired — Escape was consumed by the sidebar.
        Assert.False(escapeFired);
        // TODO [WARNING]: The inverse case is not covered — pressing Escape when the sidebar is already
        // closed should fall through to the shortcut-help branch, or fire OnEscapePressed when shortcut
        // help is also closed. The three-state priority chain (sidebar → shortcut help → pages) has only
        // one state tested here. A regression that causes Escape to stop propagating to pages when the
        // sidebar is closed would not be detected.
    }

    // ── Scroll-to-top on navigation tests (issue #4197) ────────────────────
    // TODO [WARNING]: The tests below use _mockJs.Verify() (Moq) instead of bUnit's
    // JSInterop.VerifyInvoke()/VerifyNotInvoke() as specified in the issue. This is necessary
    // because the class constructor registers Services.AddSingleton<IJSRuntime>(_mockJs.Object),
    // which overrides bUnit's built-in JSInterop in the DI container; calls to JS.InvokeVoidAsync
    // go to _mockJs, not to this.JSInterop. Migrating the class to bUnit's JSInterop would require
    // updating the five existing tests that rely on _mockJs.Setup()/Verify(). Tracked for a
    // follow-up refactor of the test class.

    /// <summary>
    /// Navigating to a different path scrolls .cockpit-body to the top.
    /// </summary>
    [Fact]
    public async Task Navigation_ToAnotherPath_ScrollsBodyToTop()
    {
        var cut = Render<CockpitLayout>();
        var navManager = Services.GetRequiredService<NavigationManager>();

        // Navigate to a different path — path "/runs" differs from the initial "/".
        await cut.InvokeAsync(() => navManager.NavigateTo("/runs"));

        _mockJs.Verify(
            j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "scrollCockpitBodyToTop", It.IsAny<object[]?>()),
            Times.AtLeastOnce,
            "scrollCockpitBodyToTop must be invoked when navigating to a different path");
    }

    /// <summary>
    /// A programmatic query-string-only update on the same path must NOT scroll to top,
    /// so the user is not interrupted while the page rewrites its own URL.
    /// </summary>
    [Fact]
    public async Task Navigation_SamePathQueryFromCode_DoesNotScroll()
    {
        var cut = Render<CockpitLayout>();
        var navManager = Services.GetRequiredService<NavigationManager>();

        // First navigate to /runs so _lastPath is set to "/runs".
        await cut.InvokeAsync(() => navManager.NavigateTo("/runs"));

        // Clear the recorded invocations so the assertion below only covers the second navigation.
        _mockJs.Invocations.Clear();

        // Navigate to the same path with a different query string — must not scroll.
        await cut.InvokeAsync(() => navManager.NavigateTo("/runs?page=2"));

        _mockJs.Verify(
            j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "scrollCockpitBodyToTop", It.IsAny<object[]?>()),
            Times.Never,
            "scrollCockpitBodyToTop must not be invoked when only the query string changes via programmatic navigation");
    }

    /// <summary>
    /// A user-intercepted navigation on the same path (e.g. Settings tree links that stay on
    /// /settings) must scroll to top because <c>IsNavigationIntercepted</c> is true.
    /// bUnit's FakeNavigationManager always fires LocationChanged with IsNavigationIntercepted=false,
    /// so this test invokes HandleLocationChanged directly with a crafted LocationChangedEventArgs.
    /// </summary>
    [Fact]
    public async Task Navigation_SamePathInterceptedLink_ScrollsBodyToTop()
    {
        var cut = Render<CockpitLayout>();
        var navManager = Services.GetRequiredService<NavigationManager>();

        // Navigate to /settings to seed _lastPath = "/settings".
        await cut.InvokeAsync(() => navManager.NavigateTo("/settings"));
        _mockJs.Invocations.Clear();

        // Simulate a user-clicked (intercepted) link whose href resolves to the same path.
        var interceptedArgs = new LocationChangedEventArgs(navManager.Uri, isNavigationIntercepted: true);
        var handler = typeof(CockpitLayout).GetMethod(
            "HandleLocationChanged",
            BindingFlags.NonPublic | BindingFlags.Instance)!;
        await cut.InvokeAsync(() => handler.Invoke(cut.Instance, new object?[] { null, interceptedArgs }));

        _mockJs.Verify(
            j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "scrollCockpitBodyToTop", It.IsAny<object[]?>()),
            Times.AtLeastOnce,
            "scrollCockpitBodyToTop must be invoked for a user-intercepted link even when the path is unchanged");
    }
}
