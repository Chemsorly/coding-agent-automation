using AwesomeAssertions;
using Moq;
using CodingAgent.Web.Auth;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Api.Client;
using CodingAgent.Web.UnitTests.TestUtilities;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Orchestration.Health;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>
/// Tests for AgentCodingPageService as a coordinator — verifies that template CRUD,
/// loop controls, and cross-drawer coordination work correctly.
/// Drawer-specific tests live in IssueDrawerServiceTests, PrReviewDrawerServiceTests,
/// and EpicDrawerServiceTests.
/// <para>
/// Spec 045: IConfigurationStore and IProjectStore replaced by IPipelineApiConfigClient.
/// Spec 051: template writes go through IUiSettingsClient.
/// </para>
/// </summary>
public class AgentCodingPageServiceTests
{
    private readonly Mock<IPipelineApiConfigClient> _mockConfigClient;
    private readonly Mock<CodingAgent.Web.Ui.IUiSettingsClient> _mockSettings = new();
    private readonly Mock<IIssueDrawerService> _mockIssueDrawerService;
    private readonly Mock<IPrReviewDrawerService> _mockPrReviewDrawerService;
    private readonly Mock<IEpicDrawerService> _mockEpicDrawerService;
    private readonly Mock<CodingAgent.Web.Ui.IUiLoopClient> _mockLoopClient = new();
    private readonly AgentCodingPageService _service;

    // Real drawer state services so property forwarding works in tests that check DrawerState
    private readonly DrawerStateService<IssueSummary> _issueDrawerState;
    private readonly DrawerStateService<PullRequestSummary> _prDrawerState;
    private readonly DrawerStateService<IssueSummary> _epicDrawerState;

    // Spec 047: _mockLoopConfigStore and _mockLoopProjectStore removed — AgentCodingPageService
    // no longer holds a PipelineLoopService; loop controls go through IUiLoopClient (spec 051 D11).

