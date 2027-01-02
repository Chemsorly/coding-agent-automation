using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Services;
using CodingAgent.Web.UnitTests.Auth;
using Moq;

namespace CodingAgent.Web.UnitTests.Services;

public class DispatchDrawerCoordinatorTests
{
    private readonly Mock<IIssueDrawerService> _issue = new();
    private readonly Mock<IPrReviewDrawerService> _pr = new();
    private readonly Mock<IEpicDrawerService> _epic = new();
    private readonly DrawerStateService<IssueSummary> _issueState;
    private readonly DrawerStateService<PullRequestSummary> _prState;
    private readonly DrawerStateService<IssueSummary> _epicState;
    private readonly DispatchDrawerCoordinator _coordinator;

    private static readonly PipelineJobTemplate Template = new()
    {
        Id = "t-1",
        Name = "Test",
        IssueProviderId = "ip-1",
        RepoProviderId = "rp-1",
        Enabled = true,
    };

    public DispatchDrawerCoordinatorTests()
    {
        _issueState = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));
        _prState = new DrawerStateService<PullRequestSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));
        _epicState = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));

        _issue.Setup(s => s.DrawerState).Returns(_issueState);
        _issue.Setup(s => s.DrawerReadiness).Returns(new Dictionary<string, DependencyCheckResult>());
        _issue.Setup(s => s.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _pr.Setup(s => s.DrawerState).Returns(_prState);
        _epic.Setup(s => s.DrawerState).Returns(_epicState);

        var (_, guard) = TestAccess.Create();
        _coordinator = new DispatchDrawerCoordinator(
            new DispatchDrawers(_issue.Object, _pr.Object, _epic.Object), guard);
    }

    private static IssueSummary Issue(string id = "7") => new() { Identifier = id, Title = "Issue", Labels = [] };

    private static PullRequestSummary Pr(int number = 5) => new()
    {
        Number = number,
        Identifier = number.ToString(System.Globalization.CultureInfo.InvariantCulture),
        Title = "PR",
        Description = "",
        Labels = [],
        BranchName = "feature",
        TargetBranch = "main",
        Url = "",
        IsDraft = false,
    };

    // ── Open / switch refresh ──

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task OpeningADrawer_RefreshesTheActiveItemsFirst(string drawer)
    {
        var order = new List<string>();
        _issue.Setup(s => s.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("refresh"))
            .Returns(Task.CompletedTask);
        _issue.Setup(s => s.OpenIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open")).ReturnsAsync((string?)null);
        _pr.Setup(s => s.OpenPrDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open")).ReturnsAsync((string?)null);
        _epic.Setup(s => s.OpenEpicDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open")).ReturnsAsync((string?)null);

        await Open(drawer);

        order.Should().Equal("refresh", "open");
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task WhenTheRefreshFails_TheDrawerStillOpensAndKeepsItsAnswer(string drawer)
    {
        _issue.Setup(s => s.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("the API is down"));
        _issue.Setup(s => s.OpenIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync("the drawer's answer");
        _pr.Setup(s => s.OpenPrDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync("the drawer's answer");
        _epic.Setup(s => s.OpenEpicDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync("the drawer's answer");

        var error = await Open(drawer);

        error.Should().Be("the drawer's answer");
    }

    [Fact]
    public async Task OpeningADrawerForAMissingTemplate_DoesNotRefreshActiveItems()
    {
        _issue.Setup(s => s.OpenIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync((string?)null);

        await _coordinator.OpenIssueDrawerAsync(new TemplateId("missing"), [Template]);

        _issue.Verify(s => s.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private Task<string?> Open(string drawer) => drawer switch
    {
        "issue" => _coordinator.OpenIssueDrawerAsync(new TemplateId("t-1"), [Template]),
        "pr" => _coordinator.OpenPrDrawerAsync(new TemplateId("t-1"), [Template]),
        _ => _coordinator.OpenEpicDrawerAsync(new TemplateId("t-1"), [Template]),
    };

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task SwitchingADrawer_RefreshesTheActiveItemsFirst(string drawer)
    {
        var order = new List<string>();
        _issue.Setup(s => s.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()))
            .Callback(() => order.Add("refresh"))
            .Returns(Task.CompletedTask);
        _issue.Setup(s => s.SwitchToIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open")).ReturnsAsync((string?)null);
        _pr.Setup(s => s.SwitchToPrDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open")).ReturnsAsync((string?)null);
        _epic.Setup(s => s.SwitchToEpicDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open")).ReturnsAsync((string?)null);

        await Switch(drawer);

        order.Should().Equal("refresh", "open");
    }

    private Task<string?> Switch(string drawer) => drawer switch
    {
        "issue" => _coordinator.SwitchToIssueDrawerAsync(new TemplateId("t-1"), [Template]),
        "pr" => _coordinator.SwitchToPrDrawerAsync(new TemplateId("t-1"), [Template]),
        _ => _coordinator.SwitchToEpicDrawerAsync(new TemplateId("t-1"), [Template]),
    };

    // ── Paging and labels ──

    [Fact]
    public async Task IssueNextPage_AtTheEndOfTheList_LoadsNothing()
    {
        _issueState.Template = Template;
        _issueState.HasMore = false;

        (await _coordinator.DrawerNextPageAsync()).Should().BeNull();
        _issue.Verify(s => s.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task IssueNextPage_WithMore_LoadsTheNextPageWithTheDrawersTemplate()
    {
        _issueState.Template = Template;
        _issueState.Page = 2;
        _issueState.HasMore = true;
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 3)).ReturnsAsync((string?)null);

        (await _coordinator.DrawerNextPageAsync()).Should().BeNull();
        _issue.Verify(s => s.LoadDrawerIssuesPageAsync(Template, 3), Times.Once);
    }

    [Fact]
    public async Task IssuePrevPage_OnPage1_LoadsNothing()
    {
        _issueState.Template = Template;
        _issueState.Page = 1;

        (await _coordinator.DrawerPrevPageAsync()).Should().BeNull();
        _issue.Verify(s => s.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task IssuePrevPage_AfterPage1_LoadsThePreviousPage()
    {
        _issueState.Template = Template;
        _issueState.Page = 2;
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 1)).ReturnsAsync((string?)null);

        (await _coordinator.DrawerPrevPageAsync()).Should().BeNull();
        _issue.Verify(s => s.LoadDrawerIssuesPageAsync(Template, 1), Times.Once);
    }

    [Fact]
    public async Task IssueLabelToggle_WithoutAnOpenDrawer_DoesNothing()
    {
        (await _coordinator.DrawerToggleLabelAsync("bug")).Should().BeNull();
        _issueState.SelectedLabels.Should().BeEmpty();
        _issue.Verify(s => s.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task IssueLabelToggle_WithAnOpenDrawer_TogglesAndLoadsPage1()
    {
        _issueState.Template = Template;
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 1)).ReturnsAsync((string?)null);

        (await _coordinator.DrawerToggleLabelAsync("bug")).Should().BeNull();
        (await _coordinator.DrawerClearLabelsAsync()).Should().BeNull();

        _issueState.SelectedLabels.Should().BeEmpty();
        _issue.Verify(s => s.LoadDrawerIssuesPageAsync(Template, 1), Times.Exactly(2));
    }

    [Theory]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task PrAndEpicPaging_UseTheDrawersTemplateAndItsBoundaries(string drawer)
    {
        var statePr = _prState;
        var stateEpic = _epicState;
        if (drawer == "pr")
        {
            statePr.Template = Template;
            statePr.Page = 2;
            statePr.HasMore = true;
            _pr.Setup(s => s.LoadPrDrawerPageAsync(Template, 3)).ReturnsAsync((string?)null);
        }
        else
        {
            stateEpic.Template = Template;
            stateEpic.Page = 2;
            stateEpic.HasMore = true;
            _epic.Setup(s => s.LoadEpicDrawerIssuesAsync(Template, 3)).ReturnsAsync((string?)null);
        }

        if (drawer == "pr")
        {
            (await _coordinator.PrDrawerNextPageAsync()).Should().BeNull();
            _pr.Verify(s => s.LoadPrDrawerPageAsync(Template, 3), Times.Once);
            statePr.Page = 1;
            (await _coordinator.PrDrawerPrevPageAsync()).Should().BeNull();
            _pr.Verify(s => s.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), 1), Times.Never);
        }
        else
        {
            (await _coordinator.EpicDrawerNextPageAsync()).Should().BeNull();
            _epic.Verify(s => s.LoadEpicDrawerIssuesAsync(Template, 3), Times.Once);
            stateEpic.Page = 1;
            (await _coordinator.EpicDrawerPrevPageAsync()).Should().BeNull();
            _epic.Verify(s => s.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), 1), Times.Never);
        }
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task LabelMethods_RejectANullLabel(string drawer)
    {
        Func<Task> act = drawer switch
        {
            "issue" => () => _coordinator.DrawerToggleLabelAsync(null!),
            "pr" => () => _coordinator.PrDrawerToggleLabelAsync(null!),
            _ => () => _coordinator.EpicDrawerToggleLabelAsync(null!),
        };
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    // ── Dependency check ──

    [Fact]
    public async Task ASuccessfulIssueLoad_StartsTheDependencyCheckWithTheDrawersToken()
    {
        _issueState.Template = Template;
        _issueState.Page = 1;
        _issueState.HasMore = true;
        Action onProgress = () => { };
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 2)).ReturnsAsync((string?)null);

        await _coordinator.DrawerNextPageAsync(onProgress);

        _issue.Verify(s => s.CheckDrawerDependenciesAsync(
            Template, onProgress, _issueState.CancellationToken), Times.Once);
    }

    [Fact]
    public async Task AFailedIssueLoad_StartsNoDependencyCheck()
    {
        _issueState.Template = Template;
        _issueState.HasMore = true;
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 2)).ReturnsAsync("load failed");

        (await _coordinator.DrawerNextPageAsync()).Should().Be("load failed");
        _issue.Verify(s => s.CheckDrawerDependenciesAsync(
            It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnIssueLoadWhoseDrawerClosedMeanwhile_StartsNoDependencyCheck()
    {
        _issueState.Template = Template;
        _issueState.HasMore = true;
        var load = new TaskCompletionSource<string?>();
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 2)).Returns(load.Task);

        var loading = _coordinator.DrawerNextPageAsync();
        _issueState.Template = null;
        load.SetResult(null);
        (await loading).Should().BeNull();

        _issue.Verify(s => s.CheckDrawerDependenciesAsync(
            It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnIssueLoadThatAnotherTemplatesOpenReplaced_StartsNoDependencyCheck()
    {
        var other = Template with { Id = "t-2" };
        _issueState.Template = Template;
        _issueState.HasMore = true;
        var load = new TaskCompletionSource<string?>();
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 2)).Returns(load.Task);

        var loading = _coordinator.DrawerNextPageAsync();
        _issueState.Template = other;
        load.SetResult(null);
        (await loading).Should().BeNull();

        _issue.Verify(s => s.CheckDrawerDependenciesAsync(
            It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnIssueLoadWhoseDrawerClosedAndReopenedOnTheSameTemplate_StartsNoDependencyCheck()
    {
        _issueState.Template = Template;
        _issueState.HasMore = true;
        var load = new TaskCompletionSource<string?>();
        _issue.Setup(s => s.LoadDrawerIssuesPageAsync(Template, 2)).Returns(load.Task);

        var loading = _coordinator.DrawerNextPageAsync();
        _issueState.Close();
        await _issueState.OpenAsync(Template, null);
        load.SetResult(null);
        (await loading).Should().BeNull();

        _issueState.Template.Should().Be(Template);
        _issue.Verify(s => s.CheckDrawerDependenciesAsync(
            It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CheckDrawerDependencies_IgnoresCancellation()
    {
        _issueState.Template = Template;
        _issue.Setup(s => s.CheckDrawerDependenciesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var act = () => _coordinator.CheckDrawerDependenciesAsync(() => { });

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task CheckDrawerDependencies_WithoutATemplate_DoesNothing()
    {
        await _coordinator.CheckDrawerDependenciesAsync(() => { });

        _issue.Verify(s => s.CheckDrawerDependenciesAsync(
            It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Badges ──

    [Fact]
    public void IssueAndPrBadges_UseTheirDrawersTrackers()
    {
        _issueState.Template = Template;
        _prState.Template = Template;
        _issue.Setup(s => s.GetIssueWorkItemStatus((IssueIdentifier)"7", (ProviderConfigId)"ip-1"))
            .Returns(WorkItemStatus.Running);
        _issue.Setup(s => s.GetIssueWorkItemStatus((IssueIdentifier)"7", (ProviderConfigId)"rp-1"))
            .Returns(WorkItemStatus.Pending);

        _coordinator.GetIssueProcessingStatus("7").Should().Be(WorkItemStatus.Running);
        _coordinator.GetPrProcessingStatus("7").Should().Be(WorkItemStatus.Pending);
    }

    [Theory]
    [InlineData(null, "ip-1")]
    [InlineData("", "ip-1")]
    [InlineData("ip-epic", "ip-epic")]
    public void EpicBadge_UsesTheProjectsEpicTrackerOtherwiseTheTemplatesOwn(string? projectEpicTracker, string expectedProvider)
    {
        _epicState.Template = Template;
        _issue.Setup(s => s.GetIssueWorkItemStatus((IssueIdentifier)"7", (ProviderConfigId)expectedProvider))
            .Returns(WorkItemStatus.Running);

        _coordinator.GetEpicProcessingStatus("7", projectEpicTracker).Should().Be(WorkItemStatus.Running);
        _issue.Verify(s => s.GetIssueWorkItemStatus(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>()), Times.Once);
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public void BadgeLookup_RejectsANullIdentifier(string drawer)
    {
        Action act = drawer switch
        {
            "issue" => () => _coordinator.GetIssueProcessingStatus(null!),
            "pr" => () => _coordinator.GetPrProcessingStatus(null!),
            _ => () => _coordinator.GetEpicProcessingStatus(null!, null),
        };
        act.Should().Throw<ArgumentNullException>();
    }

    // ── Dispatch ──

    [Theory]
    [InlineData("issue", "Dispatch failed")]
    [InlineData("pr", "Failed to dispatch PR review")]
    [InlineData("rework", "Failed to dispatch PR rework")]
    [InlineData("epic", "Dispatch failed")]
    public async Task AnUnexpectedDispatchException_IsReturnedWithThePagesText(string drawer, string prefix)
    {
        var boom = new InvalidOperationException("boom");
        _issue.Setup(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>())).ThrowsAsync(boom);
        _pr.Setup(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>())).ThrowsAsync(boom);
        _pr.Setup(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>())).ThrowsAsync(boom);
        _epic.Setup(s => s.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>())).ThrowsAsync(boom);

        var (success, error, message) = await Dispatch(drawer);

        success.Should().BeFalse();
        error.Should().Be($"{prefix}: boom");
        message.Should().BeNull();
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("rework")]
    [InlineData("epic")]
    public async Task ADispatchWithoutATemplate_StillReachesTheDrawerService(string drawer)
    {
        // The drawer answers "No template selected..." itself; the coordinator must not short-circuit it.
        _issue.Setup(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()))
            .ReturnsAsync((false, "No template selected. Please select a template first.", null));
        _pr.Setup(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()))
            .ReturnsAsync((false, "No template selected. Please select a template first.", null));
        _pr.Setup(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()))
            .ReturnsAsync((false, "No template selected. Please select a template first.", null));
        _epic.Setup(s => s.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>()))
            .ReturnsAsync((false, "No template selected. Please select a template first.", null));

        var (success, error, _) = await Dispatch(drawer);

        success.Should().BeFalse();
        error.Should().Be("No template selected. Please select a template first.");
        _issue.Verify(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()), drawer == "issue" ? Times.Once() : Times.Never());
        _pr.Verify(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), drawer == "pr" ? Times.Once() : Times.Never());
        _pr.Verify(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), drawer == "rework" ? Times.Once() : Times.Never());
        _epic.Verify(s => s.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>()), drawer == "epic" ? Times.Once() : Times.Never());
    }

    private Task<(bool Success, string? Error, string? SuccessMessage)> Dispatch(string drawer) => drawer switch
    {
        "issue" => _coordinator.DispatchFromIssueDrawerAsync(Issue(), null),
        "pr" => _coordinator.DispatchFromPrDrawerAsync(Pr(), null),
        "rework" => _coordinator.DispatchReworkFromPrDrawerAsync(Pr(), null),
        _ => _coordinator.DispatchFromEpicDrawerAsync(Issue(), null),
    };

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task Dispatch_RejectsANullItem(string drawer)
    {
        Func<Task> act = drawer switch
        {
            "issue" => () => _coordinator.DispatchFromIssueDrawerAsync(null!, null),
            "pr" => () => _coordinator.DispatchFromPrDrawerAsync(null!, null),
            _ => () => _coordinator.DispatchFromEpicDrawerAsync(null!, null),
        };
        await act.Should().ThrowAsync<ArgumentNullException>();
    }
}
