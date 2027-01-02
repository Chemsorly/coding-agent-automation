using System.Globalization;
using System.Linq.Expressions;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The three dispatch drawers of RepositoryPage, with the real drawer services behind them.
/// </summary>
public partial class RepositoryPageTests
{
    public enum DrawerKind { Issues, PullRequests, Epics }

    public enum DrawerAction { ToggleLabel, ClearLabels, NextPage, PrevPage }

    public enum DispatchAction { Issue, Review, Rework, Epic }

    private const string OpenDrawerSelector = ".dispatch-drawer.open";
    private const string LabelSelector = ".dispatch-drawer.open .drawer-label-filter button.sidebar-label";
    private const string ClearLabelsSelector = ".dispatch-drawer.open .drawer-label-filter button.btn-link";
    private const string PagerSelector = ".dispatch-drawer.open button.btn-page";
    private const string CloseDrawerSelector = ".dispatch-drawer.open button.agent-detail-close";
    private const string ErrorToastSelector = ".agent-toast-stack .status-error .toast-message";

    private static readonly string[] ListedIds = ["7", "8", "9"];

    private static readonly PipelineJobTemplate DrawerTemplate = DefaultTemplate with { DecompositionEnabled = true };

    private readonly Mock<IUiBrowseClient> _browse = ProviderBackedBrowseClient.Empty();
    private readonly Mock<IUiDispatchClient> _dispatch = new();

    public static TheoryData<DrawerKind, DrawerAction> EveryDrawerAction()
    {
        var data = new TheoryData<DrawerKind, DrawerAction>();
        foreach (var drawer in Enum.GetValues<DrawerKind>())
            foreach (var action in Enum.GetValues<DrawerAction>())
                data.Add(drawer, action);
        return data;
    }

    // ── Label filter (the API applies it when it loads a page) ──

    [Theory]
    [InlineData(DrawerKind.Issues)]
    [InlineData(DrawerKind.PullRequests)]
    [InlineData(DrawerKind.Epics)]
    public void SelectingALabel_LoadsPage1OnceWithThatLabel(DrawerKind drawer)
    {
        var cut = RenderWithDrawers();
        Open(cut, drawer);
        ClickNext(cut); // so that page 1 is not the current page
        _browse.Invocations.Clear();

        ClickLabel(cut, "bug");

        Loads(drawer).Should().Equal("1:bug");
    }

    [Theory]
    [InlineData(DrawerKind.Issues)]
    [InlineData(DrawerKind.PullRequests)]
    [InlineData(DrawerKind.Epics)]
    public void SelectingAndDeselectingLabels_LoadsWithTheLabelsThatStaySelected(DrawerKind drawer)
    {
        var cut = RenderWithDrawers();
        Open(cut, drawer);
        _browse.Invocations.Clear();

        ClickLabel(cut, "bug");
        ClickLabel(cut, "ui");
        ClickLabel(cut, "bug");

        Loads(drawer).Should().Equal("1:bug", "1:bug,ui", "1:ui");
    }

    [Theory]
    [InlineData(DrawerKind.Issues)]
    [InlineData(DrawerKind.PullRequests)]
    [InlineData(DrawerKind.Epics)]
    public void ClearingTheLabels_LoadsPage1OnceWithoutLabels(DrawerKind drawer)
    {
        var cut = RenderWithDrawers();
        Open(cut, drawer);
        ClickLabel(cut, "bug");
        ClickNext(cut);
        _browse.Invocations.Clear();

        cut.Find(ClearLabelsSelector).Click();

        Loads(drawer).Should().Equal("1:");
    }

    // ── Paging ──

    [Theory]
    [InlineData(DrawerKind.Issues)]
    [InlineData(DrawerKind.PullRequests)]
    [InlineData(DrawerKind.Epics)]
    public void NextAndPrev_LoadThePageNextToTheCurrentOne(DrawerKind drawer)
    {
        var cut = RenderWithDrawers();
        Open(cut, drawer);
        _browse.Invocations.Clear();

        ClickNext(cut);
        ClickNext(cut);
        ClickPrev(cut);

        Loads(drawer).Should().Equal("2:", "3:", "2:");
    }

    // ── Load errors ──

