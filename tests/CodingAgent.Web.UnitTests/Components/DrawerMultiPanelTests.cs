using CodingAgent.Web.UnitTests.Auth;
using Bunit;
using Moq;
using CodingAgent.Api.Client;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Health;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.Services;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Tests for dispatch drawer multi-panel management: mutual exclusion and tab switching.
/// </summary>
public class DrawerMultiPanelTests : BunitContext
{
    private readonly Mock<IConfigurationStore> _mockStore;
    private readonly Mock<IProviderFactory> _mockFactory;
    private readonly Mock<IIssueProvider> _mockIssueProvider;
    private readonly Mock<IRepositoryProvider> _mockRepoProvider;
    private readonly Mock<IWorkDistributor> _mockWorkDistributor;
    private readonly Mock<CodingAgent.Web.Ui.IUiDispatchClient> _mockDispatch = new();

    public DrawerMultiPanelTests()
    {
        Services.AddTestAccess(); // Spec 049: global admin, so every control renders as before
        _mockStore = new Mock<IConfigurationStore>();
        _mockFactory = new Mock<IProviderFactory>();
        _mockIssueProvider = new Mock<IIssueProvider>();
        _mockRepoProvider = new Mock<IRepositoryProvider>();
        _mockWorkDistributor = new Mock<IWorkDistributor>();
        _mockWorkDistributor.Setup(w => w.GetActiveIssueIdentifiersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<(IssueIdentifier IssueIdentifier, ProviderConfigId IssueProviderConfigId)>());

        var mockLogger = new Mock<Serilog.ILogger>();

        var mockHistoryService = new Mock<IPipelineRunHistoryService>();
        mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<PipelineRunSummary>());

        SetupDefaults();

        var runCreator = TestOrchestrationFactory.CreateMinimalRunCreator(
            historyService: mockHistoryService.Object);

        Services.AddSingleton(_mockStore.Object);
        Services.AddSingleton(_mockFactory.Object);
        // Spec 051 D11: the page reads the loop status through /api/ui/loop.
        Services.AddSingleton<CodingAgent.Web.Ui.IUiLoopClient>(new CodingAgent.Web.UnitTests.TestUtilities.FakeUiLoopClient());
        Services.AddSingleton(new Mock<IJSRuntime>().Object);

        Services.AddSingleton<IProjectStore>(_mockStore.Object);