    public AgentCodingPageServiceTests()
    {
        _mockConfigClient = new Mock<IPipelineApiConfigClient>();
        _mockIssueDrawerService = new Mock<IIssueDrawerService>();
        _mockPrReviewDrawerService = new Mock<IPrReviewDrawerService>();
        _mockEpicDrawerService = new Mock<IEpicDrawerService>();

        // Wire up real DrawerStateService instances for property-forwarding tests
        _issueDrawerState = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));
        _prDrawerState = new DrawerStateService<PullRequestSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));
        _epicDrawerState = new DrawerStateService<IssueSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null));

        _mockIssueDrawerService.Setup(s => s.DrawerState).Returns(_issueDrawerState);
        _mockIssueDrawerService.Setup(s => s.DrawerReadiness).Returns(new Dictionary<string, DependencyCheckResult>());
        _mockIssueDrawerService.Setup(s => s.ActiveIssues).Returns(new Dictionary<(IssueIdentifier, ProviderConfigId), WorkItemStatus>());
        _mockIssueDrawerService.Setup(s => s.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _mockPrReviewDrawerService.Setup(s => s.DrawerState).Returns(_prDrawerState);
        _mockEpicDrawerService.Setup(s => s.DrawerState).Returns(_epicDrawerState);


        _service = CreateService();
    }

    /// <summary>The page service as a given principal (Spec 049); a global admin by default.</summary>
    private AgentCodingPageService CreateService(AccessGrant? grant = null)
    {
        var (access, guard) = TestAccess.Create(grant);
        return new AgentCodingPageService(
            _mockLoopClient.Object,
            ConfigBackedPipelinesClients.UiConfig(_mockConfigClient).Object,
            _mockSettings.Object,
            new DispatchDrawers(_mockIssueDrawerService.Object, _mockPrReviewDrawerService.Object, _mockEpicDrawerService.Object),
            access,
            guard);
    }

    private static ProviderConfig MakeProvider(string id, ProviderKind kind = ProviderKind.Issue) =>
        new() { Id = id, Kind = kind, ProviderType = "GitHub", DisplayName = "Test" };

    private static PipelineJobTemplate MakeTemplate(string id = "t-1", string name = "Test") =>
        new() { Id = id, Name = name, IssueProviderId = "ip-1", RepoProviderId = "rp-1" };

    private static IssueSummary MakeIssue(string id = "42", string title = "Test Issue") =>
        new() { Identifier = id, Title = title, Labels = Array.Empty<string>() };

    // ── InitializeAsync ──

    [Fact]
    public async Task InitializeAsync_LoadsAllConfiguration()
    {
        // TODO: [WARNING] InitializeAsync ends with PropagateProviderContext(), which uses concrete
        // type-casts (_mockIssueDrawerService is IssueDrawerService) that silently no-op against Moq
        // mocks. This test does not verify that provider context reached the drawer services after
        // initialization. A regression in PropagateProviderContext (wrong list, missing call) would not
        // be detected here. Dedicated integration-style tests using concrete drawer service instances
        // would be needed to validate end-to-end provider context propagation.
        _mockConfigClient.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { MakeProvider("ip-1") });
        _mockConfigClient.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig> { MakeProvider("rp-1", ProviderKind.Repository) });
        _mockConfigClient.Setup(s => s.GetProviderConfigsAsync(ProviderKind.Pipeline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());
        _mockConfigClient.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration { MaxRetries = 5 });
        _mockConfigClient.Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { MakeTemplate() });
        _mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineProject>());
        _mockConfigClient.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<QualityGateConfiguration>());
        _mockConfigClient.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ReviewerConfiguration>());

        var error = await _service.InitializeAsync();

        Assert.Null(error);
        Assert.Single(_service.Templates);
        Assert.Equal(5, _service.MaxRetries);
        Assert.Single(_service.IssueProviders);
        Assert.Single(_service.RepoProviders);
    }

    [Fact]
    public async Task InitializeAsync_ReturnsError_WhenExceptionThrown()
    {
        _mockConfigClient.Setup(s => s.GetProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("connection failed"));

        var error = await _service.InitializeAsync();

        Assert.Equal("Failed to load configuration: connection failed", error);
    }

    // ── Template Operations ──

    [Fact]
    public async Task ToggleTemplateEnabledAsync_UpdatesTemplateInList()
    {
        var template = MakeTemplate();
        _service.Templates.Add(template);
        _mockSettings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var (success, error) = await _service.ToggleTemplateEnabledAsync(template, false);

        Assert.True(success);
        Assert.Null(error);
        Assert.False(_service.Templates[0].Enabled);
    }

    [Fact]
    public async Task ToggleTemplateEnabledAsync_ReturnsError_WhenSaveFails()
    {
        var template = MakeTemplate();
        _service.Templates.Add(template);
        _mockSettings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("disk full"));

        var (success, error) = await _service.ToggleTemplateEnabledAsync(template, false);

        Assert.False(success);
        Assert.Equal("Failed to save: disk full", error);
    }

    // ── Template saves run one after another ──

    /// <summary>Records every saved body. The first save stays pending until the returned source is completed.</summary>
    private (List<(ProjectId Project, PipelineJobTemplate Body)> Sent, TaskCompletionSource First) HoldTheFirstSave()
    {
        var sent = new List<(ProjectId, PipelineJobTemplate)>();
        var first = new TaskCompletionSource();
        _mockSettings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Returns<ProjectId, PipelineJobTemplate, CancellationToken>((project, body, _) =>
            {
                sent.Add((project, body));
                return sent.Count == 1 ? first.Task : Task.CompletedTask;
            });
        return (sent, first);
    }

    [Fact]
    public async Task Toggle_WhileASaveIsPending_IsSentAfterIt_WithBothChanges()
    {
        var template = MakeTemplate() with { ImplementationEnabled = true, ReviewEnabled = true };
        _service.Templates.Add(template);
        var (sent, first) = HoldTheFirstSave();

        var implementation = _service.ToggleImplementationEnabledAsync(template, false);
        // The page still shows the template as it was before the first save, and passes that one.
        var review = _service.ToggleReviewEnabledAsync(template, false);

        sent.Should().HaveCount(1);
        review.IsCompleted.Should().BeFalse();

        first.SetResult();

        (await implementation).Should().Be((true, (string?)null));
        (await review).Should().Be((true, (string?)null));
        var both = template with { ImplementationEnabled = false, ReviewEnabled = false };
        sent.Should().Equal(
            (WellKnownIds.DefaultProjectId, template with { ImplementationEnabled = false }),
            (WellKnownIds.DefaultProjectId, both));
        _service.Templates.Should().Equal(both);
    }

    [Fact]
    public async Task Toggle_WhenThePendingSaveFails_IsStillSent_WithoutTheFailedChange()
    {
        var template = MakeTemplate() with { ImplementationEnabled = true, ReviewEnabled = true };
        _service.Templates.Add(template);
        var (sent, first) = HoldTheFirstSave();

        var implementation = _service.ToggleImplementationEnabledAsync(template, false);
        var review = _service.ToggleReviewEnabledAsync(template, false);
        sent.Should().HaveCount(1);

        first.SetException(new InvalidOperationException("boom"));

        (await implementation).Should().Be((false, "Failed to save: boom"));
        (await review).Should().Be((true, (string?)null));
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(template with { ReviewEnabled = false });
        _service.Templates.Should().Equal(template with { ReviewEnabled = false });
    }

    [Fact]
    public async Task Toggle_WaitingForASave_IsStillSent_WhenTheIssueDrawerCloses()
    {
        var template = MakeTemplate() with { ImplementationEnabled = true, ReviewEnabled = true };
        _service.Templates.Add(template);
        var (sent, first) = HoldTheFirstSave();

        var implementation = _service.ToggleImplementationEnabledAsync(template, false);
        var review = _service.ToggleReviewEnabledAsync(template, false);
        // Closing the drawer cancels its token. A toggle is not drawer work and must not be dropped with it.
        _issueDrawerState.Close();
        // A cancelled wait needs a moment to leave the queue. Releasing the first save at once could let it through.
        await Task.WhenAny(review, Task.Delay(200));
        review.IsCompleted.Should().BeFalse();
        first.SetResult();

        (await implementation).Should().Be((true, (string?)null));
        (await review).Should().Be((true, (string?)null));
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(template with { ImplementationEnabled = false, ReviewEnabled = false });
    }

    [Fact]
    public async Task Toggle_OfATemplateRemovedWhileASaveIsPending_SendsNothingMore()
    {
        var template = MakeTemplate();
        _service.Templates.Add(template);
        var (sent, first) = HoldTheFirstSave();

        var implementation = _service.ToggleImplementationEnabledAsync(template, false);
        var review = _service.ToggleReviewEnabledAsync(template, false);
        _service.Templates.Clear();
        first.SetResult();

        (await implementation).Should().Be((true, (string?)null), "the save succeeded, although the list lost the template");
        (await review).Should().Be((true, (string?)null));
        sent.Should().HaveCount(1);
        _service.Templates.Should().BeEmpty();
    }

    [Fact]
    public async Task Toggle_WhenTheListIsReorderedWhileTheSaveIsPending_UpdatesTheToggledTemplate()
    {
        var template = MakeTemplate();
        var other = MakeTemplate("t-2", "Other");
        _service.Templates.AddRange([template, other]);
        var (_, first) = HoldTheFirstSave();

        var toggle = _service.ToggleReviewEnabledAsync(template, false);
        _service.Templates.Reverse();
        first.SetResult();
        await toggle;

        _service.Templates.Should().Equal(other, template with { ReviewEnabled = false });
    }

    [Fact]
    public async Task Toggle_OfAnUnknownTemplate_DoesNotHoldUpTheNextSave()
    {
        var template = MakeTemplate();
        _service.Templates.Add(template);

        (await _service.ToggleReviewEnabledAsync(MakeTemplate("gone"), false)).Should().Be((true, (string?)null));
        var next = _service.ToggleReviewEnabledAsync(template, false);

        next.IsCompleted.Should().BeTrue();
        (await next).Should().Be((true, (string?)null));
        _service.Templates.Should().Equal(template with { ReviewEnabled = false });
    }

    // ── Loop Controls ──
    // Spec 051 D11: each command only records the request through /api/ui/loop.

    [Fact]
    public async Task StopLoopAsync_SendsStop()
    {
        var (success, error) = await _service.StopLoopAsync();

        Assert.True(success);
        Assert.Null(error);
        _mockLoopClient.Verify(c => c.StopAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartLoopAsync_SendsStart()
    {
        var (success, error) = await _service.StartLoopAsync();

        Assert.True(success);
        Assert.Null(error);
        _mockLoopClient.Verify(c => c.StartAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ResumeLoopAsync_SendsResume()
    {
        (await _service.ResumeLoopAsync()).Should().Be((true, (string?)null));
        _mockLoopClient.Verify(c => c.ResumeAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartLoopAsync_WhenTheApiFails_ReturnsTheReason()
    {
        _mockLoopClient.Setup(c => c.StartAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));

        var (success, error) = await _service.StartLoopAsync();

        Assert.False(success);
        Assert.Equal("Failed to start loop: connection refused", error);
    }

    // ── Cross-drawer coordination via coordinator ──

    [Fact]
    public async Task OpenIssueDrawerAsync_HidesPrAndEpicDrawers()
    {
        // TODO: [WARNING] PropagateProviderContext() is called before HideOtherDrawers inside
        // OpenIssueDrawerAsync, but it uses concrete type-casts (_mockIssueDrawerService is IssueDrawerService)
        // that silently no-op against Moq mocks. Provider context propagation is not tested here.
        // A regression in PropagateProviderContext (e.g., wrong provider list passed) would not be caught
        // by this test. Separate test coverage for PropagateProviderContext with concrete implementations
        // would be needed to validate the provider context reach.
        var template = MakeTemplate();
        _service.Templates.Add(template);

        _mockIssueDrawerService
            .Setup(s => s.OpenIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync((string?)null);

        await _service.OpenIssueDrawerAsync("t-1");

        _mockPrReviewDrawerService.Verify(s => s.Hide(), Times.Once);
        _mockEpicDrawerService.Verify(s => s.Hide(), Times.Once);
        _mockIssueDrawerService.Verify(s => s.Hide(), Times.Never);
    }

    [Fact]
    public async Task OpenPrDrawerAsync_HidesIssueAndEpicDrawers()
    {
        var template = MakeTemplate();
        _service.Templates.Add(template);

        _mockPrReviewDrawerService
            .Setup(s => s.OpenPrDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync((string?)null);

        await _service.OpenPrDrawerAsync("t-1");

        _mockIssueDrawerService.Verify(s => s.Hide(), Times.Once);
        _mockEpicDrawerService.Verify(s => s.Hide(), Times.Once);
        _mockPrReviewDrawerService.Verify(s => s.Hide(), Times.Never);
    }

    [Fact]
    public async Task OpenEpicDrawerAsync_HidesIssueAndPrDrawers()
    {
        var template = MakeTemplate();
        _service.Templates.Add(template);

        _mockEpicDrawerService
            .Setup(s => s.OpenEpicDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync((string?)null);

        await _service.OpenEpicDrawerAsync("t-1");

        _mockIssueDrawerService.Verify(s => s.Hide(), Times.Once);
        _mockPrReviewDrawerService.Verify(s => s.Hide(), Times.Once);
        _mockEpicDrawerService.Verify(s => s.Hide(), Times.Never);
    }

    [Fact]
    public void ActiveDrawerTab_ReturnsIssue_WhenIssueDrawerOpen()
    {
        _issueDrawerState.IsOpen = true;
        Assert.Equal("issue", _service.ActiveDrawerTab);
    }

    [Fact]
    public void ActiveDrawerTab_ReturnsPr_WhenPrDrawerOpen()
    {
        _prDrawerState.IsOpen = true;
        Assert.Equal("pr", _service.ActiveDrawerTab);
    }

    [Fact]
    public void ActiveDrawerTab_ReturnsEpic_WhenEpicDrawerOpen()
    {
        _epicDrawerState.IsOpen = true;
        Assert.Equal("epic", _service.ActiveDrawerTab);
    }

    [Fact]
    public void ActiveDrawerTab_ReturnsEmpty_WhenNoDrawerOpen()
    {
        Assert.Equal("", _service.ActiveDrawerTab);
    }

    [Fact]
    public void CloseActiveDrawer_DelegatesToIssueDrawerService_WhenIssueDrawerOpen()
    {
        _issueDrawerState.IsOpen = true;

        _service.CloseActiveDrawer();

        _mockIssueDrawerService.Verify(s => s.CloseIssueDrawer(), Times.Once);
        _mockPrReviewDrawerService.Verify(s => s.ClosePrDrawer(), Times.Never);
        _mockEpicDrawerService.Verify(s => s.CloseEpicDrawer(), Times.Never);
    }

    [Fact]
    public void CloseActiveDrawer_DelegatesToPrDrawerService_WhenPrDrawerOpen()
    {
        _prDrawerState.IsOpen = true;

        _service.CloseActiveDrawer();

        _mockPrReviewDrawerService.Verify(s => s.ClosePrDrawer(), Times.Once);
        _mockIssueDrawerService.Verify(s => s.CloseIssueDrawer(), Times.Never);
    }

    [Fact]
    public void CloseActiveDrawer_DelegatesToEpicDrawerService_WhenEpicDrawerOpen()
    {
        _epicDrawerState.IsOpen = true;

        _service.CloseActiveDrawer();

        _mockEpicDrawerService.Verify(s => s.CloseEpicDrawer(), Times.Once);
        _mockIssueDrawerService.Verify(s => s.CloseIssueDrawer(), Times.Never);
    }

    // ── Forwarding wrappers ──

    [Fact]
    public async Task LoadDrawerIssuesAsync_DelegatesToIssueDrawerService()
    {
        var template = MakeTemplate();
        _mockIssueDrawerService.Setup(s => s.LoadDrawerIssuesAsync(template, 2))
            .ReturnsAsync((string?)null);

        var result = await _service.LoadDrawerIssuesAsync(template, 2);

        Assert.Null(result);
        _mockIssueDrawerService.Verify(s => s.LoadDrawerIssuesAsync(template, 2), Times.Once);
    }

    [Fact]
    public async Task LoadPrDrawerPageAsync_DelegatesToPrReviewDrawerService()
    {
        var template = MakeTemplate();
        _mockPrReviewDrawerService.Setup(s => s.LoadPrDrawerPageAsync(template, 1))
            .ReturnsAsync((string?)null);

        var result = await _service.LoadPrDrawerPageAsync(template, 1);

        Assert.Null(result);
        _mockPrReviewDrawerService.Verify(s => s.LoadPrDrawerPageAsync(template, 1), Times.Once);
    }

    [Fact]
    public async Task LoadEpicDrawerIssuesAsync_DelegatesToEpicDrawerService()
    {
        var template = MakeTemplate();
        _mockEpicDrawerService.Setup(s => s.LoadEpicDrawerIssuesAsync(template, 1))
            .ReturnsAsync((string?)null);

        var result = await _service.LoadEpicDrawerIssuesAsync(template, 1);

        Assert.Null(result);
        _mockEpicDrawerService.Verify(s => s.LoadEpicDrawerIssuesAsync(template, 1), Times.Once);
    }

    [Fact]
    public void IsIssueActive_DelegatesToIssueDrawerService()
    {
        // TODO: Use (ProviderConfigId)"ip-1" for the second argument in the mock setup (instead of a raw string literal)
        // to make the ProviderConfigId type enforcement explicit and consistent with the IsIssueDistributedAsync test below.
        // The implicit conversion from string currently masks the type boundary in this test.
        _mockIssueDrawerService.Setup(s => s.IsIssueActive((IssueIdentifier)"42", "ip-1"))
            .Returns(true);

        var result = _service.IsIssueActive("42", "ip-1");

        Assert.True(result);
    }

    [Fact]
    public async Task AccessDeniedDispatch_LeavesIsDispatchingFalseAndDoesNotCallTheDrawer()
    {
        SetupTwoProjects();
        _mockIssueDrawerService.Setup(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()))
            .ReturnsAsync((true, null, "dispatched"));
        var service = CreateService(TestAccess.Scoped((AccessProjectP, AccessRole.ReadOnly)));
        await service.InitializeAsync();
        _issueDrawerState.Template = MakeTemplate("t-p", "Payments");

        var (success, error, _) = await service.DispatchFromIssueDrawerAsync(MakeIssue());

        success.Should().BeFalse();
        error.Should().Be(AccessDeniedException.UserMessage);
        service.IssueDrawerDispatching.Should().BeFalse();
        _mockIssueDrawerService.Verify(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()), Times.Never);
    }

    [Theory]
    [InlineData("issue", "Dispatch failed: boom")]
    [InlineData("review", "Failed to dispatch PR review: boom")]
    [InlineData("rework", "Failed to dispatch PR rework: boom")]
    [InlineData("epic", "Dispatch failed: boom")]
    public async Task AnUnexpectedDispatchException_ReturnsThePagesMessage(string action, string expected)
    {
        var boom = new InvalidOperationException("boom");
        _mockIssueDrawerService.Setup(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>())).ThrowsAsync(boom);
        _mockPrReviewDrawerService.Setup(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>())).ThrowsAsync(boom);
        _mockPrReviewDrawerService.Setup(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>())).ThrowsAsync(boom);
        _mockEpicDrawerService.Setup(s => s.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>())).ThrowsAsync(boom);
        var pr = new PullRequestSummary
        {
            Identifier = "5",
            Number = 5,
            Title = "PR",
            Description = "",
            Labels = [],
            BranchName = "feat/x",
            TargetBranch = "main",
            Url = "http://x",
            IsDraft = false,
        };

        var (success, error, message) = action switch
        {
            "issue" => await _service.DispatchFromIssueDrawerAsync(MakeIssue()),
            "review" => await _service.DispatchFromPrDrawerAsync(pr),
            "rework" => await _service.DispatchReworkFromPrDrawerAsync(pr),
            _ => await _service.DispatchFromEpicDrawerAsync(MakeIssue()),
        };

        success.Should().BeFalse();
        error.Should().Be(expected);
        message.Should().BeNull();
    }

    [Theory]
    [InlineData(null, "ip-1")]
    [InlineData("", "ip-1")]
    [InlineData("ip-epic", "ip-epic")]
    public async Task EpicBadge_UsesTheProjectsEpicTrackerOtherwiseTheTemplatesOwn(string? projectTracker, string expectedProvider)
    {
        SetupTwoProjects();
        _mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject>
            {
                new() { Id = AccessProjectP, Name = "payments", TemplateIds = ["t-1"], EpicIssueProviderId = projectTracker },
            });
        var service = CreateService();
        await service.InitializeAsync();
        _epicDrawerState.Template = MakeTemplate("t-1");

        service.GetEpicProcessingStatus("7");

        _mockIssueDrawerService.Verify(s => s.GetIssueWorkItemStatus((IssueIdentifier)"7", (ProviderConfigId)expectedProvider), Times.Once);
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task NextAndPrevAtTheListEnds_LoadNothing(string drawer)
    {
        _issueDrawerState.Template = MakeTemplate();
        _issueDrawerState.HasMore = false;
        _prDrawerState.Template = MakeTemplate();
        _prDrawerState.HasMore = false;
        _epicDrawerState.Template = MakeTemplate();
        _epicDrawerState.HasMore = false;

        if (drawer == "issue")
        {
            (await _service.DrawerNextPageAsync()).Should().BeNull();
            (await _service.DrawerPrevPageAsync()).Should().BeNull();
            _mockIssueDrawerService.Verify(s => s.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        }
        else if (drawer == "pr")
        {
            (await _service.PrDrawerNextPageAsync()).Should().BeNull();
            (await _service.PrDrawerPrevPageAsync()).Should().BeNull();
            _mockPrReviewDrawerService.Verify(s => s.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        }
        else
        {
            (await _service.EpicDrawerNextPageAsync()).Should().BeNull();
            (await _service.EpicDrawerPrevPageAsync()).Should().BeNull();
            _mockEpicDrawerService.Verify(s => s.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        }
    }

    // ── IssueDrawer CancellationToken (forwarded via DrawerState accessor) ──

    [Fact]
    public void IssueDrawer_CancellationToken_IsNotNone_BeforeDrawerOpen()
    {
        // CTS is pre-initialized at construction so public load methods get a real token
        // even before OpenAsync is called. CancellationToken.None is no longer returned.
        Assert.NotEqual(CancellationToken.None, _service.IssueDrawer.CancellationToken);
        Assert.False(_service.IssueDrawer.CancellationToken.IsCancellationRequested);
    }

    // ── Helper ──

    private void SetupMinimalInitialize(
        IReadOnlyList<PipelineProject>? projects = null,
        IReadOnlyList<PipelineJobTemplate>? templates = null)
    {
        _mockConfigClient.Setup(s => s.GetProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());
        _mockConfigClient.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());
        _mockConfigClient.Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(templates ?? Array.Empty<PipelineJobTemplate>());
        _mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(projects ?? Array.Empty<PipelineProject>());
        _mockConfigClient.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<QualityGateConfiguration>());
        _mockConfigClient.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ReviewerConfiguration>());
    }

    // ── Spec 049: project scope and guards ──

    private const string AccessProjectP = "6f1c2a9e-0000-0000-0000-00000000000a";
    private const string AccessProjectQ = "6f1c2a9e-0000-0000-0000-00000000000b";

    /// <summary>Project P owns template t-p, project Q owns t-q.</summary>
    private void SetupTwoProjects()
    {
        _mockConfigClient.Setup(s => s.GetProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());
        _mockConfigClient.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());
        _mockConfigClient.Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate> { MakeTemplate("t-p", "Payments"), MakeTemplate("t-q", "Billing") });
        _mockConfigClient.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineProject>
            {
                new() { Id = AccessProjectP, Name = "payments", TemplateIds = ["t-p"] },
                new() { Id = AccessProjectQ, Name = "billing", TemplateIds = ["t-q"] },
            });
        _mockConfigClient.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<QualityGateConfiguration>());
        _mockConfigClient.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ReviewerConfiguration>());
    }

    [Fact]
    public async Task Access_GlobalReadOnly_SeesEverything()
    {
        SetupTwoProjects();
        var service = CreateService(TestAccess.Global(AccessRole.ReadOnly));

        await service.InitializeAsync();

        service.Projects.Should().HaveCount(2);
        service.Templates.Should().HaveCount(2);
    }

    [Fact]
    public async Task Access_DrawerOfAnotherProjectsTemplate_IsDenied_EvenWhenForced()
    {
        SetupTwoProjects();
        var service = CreateService(TestAccess.Scoped((AccessProjectP, AccessRole.Operator)));
        await service.InitializeAsync();

        var error = await service.OpenIssueDrawerAsync("t-q");
        var prError = await service.OpenPrDrawerAsync("t-q");
        var epicError = await service.SwitchToEpicDrawerAsync("t-q");

        error.Should().Be(AccessDeniedException.UserMessage);
        prError.Should().Be(AccessDeniedException.UserMessage);
        epicError.Should().Be(AccessDeniedException.UserMessage);
        _mockIssueDrawerService.Verify(s => s.OpenIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()), Times.Never);
    }

    [Fact]
    public async Task Access_DrawerOfOwnProjectsTemplate_Opens()
    {
        SetupTwoProjects();
        _mockIssueDrawerService
            .Setup(s => s.OpenIssueDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync((string?)null);
        var service = CreateService(TestAccess.Scoped((AccessProjectP, AccessRole.ReadOnly)));
        await service.InitializeAsync();

        (await service.OpenIssueDrawerAsync("t-p")).Should().BeNull();
    }

    [Theory]
    [InlineData(AccessRole.ReadOnly, false)]
    [InlineData(AccessRole.Operator, true)]
    public async Task Access_DispatchNeedsOperatorOnTheTemplatesProject(AccessRole role, bool allowed)
    {
        SetupTwoProjects();
        _mockIssueDrawerService
            .Setup(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()))
            .ReturnsAsync((true, null, "dispatched"));
        var service = CreateService(TestAccess.Scoped((AccessProjectP, role)));
        await service.InitializeAsync();
        _issueDrawerState.Template = MakeTemplate("t-p", "Payments");

        var (success, error, _) = await service.DispatchFromIssueDrawerAsync(MakeIssue());

        success.Should().Be(allowed);
        error.Should().Be(allowed ? null : AccessDeniedException.UserMessage);
        service.CanDispatch("t-p").Should().Be(allowed);
        service.CanDispatch("t-q").Should().BeFalse();
    }

    private static readonly PullRequestSummary ReworkPr = new()
    {
        Identifier = "5",
        Number = 5,
        Title = "PR",
        Description = "",
        Labels = [],
        BranchName = "feat/x",
        TargetBranch = "main",
        Url = "http://x",
        IsDraft = false
    };

    [Theory]
    [InlineData("t-p", AccessRole.ReadOnly, false)]
    [InlineData("t-p", AccessRole.Operator, true)]
    [InlineData("t-q", AccessRole.Operator, false)]
    public async Task Access_ReworkDispatchNeedsOperatorOnTheTemplatesProject(string templateId, AccessRole roleOnP, bool allowed)
    {
        SetupTwoProjects();
        _mockPrReviewDrawerService.Setup(s => s.DispatchReworkFromPrDrawerAsync(ReworkPr)).ReturnsAsync((true, null, "queued"));
        var service = CreateService(TestAccess.Scoped((AccessProjectP, roleOnP)));
        await service.InitializeAsync();
        _prDrawerState.Template = MakeTemplate(templateId, "Payments");

        var (success, error, message) = await service.DispatchReworkFromPrDrawerAsync(ReworkPr);

        success.Should().Be(allowed);
        error.Should().Be(allowed ? null : AccessDeniedException.UserMessage);
        message.Should().Be(allowed ? "queued" : null);
        _mockPrReviewDrawerService.Verify(s => s.DispatchReworkFromPrDrawerAsync(ReworkPr), allowed ? Times.Once() : Times.Never());
        _mockPrReviewDrawerService.Verify(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), Times.Never);
    }

    [Fact]
    public async Task DispatchReworkFromPrDrawerAsync_WithoutAPullRequest_Throws()
    {
        var service = CreateService(TestAccess.Global(AccessRole.Operator));

        var act = () => service.DispatchReworkFromPrDrawerAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
        _mockPrReviewDrawerService.Verify(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), Times.Never);
    }

    [Theory]
    [InlineData("review", "t-p", AccessRole.ReadOnly, false)]
    [InlineData("review", "t-p", AccessRole.Operator, true)]
    [InlineData("review", "t-q", AccessRole.Operator, false)]
    [InlineData("epic", "t-p", AccessRole.ReadOnly, false)]
    [InlineData("epic", "t-p", AccessRole.Operator, true)]
    [InlineData("epic", "t-q", AccessRole.Operator, false)]
    public async Task Access_ReviewAndEpicDispatchNeedOperatorOnTheirOwnDrawersTemplate(
        string action, string templateId, AccessRole roleOnP, bool allowed)
    {
        SetupTwoProjects();
        _mockPrReviewDrawerService.Setup(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()))
            .ReturnsAsync((true, null, "reviewed"));
        _mockEpicDrawerService.Setup(s => s.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>()))
            .ReturnsAsync((true, null, "queued"));
        var service = CreateService(TestAccess.Scoped((AccessProjectP, roleOnP)));
        await service.InitializeAsync();
        // An allowed template on the issue drawer must not stand in for the dispatching drawer's template.
        _issueDrawerState.Template = MakeTemplate("t-p", "Payments");

        var (success, error, message) = action == "review"
            ? await DispatchReview(service, templateId)
            : await DispatchEpic(service, templateId);

        success.Should().Be(allowed);
        error.Should().Be(allowed ? null : AccessDeniedException.UserMessage);
        message.Should().Be(allowed ? (action == "review" ? "reviewed" : "queued") : null);
        if (action == "review")
        {
            _mockPrReviewDrawerService.Verify(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), allowed ? Times.Once() : Times.Never());
            _mockPrReviewDrawerService.Verify(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), Times.Never);
        }
        else
        {
            _mockEpicDrawerService.Verify(s => s.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>()), allowed ? Times.Once() : Times.Never());
            _mockIssueDrawerService.Verify(s => s.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()), Times.Never);
        }

        async Task<(bool, string?, string?)> DispatchReview(AgentCodingPageService svc, string id)
        {
            _prDrawerState.Template = MakeTemplate(id, "Payments");
            return await svc.DispatchFromPrDrawerAsync(ReworkPr);
        }

        async Task<(bool, string?, string?)> DispatchEpic(AgentCodingPageService svc, string id)
        {
            _epicDrawerState.Template = MakeTemplate(id, "Payments");
            return await svc.DispatchFromEpicDrawerAsync(MakeIssue());
        }
    }

    [Fact]
    public async Task Access_TemplateConfiguration_IsAdminOnly()
    {
        SetupTwoProjects();
        var service = CreateService(TestAccess.Global(AccessRole.Operator));
        await service.InitializeAsync();
        var template = service.Templates[0];

        var toggle = await service.ToggleTemplateEnabledAsync(template, false);

        toggle.Should().Be((false, AccessDeniedException.UserMessage));
        _mockSettings.Verify(c => c.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(AccessRole.ReadOnly, false)]
    [InlineData(AccessRole.Operator, true)]
    public async Task Access_LoopControlsNeedGlobalOperator(AccessRole role, bool allowed)
    {
        var service = CreateService(TestAccess.Global(role));

        var (success, error) = await service.StartLoopAsync();

        success.Should().Be(allowed);
        if (!allowed)
            error.Should().Be(AccessDeniedException.UserMessage);
    }

    [Fact]
    public async Task Access_ScopedOperator_CannotControlTheLoop()
    {
        var service = CreateService(TestAccess.Scoped((AccessProjectP, AccessRole.Operator)));

        (await service.StopLoopAsync()).Should().Be((false, AccessDeniedException.UserMessage));
        _mockLoopClient.Verify(c => c.StopAsync(It.IsAny<CancellationToken>()), Times.Never);
    }
}
