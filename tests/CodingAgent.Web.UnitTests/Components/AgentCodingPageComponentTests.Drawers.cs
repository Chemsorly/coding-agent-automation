using System.Globalization;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The three dispatch drawers of the Pipelines page, with the real drawer services behind them.
/// Modelled on <see cref="RepositoryPageTests.Drawers"/>.
/// </summary>
public partial class AgentCodingPageComponentTests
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

    private static readonly string[] DrawerListedIds = ["7", "8", "9"];
    private const string DrawerTemplateId = "t-1";

    public static TheoryData<DrawerKind, DrawerAction> EveryDrawerAction()
    {
        var data = new TheoryData<DrawerKind, DrawerAction>();
        foreach (var drawer in Enum.GetValues<DrawerKind>())
            foreach (var action in Enum.GetValues<DrawerAction>())
                data.Add(drawer, action);
        return data;
    }

    private IRenderedComponent<AgentCoding> RenderWithDrawers(PipelineProject? project = null)
    {
        _browse.Setup(b => b.GetIssuesAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf(DrawerListedIds.Select(Issue)));
        _browse.Setup(b => b.GetPullRequestsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf(DrawerListedIds.Select(PullRequest)));
        _browse.Setup(b => b.GetEpicsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PageOf(DrawerListedIds.Select(Issue)));
        _browse.Setup(b => b.GetLabelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["bug", "ui"]);
        _browse.Setup(b => b.GetEpicLabelsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(["bug", "ui"]);
        _browse.Setup(b => b.GetIssueReadinessAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, DependencyCheckResult>());
        _browse.Setup(b => b.GetActiveIssuesAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _mockProjectStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([project ?? new PipelineProject
            {
                Id = "proj-1",
                Name = "Project",
                Enabled = true,
                TemplateIds = [DrawerTemplateId],
            }]);
        _mockProjectStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new PipelineJobTemplate
                {
                    Id = DrawerTemplateId,
                    Name = "DotNet Repo",
                    IssueProviderId = "ip-1",
                    RepoProviderId = "rp-1",
                    Enabled = true,
                    ReviewEnabled = true,
                    DecompositionEnabled = true,
                },
            ]);

        return Render<AgentCoding>();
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

    private static void Open(IRenderedComponent<AgentCoding> cut, DrawerKind drawer)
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

    private static void ClickLabel(IRenderedComponent<AgentCoding> cut, string label) =>
        cut.FindAll(LabelSelector).Single(b => b.TextContent.Trim() == label).Click();

    private static void ClickPrev(IRenderedComponent<AgentCoding> cut) => cut.FindAll(PagerSelector)[0].Click();

    private static void ClickNext(IRenderedComponent<AgentCoding> cut) => cut.FindAll(PagerSelector)[1].Click();

    private static void Prepare(IRenderedComponent<AgentCoding> cut, DrawerAction action)
    {
        if (action == DrawerAction.ClearLabels) ClickLabel(cut, "bug");
        if (action == DrawerAction.PrevPage) ClickNext(cut);
    }

    private static void Act(IRenderedComponent<AgentCoding> cut, DrawerAction action)
    {
        switch (action)
        {
            case DrawerAction.ToggleLabel: ClickLabel(cut, "bug"); break;
            case DrawerAction.ClearLabels: cut.Find(ClearLabelsSelector).Click(); break;
            case DrawerAction.NextPage: ClickNext(cut); break;
            default: ClickPrev(cut); break;
        }
    }

    private IReadOnlyList<string> DrawerLoads(DrawerKind drawer) => PagedCalls(drawer switch
    {
        DrawerKind.Issues => nameof(IUiBrowseClient.GetIssuesAsync),
        DrawerKind.PullRequests => nameof(IUiBrowseClient.GetPullRequestsAsync),
        _ => nameof(IUiBrowseClient.GetEpicsAsync),
    });

    private IReadOnlyList<string> ReadinessChecks() => PagedCalls(nameof(IUiBrowseClient.GetIssueReadinessAsync));

    private IReadOnlyList<string> PagedCalls(string method) => _browse.Invocations
        .Where(i => i.Method.Name == method)
        .Select(i => $"{i.Arguments[1]}:{string.Join(",", (IReadOnlyList<string>?)i.Arguments[2] ?? [])}")
        .ToList();


    // ── Denied dispatch keeps the drawer's dispatching flag false ──

    [Theory]
    [InlineData(DrawerKind.Issues)]
    [InlineData(DrawerKind.PullRequests)]
    [InlineData(DrawerKind.Epics)]
    public async Task AccessDeniedDispatch_LeavesTheDrawersDispatchingFlagFalse(DrawerKind drawer)
    {
        Services.AddTestAccess(TestAccess.Scoped(("proj-1", AccessRole.ReadOnly)));
        var cut = RenderWithDrawers();
        Open(cut, drawer);
        var pageService = Services.GetRequiredService<AgentCodingPageService>();
        var issue = Issue("7");
        var pr = PullRequest("7");

        if (drawer == DrawerKind.Issues)
        {
            await cut.InvokeAsync(() => cut.FindComponent<IssueDispatchDrawer>().Instance.OnDispatch.InvokeAsync(issue));
            pageService.IssueDrawerDispatching.Should().BeFalse();
        }
        else if (drawer == DrawerKind.PullRequests)
        {
            var component = cut.FindComponent<PrDispatchDrawer>().Instance;
            await cut.InvokeAsync(() => component.OnDispatch.InvokeAsync(pr));
            pageService.PrDrawerDispatching.Should().BeFalse();
            await cut.InvokeAsync(() => component.OnDispatchRework.InvokeAsync(pr));
            pageService.PrDrawerDispatching.Should().BeFalse();
        }
        else
        {
            await cut.InvokeAsync(() => cut.FindComponent<EpicDispatchDrawer>().Instance.OnDispatch.InvokeAsync(issue));
            pageService.EpicDrawerDispatching.Should().BeFalse();
        }

        cut.WaitForAssertion(() => cut.Find(ErrorToastSelector).TextContent.Should().Be(AccessDeniedException.UserMessage));
    }

    // ── Unexpected dispatch exceptions ──

    [Fact]
    public void AnUnexpectedIssueDispatchException_ShowsThePagesMessage()
    {
        var state = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));
        var template = new PipelineJobTemplate { Id = DrawerTemplateId, Name = "DotNet Repo", IssueProviderId = "ip-1", RepoProviderId = "rp-1", Enabled = true };
        state.Template = template;
        state.Items = [Issue("7")];
        state.Labels = ["bug", "ui"];
        var issueDrawer = new Mock<IIssueDrawerService>();
        issueDrawer.Setup(s => s.DrawerState).Returns(state);
        issueDrawer.Setup(s => s.DrawerReadiness).Returns(new Dictionary<string, DependencyCheckResult>());
        issueDrawer.Setup(s => s.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        issueDrawer.Setup(s => s.OpenIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback<TemplateId, IReadOnlyList<PipelineJobTemplate>, Func<Task>?>((_, templates, _) =>
            {
                state.Template = templates.First();
                state.IsOpen = true;
            })
            .ReturnsAsync((string?)null);
        issueDrawer.Setup(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        Services.AddSingleton(issueDrawer.Object);

        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues);
        cut.Find("[data-testid='issue-row-7']").Click();
        cut.Find("[data-testid='dispatch-issue-btn']").Click();

        cut.WaitForAssertion(() => cut.Find(ErrorToastSelector).TextContent.Should().Be("Dispatch failed: boom"));
    }

    // ── Label filter ──

    [Theory]
    [InlineData(DrawerKind.Issues)]
    [InlineData(DrawerKind.PullRequests)]
    [InlineData(DrawerKind.Epics)]
    public void SelectingALabel_LoadsPage1OnceWithThatLabel(DrawerKind drawer)
    {
        var cut = RenderWithDrawers();
        Open(cut, drawer);
        ClickNext(cut);
        _browse.Invocations.Clear();

        ClickLabel(cut, "bug");

        DrawerLoads(drawer).Should().Equal("1:bug");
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

        DrawerLoads(drawer).Should().Equal("1:bug", "1:bug,ui", "1:ui");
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

        DrawerLoads(drawer).Should().Equal("1:");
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

        DrawerLoads(drawer).Should().Equal("2:", "3:", "2:");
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

        DrawerLoads(DrawerKind.Issues).Should().HaveCount(1);
        ReadinessChecks().Should().BeEmpty();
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
        Services.GetRequiredService<AgentCodingPageService>().IsIssueDrawerOpen.Should().BeFalse();
    }

    [Fact]
    public void AnIssuePageLoad_ShowsTheReadinessWhenItArrives()
    {
        var cut = RenderWithDrawers();
        Open(cut, DrawerKind.Issues);
        var readiness = new TaskCompletionSource<IReadOnlyDictionary<string, DependencyCheckResult>>();
        SetupReadiness(_ => readiness.Task);
        ClickLabel(cut, "bug");
        cut.FindAll(".drawer-badge-ready").Should().BeEmpty();

        readiness.SetResult(new Dictionary<string, DependencyCheckResult> { ["7"] = new() { IsReady = true, BlockedBy = [], TotalDependencies = 0 } });

        cut.WaitForAssertion(() => cut.FindAll("[data-testid='issue-row-7'] .drawer-badge-ready").Should().HaveCount(1));
    }

    // ── Badges ──

    [Theory]
    [InlineData(DrawerKind.Issues, "ip-1", "rp-1", null)]
    [InlineData(DrawerKind.PullRequests, "rp-1", "ip-1", null)]
    [InlineData(DrawerKind.Epics, "ip-1", "rp-1", null)]
    [InlineData(DrawerKind.Epics, "ip-1", "rp-1", "")]
    [InlineData(DrawerKind.Epics, "ip-epic", "ip-1", "ip-epic")]
    public void AnItemWithActiveWork_IsShownAsRunningOrQueued(
        DrawerKind drawer, string providerId, string otherProviderId, string? epicTrackerId)
    {
        var cut = RenderWithDrawers(new PipelineProject
        {
            Id = "proj-1",
            Name = "Project",
            Enabled = true,
            TemplateIds = [DrawerTemplateId],
            EpicIssueProviderId = epicTrackerId,
        });
        _browse.Setup(b => b.GetActiveIssuesAsync(DrawerTemplateId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new UiActiveIssue("7", providerId, WorkItemStatus.Running),
                new UiActiveIssue("8", providerId, WorkItemStatus.Pending),
                new UiActiveIssue("9", otherProviderId, WorkItemStatus.Running),
            ]);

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

        _browse.Verify(b => b.GetActiveIssuesAsync(DrawerTemplateId, It.IsAny<CancellationToken>()), Times.Once);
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
        var cut = RenderWithDrawers();
        _browse.Setup(b => b.GetActiveIssuesAsync(DrawerTemplateId, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        Open(cut, drawer);

        cut.FindAll(OpenDrawerSelector).Should().HaveCount(1);
        cut.FindAll(ErrorToastSelector).Should().BeEmpty();
        _browse.Verify(b => b.GetActiveIssuesAsync(DrawerTemplateId, It.IsAny<CancellationToken>()), Times.Once);
    }
}