        // Spec 045: AgentCodingPageService now uses IPipelineApiConfigClient.
        var mockConfigClient = new Mock<CodingAgent.Api.Client.IPipelineApiConfigClient>();
        mockConfigClient.Setup(c => c.GetProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .Returns<ProviderKind, CancellationToken>((kind, ct) => _mockStore.Object.LoadProviderConfigsAsync(kind, ct));
        mockConfigClient.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(ct => _mockStore.Object.LoadPipelineConfigAsync(ct));
        mockConfigClient.Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(ct => _mockStore.Object.LoadAllTemplatesAsync(ct));
        mockConfigClient.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(ct => _mockStore.Object.LoadProjectsAsync(ct));
        mockConfigClient.Setup(c => c.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(ct => _mockStore.Object.LoadQualityGateConfigsAsync(ct));
        mockConfigClient.Setup(c => c.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .Returns<CancellationToken>(ct => _mockStore.Object.LoadReviewerConfigsAsync(ct));
        Services.AddSingleton<CodingAgent.Api.Client.IPipelineApiConfigClient>(mockConfigClient.Object);
        Services.AddSingleton(CodingAgent.Web.UnitTests.TestUtilities.ConfigBackedPipelinesClients.UiConfig(mockConfigClient).Object);
        Services.AddSingleton(new Mock<CodingAgent.Web.Ui.IUiSettingsClient>().Object);

        Services.AddSingleton(new Mock<CodingAgent.Web.Ui.IUiAgentClient>().Object);
        Services.AddSingleton(new OrchestratorRunService(mockLogger.Object));
        Services.AddSingleton<IWorkDistributor>(_mockWorkDistributor.Object);
        // IssueDrawerService now requires IPipelineApiWorkItemClient for status-aware active-issue tracking.
        var mockApiWorkItemClient = new Mock<IPipelineApiWorkItemClient>();
        mockApiWorkItemClient.Setup(c => c.GetActiveIdentifiersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<(string, string)>());
        mockApiWorkItemClient.Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PendingWorkItemDto>());
        Services.AddSingleton<IPipelineApiWorkItemClient>(mockApiWorkItemClient.Object);
        // Spec 051 2.3b: the drawers browse through the API; it answers from the provider mocks below.
        Services.AddSingleton(CodingAgent.Web.UnitTests.TestUtilities.ProviderBackedBrowseClient.Create(() => _mockIssueProvider.Object, () => _mockRepoProvider.Object).Object);
        Services.AddSingleton<IDependencyChecker>(new DependencyChecker(mockLogger.Object));
        Services.AddSingleton(_mockDispatch.Object);

        Services.AddScoped<IIssueDrawerService, IssueDrawerService>();
        Services.AddScoped<IPrReviewDrawerService, PrReviewDrawerService>();
        Services.AddScoped<IEpicDrawerService, EpicDrawerService>();
        Services.AddScoped<DispatchDrawers>();
        Services.AddScoped<AgentCodingPageService>();
        Services.AddScoped<NotificationService>();
    }

    private void SetupDefaults()
    {
        _mockStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "GitHub Issues" }
            });
        _mockStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Repository, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "GitHub Repo" }
            });
        _mockStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Agent, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>
            {
                new() { Id = "ap-1", Kind = ProviderKind.Agent, ProviderType = "KiroCli", DisplayName = "Kiro Agent" }
            });
        _mockStore.Setup(s => s.LoadProviderConfigsAsync(ProviderKind.Pipeline, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ProviderConfig>());
        _mockStore.Setup(s => s.LoadPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration
            {
                WorkspaceBaseDirectory = Path.GetTempPath()
            });
        _mockStore.Setup(s => s.LoadQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<QualityGateConfiguration>());
        _mockStore.Setup(s => s.SavePipelineConfigAsync(It.IsAny<PipelineConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockStore.Setup(s => s.LoadProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineProject>());
        _mockStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t-1", Name = "DotNet Repo", IssueProviderId = "ip-1", RepoProviderId = "rp-1", Enabled = true, ReviewEnabled = true, DecompositionEnabled = true }
            });

        _mockIssueProvider.Setup(p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary>
            {
                Items = new List<IssueSummary>
                {
                    new() { Identifier = "42", Title = "Test Issue", Labels = new[] { "agent:next" } }
                },
                Page = 1,
                PageSize = 15,
                HasMore = false
            });

        _mockIssueProvider.Setup(p => p.ListRepositoryLabelsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<string>());

        _mockRepoProvider.Setup(r => r.ListOpenPullRequestsAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PullRequestSummary>
            {
                Items = new List<PullRequestSummary>
                {
                    new() { Number = 99, Identifier = "99", Title = "Fix Bug PR", Description = "Fixes a bug", Labels = new[] { "agent:next" }, BranchName = "fix/bug", TargetBranch = "main", Url = "https://github.com/test/repo/pull/99", IsDraft = false }
                },
                Page = 1,
                PageSize = 15,
                HasMore = false
            });

        _mockRepoProvider.Setup(r => r.GetAgentPullRequestsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<LinkedPullRequest>());

        _mockFactory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()))
            .Returns(_mockIssueProvider.Object);
        _mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()))
            .Returns(_mockRepoProvider.Object);
    }

    private async Task<IRenderedComponent<AgentCoding>> RenderAndSelectTemplate()
    {
        var component = Render<AgentCoding>();
        var selects = component.FindAll("select");
        var dispatchSelect = selects.Last();
        await component.InvokeAsync(() => dispatchSelect.Change("t-1"));
        return component;
    }

    private static async Task OpenIssueDrawer(IRenderedComponent<AgentCoding> component)
    {
        var browseBtn = component.FindAll("button").First(b => b.TextContent.Contains("Browse Issues"));
        await component.InvokeAsync(() => browseBtn.Click());
        component.WaitForAssertion(() => Assert.Contains("dispatch-drawer open", component.Markup),
            timeout: TimeSpan.FromSeconds(5));
    }

    private static async Task OpenPrDrawer(IRenderedComponent<AgentCoding> component)
    {
        var browseBtn = component.FindAll("button").First(b => b.TextContent.Contains("Browse Pull Requests"));
        await component.InvokeAsync(() => browseBtn.Click());
        component.WaitForAssertion(() => Assert.Contains("dispatch-drawer open", component.Markup),
            timeout: TimeSpan.FromSeconds(5));
    }

    private static async Task OpenEpicDrawer(IRenderedComponent<AgentCoding> component)
    {
        var browseBtn = component.FindAll("button").First(b => b.TextContent.Contains("Browse Epics"));
        await component.InvokeAsync(() => browseBtn.Click());
        component.WaitForAssertion(() => Assert.Contains("dispatch-drawer open", component.Markup),
            timeout: TimeSpan.FromSeconds(5));
    }

    // ── Mutual Exclusion Tests ──

    [Fact]
    public async Task OpeningIssueDrawer_ClosesOtherDrawers()
    {
        var component = await RenderAndSelectTemplate();

        // Open PR drawer first
        await OpenPrDrawer(component);

        // Now open Issue drawer
        await OpenIssueDrawer(component);

        // Only one drawer should be open
        var openDrawers = component.FindAll(".dispatch-drawer.open");
        Assert.Single(openDrawers);
        // Should show issue content
        Assert.Contains("#42", component.Markup);
    }

    [Fact]
    public async Task OpeningPrDrawer_ClosesOtherDrawers()
    {
        var component = await RenderAndSelectTemplate();

        // Open Issue drawer first
        await OpenIssueDrawer(component);

        // Now open PR drawer
        await OpenPrDrawer(component);

        // Only one drawer should be open
        var openDrawers = component.FindAll(".dispatch-drawer.open");
        Assert.Single(openDrawers);
    }

    [Fact]
    public async Task OpeningEpicDrawer_ClosesOtherDrawers()
    {
        var component = await RenderAndSelectTemplate();

        // Open Issue drawer first
        await OpenIssueDrawer(component);

        // Now open Epic drawer
        await OpenEpicDrawer(component);

        // Only one drawer should be open
        var openDrawers = component.FindAll(".dispatch-drawer.open");
        Assert.Single(openDrawers);
    }

    [Fact]
    public async Task OnlyOneDrawerOpen_AtAnyTime()
    {
        var component = await RenderAndSelectTemplate();

        // Open Issue drawer
        await OpenIssueDrawer(component);
        Assert.Single(component.FindAll(".dispatch-drawer.open"));

        // Switch to PR drawer
        await OpenPrDrawer(component);
        Assert.Single(component.FindAll(".dispatch-drawer.open"));

        // Switch to Epic drawer
        await OpenEpicDrawer(component);
        Assert.Single(component.FindAll(".dispatch-drawer.open"));
    }

    // ── Tab Bar Tests ──

    [Fact]
    public async Task TabBar_RendersWhenDrawerOpen()
    {
        var component = await RenderAndSelectTemplate();
        await OpenIssueDrawer(component);

        var tabBar = component.Find(".dispatch-drawer-tabs");
        Assert.NotNull(tabBar);
        Assert.Equal("tablist", tabBar.GetAttribute("role"));
    }

    [Fact]
    public async Task TabBar_ShowsActiveTabForIssueDrawer()
    {
        var component = await RenderAndSelectTemplate();
        await OpenIssueDrawer(component);

        var tabs = component.FindAll(".dispatch-drawer-tab");
        var activeTab = tabs.First(t => t.ClassList.Contains("active"));
        Assert.Contains("Issues", activeTab.TextContent);
        Assert.Equal("true", activeTab.GetAttribute("aria-selected"));
    }

    [Fact]
    public async Task TabBar_ClickingPrTab_SwitchesToPrDrawer()
    {
        var component = await RenderAndSelectTemplate();
        await OpenIssueDrawer(component);

        // Click PR tab
        var tabs = component.FindAll(".dispatch-drawer-tab");
        var prTab = tabs.First(t => t.TextContent.Contains("Pull Requests"));
        await component.InvokeAsync(() => prTab.Click());

        // Should switch to PR drawer
        component.WaitForAssertion(() =>
        {
            var openDrawers = component.FindAll(".dispatch-drawer.open");
            Assert.Single(openDrawers);
            Assert.Contains("#99", component.Markup);
        }, timeout: TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TabBar_ClickingEpicTab_SwitchesToEpicDrawer()
    {
        var component = await RenderAndSelectTemplate();
        await OpenIssueDrawer(component);

        // Click Epic tab
        var tabs = component.FindAll(".dispatch-drawer-tab");
        var epicTab = tabs.First(t => t.TextContent.Contains("Epics"));
        await component.InvokeAsync(() => epicTab.Click());

        // Should switch to Epic drawer — only one drawer open
        component.WaitForAssertion(() =>
        {
            var openDrawers = component.FindAll(".dispatch-drawer.open");
            Assert.Single(openDrawers);
        }, timeout: TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task TabBar_ActiveTabHasAriaSelected()
    {
        var component = await RenderAndSelectTemplate();
        await OpenIssueDrawer(component);

        // Scope to the open drawer only
        var openDrawer = component.Find(".dispatch-drawer.open");
        var tabs = openDrawer.QuerySelectorAll("[role='tab']");
        // Active tab (Issues) should have aria-selected="true"
        var activeTab = tabs.First(t => t.TextContent.Contains("Issues"));
        Assert.Equal("true", activeTab.GetAttribute("aria-selected"));

        // Inactive tabs should have aria-selected="false"
        var inactiveTabs = tabs.Where(t => !t.TextContent.Contains("Issues"));
        foreach (var tab in inactiveTabs)
        {
            Assert.Equal("false", tab.GetAttribute("aria-selected"));
        }
    }

    [Fact]
    public async Task TabBar_RespectsTemplateCapabilities_HidesPrTab_WhenReviewDisabled()
    {
        // Override template to disable review
        _mockStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t-1", Name = "DotNet Repo", IssueProviderId = "ip-1", RepoProviderId = "rp-1", Enabled = true, ReviewEnabled = false, DecompositionEnabled = true }
            });

        var component = await RenderAndSelectTemplate();
        await OpenIssueDrawer(component);

        // Scope to the open drawer
        var openDrawer = component.Find(".dispatch-drawer.open");
        var tabs = openDrawer.QuerySelectorAll(".dispatch-drawer-tab");
        Assert.DoesNotContain(tabs, t => t.TextContent.Contains("Pull Requests"));
        Assert.Contains(tabs, t => t.TextContent.Contains("Epics"));
    }

    [Fact]
    public async Task TabBar_RespectsTemplateCapabilities_HidesEpicTab_WhenDecompositionDisabled()
    {
        // Override template to disable decomposition
        _mockStore.Setup(s => s.LoadAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t-1", Name = "DotNet Repo", IssueProviderId = "ip-1", RepoProviderId = "rp-1", Enabled = true, ReviewEnabled = true, DecompositionEnabled = false }
            });

        var component = await RenderAndSelectTemplate();
        await OpenIssueDrawer(component);

        // Scope to the open drawer
        var openDrawer = component.Find(".dispatch-drawer.open");
        var tabs = openDrawer.QuerySelectorAll(".dispatch-drawer-tab");
        Assert.Contains(tabs, t => t.TextContent.Contains("Pull Requests"));
        Assert.DoesNotContain(tabs, t => t.TextContent.Contains("Epics"));
    }

    // ── Cache-Aware Switching Tests ──

    [Fact]
    public async Task TabSwitch_BackToIssueDrawer_ReusesCache()
    {
        var component = await RenderAndSelectTemplate();

        // Open issues first
        await OpenIssueDrawer(component);
        component.WaitForAssertion(() => Assert.Contains("#42", component.Markup),
            timeout: TimeSpan.FromSeconds(5));

        // Switch to PR via tab (scope to open drawer)
        var openDrawer = component.Find(".dispatch-drawer.open");
        var prTab = openDrawer.QuerySelectorAll(".dispatch-drawer-tab").First(t => t.TextContent.Contains("Pull Requests"));
        await component.InvokeAsync(() => prTab.Click());

        component.WaitForAssertion(() => Assert.Contains("#99", component.Markup),
            timeout: TimeSpan.FromSeconds(5));

        // Switch back to Issues via tab (scope to open drawer)
        var prDrawer = component.Find(".dispatch-drawer.open");
        var issueTab = prDrawer.QuerySelectorAll(".dispatch-drawer-tab").First(t => t.TextContent.Contains("Issues"));
        await component.InvokeAsync(() => issueTab.Click());

        // Issue data should reappear without an additional load call
        component.WaitForAssertion(() => Assert.Contains("#42", component.Markup),
            timeout: TimeSpan.FromSeconds(5));

        // Verify issue provider was called only once (initial open)
        _mockIssueProvider.Verify(
            p => p.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── Start Review (pull request drawer) ──

    [Fact]
    public async Task ReviewButtonOfThePrDrawer_DispatchesAReview_AndShowsTheApisMessage()
    {
        _mockDispatch.Setup(d => d.DispatchPullRequestAsync("t-1", 99, CancellationToken.None))
            .ReturnsAsync("⏳ Queued PR #99 for review");
        var component = await RenderAndSelectTemplate();
        await OpenPrDrawer(component);

        await component.InvokeAsync(() => component.Find("[data-testid='pr-row-99']").Click());
        await component.InvokeAsync(() => component.Find("[data-testid='dispatch-pr-btn']").Click());

        component.WaitForAssertion(() => Assert.Equal("⏳ Queued PR #99 for review",
            component.Find(".agent-toast-stack .status-success").TextContent.Trim()));
        _mockDispatch.Verify(d => d.DispatchPullRequestAsync("t-1", 99, CancellationToken.None), Times.Once);
        _mockDispatch.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReviewDispatchThatThrows_ShowsTheReviewError()
    {
        var drawerService = SetupThrowingPrDrawerService();
        var component = Render<AgentCoding>();
        var pr = MakeDrawerPr();

        var drawer = component.FindComponent<PrDispatchDrawer>();
        await component.InvokeAsync(() => drawer.Instance.OnDispatch.InvokeAsync(pr));

        Assert.Equal("Failed to dispatch PR review: boom", component.Find(".agent-toast-stack .toast-message").TextContent);
        drawerService.Verify(s => s.DispatchFromPrDrawerAsync(pr), Times.Once);
        drawerService.Verify(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), Times.Never);
    }

    // ── Start Rework (pull request drawer) ──

    [Fact]
    public async Task ReworkButtonOfThePrDrawer_DispatchesARework_AndShowsTheApisMessage()
    {
        _mockDispatch.Setup(d => d.DispatchPullRequestReworkAsync("t-1", 99, CancellationToken.None))
            .ReturnsAsync("⏳ Queued PR #99 for rework");
        var component = await RenderAndSelectTemplate();
        await OpenPrDrawer(component);

        await component.InvokeAsync(() => component.Find("[data-testid='pr-row-99']").Click());
        await component.InvokeAsync(() => component.Find("[data-testid='dispatch-pr-rework-btn']").Click());

        component.WaitForAssertion(() => Assert.Equal("⏳ Queued PR #99 for rework",
            component.Find(".agent-toast-stack .status-success").TextContent.Trim()));
        _mockDispatch.Verify(d => d.DispatchPullRequestReworkAsync("t-1", 99, CancellationToken.None), Times.Once);
        _mockDispatch.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReworkDispatchThatThrows_ShowsTheReworkError()
    {
        var drawerService = SetupThrowingPrDrawerService();
        var component = Render<AgentCoding>();
        var pr = MakeDrawerPr();

        var drawer = component.FindComponent<PrDispatchDrawer>();
        await component.InvokeAsync(() => drawer.Instance.OnDispatchRework.InvokeAsync(pr));

        Assert.Equal("Failed to dispatch PR rework: boom", component.Find(".agent-toast-stack .toast-message").TextContent);
        drawerService.Verify(s => s.DispatchReworkFromPrDrawerAsync(pr), Times.Once);
    }

    /// <summary>Registers a PR drawer service whose two dispatch methods both throw.</summary>
    private Mock<IPrReviewDrawerService> SetupThrowingPrDrawerService()
    {
        var drawerService = new Mock<IPrReviewDrawerService>();
        drawerService.Setup(s => s.DrawerState).Returns(new DrawerStateService<PullRequestSummary>(
            _ => Task.FromResult<string?>(null),
            _ => Task.FromResult<string?>(null),
            (_, _) => Task.FromResult<(bool, string?, string?)>((true, null, null))));
        drawerService.Setup(s => s.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        drawerService.Setup(s => s.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()))
            .ThrowsAsync(new InvalidOperationException("boom"));
        Services.AddScoped<IPrReviewDrawerService>(_ => drawerService.Object);
        return drawerService;
    }

    private static PullRequestSummary MakeDrawerPr() => new()
    {
        Number = 99,
        Identifier = "99",
        Title = "PR",
        Description = "",
        Labels = [],
        BranchName = "fix/bug",
        TargetBranch = "main",
        Url = "http://x",
        IsDraft = false,
    };
}