    [Theory]
    [MemberData(nameof(EveryDrawerAction))]
    public void AFailedPageLoad_ShowsTheError(DrawerKind drawer, DrawerAction action)
    {
        var cut = RenderWithDrawers();
        Open(cut, drawer);
        Prepare(cut, action);
        FailLists("Failed to load: the tracker is down");

        Act(cut, action);

        cut.WaitForAssertion(() =>
            cut.Find(ErrorToastSelector).TextContent.Should().Be("Failed to load: the tracker is down"));
    }

    // ── Dependency check of the issue drawer ──

    [Theory]
    [InlineData(DrawerAction.ToggleLabel, "1:bug")]
    [InlineData(DrawerAction.ClearLabels, "1:")]
    [InlineData(DrawerAction.NextPage, "2:")]
    [InlineData(DrawerAction.PrevPage, "1:")]
    public void AnIssuePageLoad_ChecksTheDependenciesOnce(DrawerAction action, string checkedPage)
    {
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues);
        Prepare(cut, action);
        _browse.Invocations.Clear();

        Act(cut, action);

        ReadinessChecks().Should().Equal(checkedPage);
    }

    [Theory]
    [InlineData(DrawerAction.ToggleLabel)]
    [InlineData(DrawerAction.ClearLabels)]
    [InlineData(DrawerAction.NextPage)]
    [InlineData(DrawerAction.PrevPage)]
    public void AFailedIssuePageLoad_ChecksNoDependencies(DrawerAction action)
    {
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues);
        Prepare(cut, action);
        FailLists("Failed to load issues: boom");
        _browse.Invocations.Clear();

        Act(cut, action);

        Loads(DrawerKind.Issues).Should().HaveCount(1);
        ReadinessChecks().Should().BeEmpty();
    }

    [Fact]
    public void AnIssuePageLoad_ShowsTheReadinessWhenItArrives()
    {
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues); // its own check answers with nothing, so no badge comes from it
        var readiness = new TaskCompletionSource<IReadOnlyDictionary<string, DependencyCheckResult>>();
        SetupReadiness(_ => readiness.Task);
        ClickLabel(cut, "bug");
        cut.FindAll(".drawer-badge-ready").Should().BeEmpty();

        readiness.SetResult(new Dictionary<string, DependencyCheckResult> { ["7"] = new() { IsReady = true, BlockedBy = [], TotalDependencies = 0 } });

        cut.WaitForAssertion(() => cut.FindAll("[data-testid='issue-row-7'] .drawer-badge-ready").Should().HaveCount(1));
    }

    [Fact]
    public async Task AnIssuePageLoad_ShowsTheRowsWhileTheDependencyCheckIsStillPending()
    {
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues);
        var load = new TaskCompletionSource<PagedResult<IssueSummary>>();
        _browse.Setup(b => b.GetIssuesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .Returns(load.Task);
        var readiness = new TaskCompletionSource<IReadOnlyDictionary<string, DependencyCheckResult>>();
        SetupReadiness(_ => readiness.Task);
        _browse.Invocations.Clear();
        var click = cut.FindAll(PagerSelector)[1].ClickAsync(new MouseEventArgs());
        cut.FindAll("[data-testid='issue-row-11']").Should().BeEmpty();

        load.SetResult(PageOf([Issue("11")]));

        cut.WaitForAssertion(() => cut.FindAll("[data-testid='issue-row-11']").Should().HaveCount(1));
        ReadinessChecks().Should().Equal("2:");
        readiness.Task.IsCompleted.Should().BeFalse();
        await click;
    }

    [Fact]
    public void ClosingTheIssueDrawer_CancelsItsPendingDependencyCheck()
    {
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues);
        var token = CancellationToken.None;
        var readiness = new TaskCompletionSource<IReadOnlyDictionary<string, DependencyCheckResult>>();
        SetupReadiness(ct => { token = ct; return readiness.Task; });
        ClickNext(cut);
        token.CanBeCanceled.Should().BeTrue();
        token.IsCancellationRequested.Should().BeFalse();

        cut.Find(CloseDrawerSelector).Click();

        token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task ClosingTheIssueDrawerWhileAPageLoads_ChecksNoDependencies()
    {
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues);
        var load = new TaskCompletionSource<PagedResult<IssueSummary>>();
        _browse.Setup(b => b.GetIssuesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .Returns(load.Task);
        _browse.Invocations.Clear();
        var click = cut.FindAll(PagerSelector)[1].ClickAsync(new MouseEventArgs());
        cut.Find(CloseDrawerSelector).Click();

        load.SetResult(PageOf(ListedIds.Select(Issue)));
        await click;

        Loads(DrawerKind.Issues).Should().HaveCount(1);
        ReadinessChecks().Should().BeEmpty();
    }

    // ── Running and Queued badges ──

    [Theory]
    [InlineData(DrawerKind.Issues, "ip-1", "rp-1", null)]
    [InlineData(DrawerKind.PullRequests, "rp-1", "ip-1", null)]
    [InlineData(DrawerKind.Epics, "ip-1", "rp-1", null)]
    [InlineData(DrawerKind.Epics, "ip-1", "rp-1", "")]
    [InlineData(DrawerKind.Epics, "ip-epic", "ip-1", "ip-epic")]
    public void AnItemWithActiveWork_IsShownAsRunningOrQueued(
        DrawerKind drawer, string providerId, string otherProviderId, string? epicTrackerId)
    {
        _browse.Setup(b => b.GetActiveIssuesAsync(TestTemplateId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new UiActiveIssue("7", providerId, WorkItemStatus.Running),
                new UiActiveIssue("8", providerId, WorkItemStatus.Pending),
                new UiActiveIssue("9", otherProviderId, WorkItemStatus.Running),
            ]);
        var cut = RenderWithDrawers(DefaultProject with { EpicIssueProviderId = epicTrackerId });

        Open(cut, drawer);

        var rowPrefix = drawer switch { DrawerKind.Issues => "issue-row", DrawerKind.PullRequests => "pr-row", _ => "epic-row" };
        string Row(string id) => cut.Find($"[data-testid='{rowPrefix}-{id}']").TextContent;
        Row("7").Should().Contain("Running");
        Row("8").Should().Contain("Queued");
        Row("9").Should().NotContain("Running").And.NotContain("Queued");
    }

    [Theory]
    [InlineData(DrawerKind.Issues)]
    [InlineData(DrawerKind.PullRequests)]
    [InlineData(DrawerKind.Epics)]
    public void OpeningADrawer_RefreshesTheActiveItemsOnce(DrawerKind drawer)
    {
        var cut = RenderWithDrawers();

        Open(cut, drawer);

        _browse.Verify(b => b.GetActiveIssuesAsync(TestTemplateId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(DrawerKind.Issues, false)]
    [InlineData(DrawerKind.Issues, true)]
    [InlineData(DrawerKind.PullRequests, false)]
    [InlineData(DrawerKind.PullRequests, true)]
    [InlineData(DrawerKind.Epics, false)]
    [InlineData(DrawerKind.Epics, true)]
    public void ADrawerWhoseRefreshFails_StillOpens(DrawerKind drawer, bool timedOut)
    {
        Exception failure = timedOut ? new TaskCanceledException("timed out") : new HttpRequestException("the API is down");
        _browse.Setup(b => b.GetActiveIssuesAsync(TestTemplateId, It.IsAny<CancellationToken>())).ThrowsAsync(failure);
        var cut = RenderWithDrawers();

        Open(cut, drawer);

        cut.FindAll(OpenDrawerSelector).Should().HaveCount(1);
        cut.FindAll(ErrorToastSelector).Should().BeEmpty();
        _browse.Verify(b => b.GetActiveIssuesAsync(TestTemplateId, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Start Rework (pull request drawer) ──

    [Fact]
    public void ReworkButtonOfThePrDrawer_DispatchesARework_AndShowsTheApisRefusal()
    {
        _dispatch.Setup(d => d.DispatchPullRequestReworkAsync(TestTemplateId, 8, CancellationToken.None))
            .ThrowsAsync(new InvalidOperationException("PR #8 already has queued or running work."));
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.PullRequests);

        cut.Find("[data-testid='pr-row-8']").Click();
        cut.Find("[data-testid='dispatch-pr-rework-btn']").Click();

        cut.WaitForElement(ErrorToastSelector).TextContent.Should().Be("PR #8 already has queued or running work.");
        _dispatch.Verify(d => d.DispatchPullRequestReworkAsync(TestTemplateId, 8, CancellationToken.None), Times.Once);
        _dispatch.VerifyNoOtherCalls();
    }

    // ── Messages after a dispatch ──

    [Theory]
    [InlineData(DispatchAction.Issue)]
    [InlineData(DispatchAction.Review)]
    [InlineData(DispatchAction.Rework)]
    [InlineData(DispatchAction.Epic)]
    public void ASuccessfulDispatch_ShowsTheMessageOfTheService(DispatchAction action)
    {
        _dispatch.Setup(DispatchCall(action)).ReturnsAsync($"⏳ Queued by {action}");
        var cut = RenderWithDrawers(time: new FakeTimeProvider());

        Dispatch(cut, action);

        SuccessToasts(cut).Should().Equal($"⏳ Queued by {action}");
        ErrorToasts(cut).Should().BeEmpty();
        _dispatch.Verify(DispatchCall(action), Times.Once);
        _dispatch.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(DispatchAction.Issue)]
    [InlineData(DispatchAction.Review)]
    [InlineData(DispatchAction.Rework)]
    [InlineData(DispatchAction.Epic)]
    public void AFailedDispatchAfterASuccessfulOne_ShowsTheErrorAndNoSuccessMessage(DispatchAction action)
    {
        var second = new TaskCompletionSource<string>();
        _dispatch.SetupSequence(DispatchCall(action))
            .ReturnsAsync("Queued.")
            .Returns(second.Task);
        var cut = RenderWithDrawers(time: new FakeTimeProvider()); // the success message does not fade on its own
        Dispatch(cut, action);
        SuccessToasts(cut).Should().Equal("Queued.");

        Dispatch(cut, action);
        SuccessToasts(cut).Should().BeEmpty(); // already while the second dispatch is pending
        second.SetException(new InvalidOperationException("already running"));

        cut.WaitForAssertion(() => ErrorToasts(cut).Should().Equal("already running"));
        SuccessToasts(cut).Should().BeEmpty();
    }

    // ── Helpers ──

    /// <summary>
    /// Renders the page with the real drawer services. They are registered after the mocks of
    /// <see cref="RegisterServices"/>, so they win, and as singletons, as DispatchDrawers is one there.
    /// </summary>
    private IRenderedComponent<RepositoryPage> RenderWithDrawers(PipelineProject? project = null, TimeProvider? time = null)
    {
        SetupLists();
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        RegisterServices(SetupConfigClient(MakePage(DrawerTemplate, project)), SetupSettingsClient(), time: time);
        Services.AddSingleton(_browse.Object);
        Services.AddSingleton(_dispatch.Object);
        Services.AddSingleton<IIssueDrawerService, IssueDrawerService>();
        Services.AddSingleton<IPrReviewDrawerService, PrReviewDrawerService>();
        Services.AddSingleton<IEpicDrawerService, EpicDrawerService>();

        return Render<RepositoryPage>(p => p.Add(x => x.TemplateId, TestTemplateId));
    }

    private void SetupLists()
    {
        _browse.Setup(b => b.GetIssuesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf(ListedIds.Select(Issue)));
        _browse.Setup(b => b.GetPullRequestsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf(ListedIds.Select(PullRequest)));
        _browse.Setup(b => b.GetEpicsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf(ListedIds.Select(Issue)));
        _browse.Setup(b => b.GetLabelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["bug", "ui"]);
        _browse.Setup(b => b.GetEpicLabelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["bug", "ui"]);
    }

    private void FailLists(string message)
    {
        var failure = new InvalidOperationException(message);
        _browse.Setup(b => b.GetIssuesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        _browse.Setup(b => b.GetPullRequestsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        _browse.Setup(b => b.GetEpicsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
    }

    private void SetupReadiness(Func<CancellationToken, Task<IReadOnlyDictionary<string, DependencyCheckResult>>> answer) =>
        _browse.Setup(b => b.GetIssueReadinessAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, int _, IReadOnlyList<string>? _, CancellationToken ct) => answer(ct));

    // A page with more behind it, so that the pager is shown.
    private static PagedResult<T> PageOf<T>(IEnumerable<T> items) =>
        new() { Items = items.ToList(), Page = 1, PageSize = 15, HasMore = true };

    private static IssueSummary Issue(string id) => new() { Identifier = id, Title = $"Item {id}", Labels = [] };

    private static PullRequestSummary PullRequest(string id) => new()
    {
        Number = int.Parse(id, CultureInfo.InvariantCulture),
        Identifier = id,
        Title = $"Item {id}",
        Description = "",
        Labels = [],
        BranchName = "feature",
        TargetBranch = "main",
        Url = "",
        IsDraft = false,
    };

    private static void Open(IRenderedComponent<RepositoryPage> cut, DrawerKind drawer)
    {
        var button = drawer switch
        {
            DrawerKind.Issues => "browse-issues-btn",
            DrawerKind.PullRequests => "browse-prs-btn",
            _ => "browse-epics-btn",
        };
        cut.Find($"[data-testid='{button}']").Click();
        cut.WaitForElement(LabelSelector);
    }

    // Dispatches item 8. The issue and epic drawers close after a success and are opened again for the next
    // dispatch; the pull request drawer stays open.
    private static void Dispatch(IRenderedComponent<RepositoryPage> cut, DispatchAction action)
    {
        var (drawer, row, button) = action switch
        {
            DispatchAction.Issue => (DrawerKind.Issues, "issue-row-8", "dispatch-issue-btn"),
            DispatchAction.Review => (DrawerKind.PullRequests, "pr-row-8", "dispatch-pr-btn"),
            DispatchAction.Rework => (DrawerKind.PullRequests, "pr-row-8", "dispatch-pr-rework-btn"),
            _ => (DrawerKind.Epics, "epic-row-8", "dispatch-epic-btn"),
        };
        if (cut.FindAll(OpenDrawerSelector).Count == 0) Open(cut, drawer);
        cut.Find($"[data-testid='{row}']").Click();
        cut.Find($"[data-testid='{button}']").Click();
    }

    private static Expression<Func<IUiDispatchClient, Task<string>>> DispatchCall(DispatchAction action) => action switch
    {
        DispatchAction.Issue => d => d.DispatchIssueAsync(TestTemplateId, "8", CancellationToken.None),
        DispatchAction.Review => d => d.DispatchPullRequestAsync(TestTemplateId, 8, CancellationToken.None),
        DispatchAction.Rework => d => d.DispatchPullRequestReworkAsync(TestTemplateId, 8, CancellationToken.None),
        _ => d => d.DispatchEpicAsync(TestTemplateId, "8", CancellationToken.None),
    };

    private static void ClickLabel(IRenderedComponent<RepositoryPage> cut, string label) =>
        cut.FindAll(LabelSelector).Single(b => b.TextContent.Trim() == label).Click();

    private static void ClickPrev(IRenderedComponent<RepositoryPage> cut) => cut.FindAll(PagerSelector)[0].Click();

    private static void ClickNext(IRenderedComponent<RepositoryPage> cut) => cut.FindAll(PagerSelector)[1].Click();

    // Brings the open drawer into the state the action starts from.
    private static void Prepare(IRenderedComponent<RepositoryPage> cut, DrawerAction action)
    {
        if (action == DrawerAction.ClearLabels) ClickLabel(cut, "bug");
        if (action == DrawerAction.PrevPage) ClickNext(cut);
    }

    private static void Act(IRenderedComponent<RepositoryPage> cut, DrawerAction action)
    {
        switch (action)
        {
            case DrawerAction.ToggleLabel: ClickLabel(cut, "bug"); break;
            case DrawerAction.ClearLabels: cut.Find(ClearLabelsSelector).Click(); break;
            case DrawerAction.NextPage: ClickNext(cut); break;
            default: ClickPrev(cut); break;
        }
    }

    private IReadOnlyList<string> Loads(DrawerKind drawer) => PagedCalls(drawer switch
    {
        DrawerKind.Issues => nameof(IUiBrowseClient.GetIssuesAsync),
        DrawerKind.PullRequests => nameof(IUiBrowseClient.GetPullRequestsAsync),
        _ => nameof(IUiBrowseClient.GetEpicsAsync),
    });

    private IReadOnlyList<string> ReadinessChecks() => PagedCalls(nameof(IUiBrowseClient.GetIssueReadinessAsync));

    // Every call of one of the paged browse methods, as "page:labels".
    private IReadOnlyList<string> PagedCalls(string method) => _browse.Invocations
        .Where(i => i.Method.Name == method)
        .Select(i => $"{i.Arguments[1]}:{string.Join(",", (IReadOnlyList<string>?)i.Arguments[2] ?? [])}")
        .ToList();
}
