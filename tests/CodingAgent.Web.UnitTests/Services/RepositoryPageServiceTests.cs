using AwesomeAssertions;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Moq;

namespace CodingAgent.Web.UnitTests.Services;

/// <summary>
/// Unit tests for <see cref="RepositoryPageService"/> — covers InitializeAsync,
/// CanView, CanDispatch, GetRepositoryWebUrl, SaveBindingAsync, SaveBehaviourAsync,
/// TriggerRefactoringScanAsync, and drawer guard paths.
/// </summary>
public class RepositoryPageServiceTests
{
    private const string ProjectId = "proj-1";
    private const string TemplateId = "tmpl-1";

    private static readonly PipelineJobTemplate DefaultTemplate = new()
    {
        Id = TemplateId,
        Name = "My Repo",
        IssueProviderId = "ip-1",
        RepoProviderId = "rp-1",
        Enabled = true,
        BrainProviderId = "brain-1",
        BrainReadOnly = false,
        PipelineProviderId = "ci-1",
        RequiredLabels = ["kiro"],
    };

    private static readonly PipelineProject DefaultProject = new()
    {
        Id = ProjectId,
        Name = "My Project",
        TemplateIds = [TemplateId],
        Enabled = true,
    };

    private readonly Mock<IUiConfigClient> _configClient = new();
    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly Mock<IUiConsolidationClient> _consolidation = new();
    private readonly Mock<IUiProjectConnectionClient> _connections = new();
    private readonly Mock<IUiProviderClient> _providers = new();
    private readonly Mock<IIssueDrawerService> _issueDrawer = new();
    private readonly Mock<IPrReviewDrawerService> _prDrawer = new();
    private readonly Mock<IEpicDrawerService> _epicDrawer = new();

    public RepositoryPageServiceTests()
    {
        // Wire up minimal drawer states so the service constructor doesn't break
        _issueDrawer.Setup(d => d.DrawerState).Returns(
            new DrawerStateService<IssueSummary>(
                _ => Task.FromResult<string?>(null),
                _ => Task.FromResult<string?>(null)));
        _issueDrawer.Setup(d => d.DrawerReadiness).Returns(new Dictionary<string, DependencyCheckResult>());
        _prDrawer.Setup(d => d.DrawerState).Returns(
            new DrawerStateService<PullRequestSummary>(
                _ => Task.FromResult<string?>(null),
                _ => Task.FromResult<string?>(null)));
        _epicDrawer.Setup(d => d.DrawerState).Returns(
            new DrawerStateService<IssueSummary>(
                _ => Task.FromResult<string?>(null),
                _ => Task.FromResult<string?>(null)));
    }

    private RepositoryPageService CreateService(AccessGrant? grant = null)
    {
        var (access, guard) = TestAccess.Create(grant ?? TestAccess.Global(AccessRole.Admin));
        return new RepositoryPageService(
            new RepositoryPageClients(_configClient.Object, _settings.Object, _consolidation.Object, _connections.Object, _providers.Object),
            new DispatchDrawers(_issueDrawer.Object, _prDrawer.Object, _epicDrawer.Object),
            access,
            guard);
    }

    private void SetupPage(
        PipelineJobTemplate? template = null,
        PipelineProject? project = null,
        IReadOnlyList<ProviderConfig>? repoProviders = null,
        IReadOnlyList<QualityGateConfiguration>? qualityGates = null,
        IReadOnlyList<UiResolvedRoute>? routes = null)
    {
        var t = template ?? DefaultTemplate;
        var p = project ?? DefaultProject;
        var rp = repoProviders ?? [new ProviderConfig { Id = "rp-1", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "GitHub Repo", Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "org", [ProviderSettingKeys.Repo] = "myrepo" } }];
        _configClient.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiPipelinesPage(
                Projects: [p],
                Templates: [t],
                IssueProviders: [new ProviderConfig { Id = "ip-1", Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = "GitHub Issues" }],
                RepoProviders: rp,
                PipelineProviders: [],
                QualityGateConfigs: qualityGates ?? [],
                ReviewerConfigs: [],
                AgentProfiles: [],
                Routes: new Dictionary<string, IReadOnlyList<UiResolvedRoute>> { [t.Id] = routes ?? [] },
                MaxRetries: 3));
    }

    // ── InitializeAsync ───────────────────────────────────────────────────

    [Fact]
    public async Task InitializeAsync_HappyPath_PopulatesState()
    {
        SetupPage();
        var svc = CreateService();

        var error = await svc.InitializeAsync(TemplateId);

        Assert.Null(error);
        Assert.Equal(DefaultTemplate, svc.Template);
        Assert.Equal(DefaultProject, svc.Project);
        Assert.Single(svc.IssueProviders);
        Assert.Single(svc.RepoProviders);
    }

    [Fact]
    public async Task InitializeAsync_UnknownTemplateId_TemplateRemainsNull()
    {
        SetupPage();
        var svc = CreateService();

        var error = await svc.InitializeAsync("no-such-id");

        Assert.Null(error);
        Assert.Null(svc.Template);
        Assert.Null(svc.Project);
    }

    [Fact]
    public async Task InitializeAsync_ApiThrows_ReturnsErrorMessage()
    {
        _configClient.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("timeout"));
        var svc = CreateService();

        var error = await svc.InitializeAsync(TemplateId);

        Assert.NotNull(error);
        Assert.Contains("timeout", error);
    }

    // ── CanView ───────────────────────────────────────────────────────────

    [Fact]
    public async Task CanView_TemplateNull_ReturnsFalse()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("no-such-id");

        Assert.False(svc.CanView());
    }

    [Fact]
    public async Task CanView_TemplateFound_AdminAccess_ReturnsTrue()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Global(AccessRole.Admin));
        await svc.InitializeAsync(TemplateId);

        Assert.True(svc.CanView());
    }

    [Fact]
    public async Task CanView_TemplateFound_ScopedToOtherProject_ReturnsFalse()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Scoped(("other-project", AccessRole.Operator)));
        await svc.InitializeAsync(TemplateId);

        // Template is in ProjectId, but user only has access to "other-project"
        Assert.False(svc.CanView());
    }

    [Fact]
    public async Task CanView_TemplateFound_ScopedToCorrectProject_ReturnsTrue()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.ReadOnly)));
        await svc.InitializeAsync(TemplateId);

        Assert.True(svc.CanView());
    }

    // ── CanDispatch ───────────────────────────────────────────────────────

    [Fact]
    public async Task CanDispatch_Operator_ReturnsTrue()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.Operator)));
        await svc.InitializeAsync(TemplateId);

        Assert.True(svc.CanDispatch());
    }

    [Fact]
    public async Task CanDispatch_ReadOnly_ReturnsFalse()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.ReadOnly)));
        await svc.InitializeAsync(TemplateId);

        Assert.False(svc.CanDispatch());
    }

    // ── GetRepositoryWebUrl ───────────────────────────────────────────────

    [Fact]
    public void GetRepositoryWebUrl_GitHub_ReturnsExpectedUrl()
    {
        var config = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = "Repo",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "myorg", [ProviderSettingKeys.Repo] = "myrepo" }
        };

        var url = RepositoryPageService.GetRepositoryWebUrl(config);

        Assert.Equal("https://github.com/myorg/myrepo", url);
    }

    [Fact]
    public void GetRepositoryWebUrl_GitHubEnterprise_UsesApiUrlBase()
    {
        var config = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = "GHE",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.Owner] = "org",
                [ProviderSettingKeys.Repo] = "repo",
                [ProviderSettingKeys.ApiUrl] = "https://ghe.example.com/api/v3"
            }
        };

        var url = RepositoryPageService.GetRepositoryWebUrl(config);

        Assert.NotNull(url);
        Assert.Contains("ghe.example.com", url);
        Assert.Contains("org/repo", url);
    }

    [Fact]
    public void GetRepositoryWebUrl_GitHub_MissingOwner_ReturnsNull()
    {
        var config = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = "Repo",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Repo] = "myrepo" }
        };

        Assert.Null(RepositoryPageService.GetRepositoryWebUrl(config));
    }

    [Fact]
    public void GetRepositoryWebUrl_GitHub_MissingRepo_ReturnsNull()
    {
        var config = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = "Repo",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "myorg" }
        };

        Assert.Null(RepositoryPageService.GetRepositoryWebUrl(config));
    }

    [Fact]
    public void GetRepositoryWebUrl_GitLab_ReturnsNull()
    {
        var config = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitLab,
            DisplayName = "GL",
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.ProjectId] = "123" }
        };

        Assert.Null(RepositoryPageService.GetRepositoryWebUrl(config));
    }

    [Fact]
    public void GetRepositoryWebUrl_UnknownProviderType_ReturnsNull()
    {
        var config = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = "Unknown",
            DisplayName = "X",
            Settings = new Dictionary<string, string>()
        };

        Assert.Null(RepositoryPageService.GetRepositoryWebUrl(config));
    }

    [Fact]
    public void GetRepositoryWebUrl_ExceptionInTryBlock_ReturnsNull()
    {
        // null Settings dict would throw when accessing it
        var config = new ProviderConfig
        {
            Id = "rp-1",
            Kind = ProviderKind.Repository,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = "Repo",
            Settings = null!
        };

        // Should not throw — silently returns null
        var url = RepositoryPageService.GetRepositoryWebUrl(config);
        Assert.Null(url);
    }

    // ── GetLabelPreview ───────────────────────────────────────────────────

    [Fact]
    public async Task GetLabelPreview_WithExplicitLabels_ReturnsLabelResult()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var result = svc.GetLabelPreview(["kiro", "dotnet"]);

        Assert.Equal(2, result.Labels.Count);
        Assert.Contains("kiro", result.Labels);
    }

    [Fact]
    public async Task GetLabelPreview_ListsTheQualityGatesTheStackLabelsPick()
    {
        // Spec 053 req 5.1, 5.2: stack labels pick quality gates and reviewers only, never a profile.
        var dotnet = new QualityGateConfiguration { DisplayName = ".NET", MatchLabels = ["dotnet"], Enabled = true };
        var python = new QualityGateConfiguration { DisplayName = "Python", MatchLabels = ["python"], Enabled = true };
        var always = new QualityGateConfiguration { DisplayName = "Secrets scan", MatchLabels = [], Enabled = true };
        SetupPage(qualityGates: [dotnet, python, always]);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var result = svc.GetLabelPreview(["dotnet"]);

        result.QualityGates.Should().BeEquivalentTo(".NET", "Secrets scan");
    }

    [Fact]
    public async Task GetLabelPreview_WithoutLabels_ReturnsNoPreview()
    {
        // The global default labels are gone (spec 053 req 5.4): nothing stands in for missing stack labels.
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var result = svc.GetLabelPreview(null);

        Assert.Empty(result.Labels);
        Assert.Empty(result.QualityGates);
    }

    // ── Agent routing (spec 053 req 3.2–3.6) ─────────────────────────────

    [Fact]
    public async Task InitializeAsync_KeepsTheTemplatesResolvedRoutes_AndLoadsTheRoutingEditorForTheAdmin()
    {
        UiResolvedRoute[] routes = [new(WorkItemTaskType.Implementation, "Kiro", "kiro", "auto", "auto", AgentRouteSource.GlobalDefault, "dotnet,kiro", null)];
        var routing = new UiAgentRoutingPage(new AgentRouting(), [new UiRoutingProfile("p-1", "Kiro", "kiro", "dotnet,kiro")], []);
        SetupPage(routes: routes);
        _settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(routing);
        var svc = CreateService();

        await svc.InitializeAsync(TemplateId);

        svc.Routes.Should().Equal(routes);
        svc.RoutingPage.Should().BeSameAs(routing);
    }

    [Fact]
    public async Task InitializeAsync_ForANonAdmin_DoesNotReadTheRoutingSettings()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Global(AccessRole.ReadOnly));

        await svc.InitializeAsync(TemplateId);

        svc.RoutingPage.Should().BeNull();
        _settings.Verify(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SaveBehaviourAndBinding_SendNoRoutes_SoTheApiKeepsRowsSavedSinceThePageLoaded()
    {
        // Req 3.6: a page that loaded before a routing change must not revert it.
        var rows = new Dictionary<WorkItemTaskType, AgentRoute> { [WorkItemTaskType.Review] = new("p-1", "sonnet", "auto") };
        SetupPage(template: DefaultTemplate with { AgentRoutes = rows });
        var sent = new List<PipelineJobTemplate>();
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Callback<ProjectId, PipelineJobTemplate, CancellationToken>((_, t, _) => sent.Add(t))
            .Returns(Task.CompletedTask);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        await svc.SaveBehaviourAsync(RepositoryPageService.BehaviourFormModel.FromTemplate(svc.Template!));
        await svc.SaveBindingAsync(RepositoryPageService.BindingFormModel.FromTemplate(svc.Template!));

        sent.Should().HaveCount(2).And.OnlyContain(t => t.AgentRoutes == null);
        svc.Template!.AgentRoutes.Should().BeSameAs(rows, "the page keeps showing the rows it loaded");
    }

    [Fact]
    public async Task SaveRoutesAsync_SendsTheRowsThatNameARoute()
    {
        SetupPage();
        PipelineJobTemplate? sent = null;
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Callback<ProjectId, PipelineJobTemplate, CancellationToken>((_, t, _) => sent = t)
            .Returns(Task.CompletedTask);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        var rows = CodingAgent.Web.Components.Shared.RouteRow.ForRepository(null);
        rows[2].UseRoute = true;
        rows[2].ProfileId = "p-claude";
        rows[2].Model = "claude-opus-5-5";

        var (success, _, message) = await svc.SaveRoutesAsync(rows);

        success.Should().BeTrue();
        message.Should().Be("Agent routing saved. It applies at the next dispatch; running work keeps its route.");
        sent!.AgentRoutes.Should().BeEquivalentTo(new Dictionary<WorkItemTaskType, AgentRoute>
        {
            [WorkItemTaskType.Decomposition] = new("p-claude", "claude-opus-5-5", "auto"),
        });
    }

    [Fact]
    public async Task SaveRoutesAsync_NonAdmin_IsDenied()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Global(AccessRole.Operator));
        await svc.InitializeAsync(TemplateId);

        var (success, _, _) = await svc.SaveRoutesAsync(CodingAgent.Web.Components.Shared.RouteRow.ForRepository(null));

        success.Should().BeFalse();
        _settings.Verify(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SaveRoutesAsync_ProjectAdmin_IsDenied()
    {
        // The rows are part of the Binding card, which only the global admin edits (spec 053 D17).
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.Admin)));
        await svc.InitializeAsync(TemplateId);

        var (success, _, _) = await svc.SaveRoutesAsync(CodingAgent.Web.Components.Shared.RouteRow.ForRepository(null));

        success.Should().BeFalse();
        _settings.Verify(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Drawer methods with template present ──────────────────────────────

    [Fact]
    public async Task OpenIssueDrawerAsync_TemplatePresent_DelegatesToDrawerService()
    {
        SetupPage();
        _issueDrawer.Setup(d => d.OpenIssueDrawerAsync(
            It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var error = await svc.OpenIssueDrawerAsync(() => Task.CompletedTask);

        Assert.Null(error);
        _issueDrawer.Verify(d => d.OpenIssueDrawerAsync(
            It.Is<TemplateId>(t => t.Value == TemplateId), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>>()),
            Times.Once);
    }

    [Fact]
    public async Task OpenPrDrawerAsync_TemplatePresent_DelegatesToDrawerService()
    {
        SetupPage();
        _prDrawer.Setup(d => d.OpenPrDrawerAsync(
            It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var error = await svc.OpenPrDrawerAsync(() => Task.CompletedTask);

        Assert.Null(error);
        _prDrawer.Verify(d => d.OpenPrDrawerAsync(
            It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>>()),
            Times.Once);
    }

    [Fact]
    public async Task OpenEpicDrawerAsync_TemplatePresent_DelegatesToDrawerService()
    {
        SetupPage();
        _epicDrawer.Setup(d => d.OpenEpicDrawerAsync(
            It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var error = await svc.OpenEpicDrawerAsync(() => Task.CompletedTask);

        Assert.Null(error);
    }

    [Fact]
    public async Task DrawerNextPageAsync_TemplatePresent_CallsLoadPage()
    {
        SetupPage();
        _issueDrawer.Setup(d => d.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _issueDrawer.Object.DrawerState.Template = DefaultTemplate;
        _issueDrawer.Object.DrawerState.HasMore = true;

        var error = await svc.DrawerNextPageAsync();

        Assert.Null(error);
        _issueDrawer.Verify(d => d.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), 2), Times.Once);
    }

    [Fact]
    public async Task DrawerPrevPageAsync_TemplatePresent_CallsLoadPage()
    {
        SetupPage();
        _issueDrawer.Setup(d => d.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _issueDrawer.Object.DrawerState.Template = DefaultTemplate;
        _issueDrawer.Object.DrawerState.Page = 2;

        var error = await svc.DrawerPrevPageAsync();

        Assert.Null(error);
        _issueDrawer.Verify(d => d.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), 1), Times.Once);
    }

    [Fact]
    public async Task PrDrawerNextPageAsync_TemplatePresent_DelegatesToPrDrawer()
    {
        SetupPage();
        _prDrawer.Setup(d => d.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _prDrawer.Object.DrawerState.Template = DefaultTemplate;
        _prDrawer.Object.DrawerState.HasMore = true;

        var error = await svc.PrDrawerNextPageAsync();

        Assert.Null(error);
    }

    [Fact]
    public async Task PrDrawerPrevPageAsync_TemplatePresent_DelegatesToPrDrawer()
    {
        SetupPage();
        _prDrawer.Setup(d => d.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _prDrawer.Object.DrawerState.Template = DefaultTemplate;
        _prDrawer.Object.DrawerState.Page = 2;

        var error = await svc.PrDrawerPrevPageAsync();

        Assert.Null(error);
        _prDrawer.Verify(d => d.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), 1), Times.Once);
    }

    [Fact]
    public async Task PrDrawerNextPageAsync_TemplateNull_ReturnsNull()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var error = await svc.PrDrawerNextPageAsync();

        Assert.Null(error);
    }

    [Fact]
    public async Task EpicDrawerNextPageAsync_TemplatePresent_DelegatesToEpicDrawer()
    {
        SetupPage();
        _epicDrawer.Setup(d => d.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _epicDrawer.Object.DrawerState.Template = DefaultTemplate;
        _epicDrawer.Object.DrawerState.HasMore = true;

        var error = await svc.EpicDrawerNextPageAsync();

        Assert.Null(error);
    }

    [Fact]
    public async Task EpicDrawerPrevPageAsync_TemplatePresent_DelegatesToEpicDrawer()
    {
        SetupPage();
        _epicDrawer.Setup(d => d.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _epicDrawer.Object.DrawerState.Template = DefaultTemplate;
        _epicDrawer.Object.DrawerState.Page = 2;

        var error = await svc.EpicDrawerPrevPageAsync();

        Assert.Null(error);
        _epicDrawer.Verify(d => d.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), 1), Times.Once);
    }

    [Fact]
    public async Task EpicDrawerNextPageAsync_TemplateNull_ReturnsNull()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var error = await svc.EpicDrawerNextPageAsync();

        Assert.Null(error);
    }

    [Fact]
    public async Task DispatchFromIssueDrawerAsync_DelegatesToDrawerService()
    {
        SetupPage();
        var issue = new IssueSummary { Identifier = "42", Title = "Test", Labels = [] };
        _issueDrawer.Setup(d => d.DispatchFromIssueDrawerAsync(issue))
            .ReturnsAsync((true, null, "Dispatched."));
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var (success, error, msg) = await svc.DispatchFromIssueDrawerAsync(issue);

        Assert.True(success);
        Assert.Equal("Dispatched.", msg);
    }

    [Fact]
    public async Task DispatchFromPrDrawerAsync_DelegatesToDrawerService()
    {
        SetupPage();
        var pr = new PullRequestSummary
        {
            Identifier = "1",
            Title = "PR",
            Labels = [],
            Number = 1,
            Description = "",
            BranchName = "feature/test",
            TargetBranch = "main",
            Url = "https://github.com/org/repo/pull/1",
            IsDraft = false,
        };
        _prDrawer.Setup(d => d.DispatchFromPrDrawerAsync(pr))
            .ReturnsAsync((true, null, "PR dispatched."));
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var (success, _, msg) = await svc.DispatchFromPrDrawerAsync(pr);

        Assert.True(success);
        Assert.Equal("PR dispatched.", msg);
    }

    [Fact]
    public async Task DispatchReworkFromPrDrawerAsync_DelegatesToDrawerService()
    {
        SetupPage();
        var pr = new PullRequestSummary
        {
            Identifier = "2",
            Title = "PR",
            Labels = [],
            Number = 2,
            Description = "",
            BranchName = "feature/test",
            TargetBranch = "main",
            Url = "https://github.com/org/repo/pull/2",
            IsDraft = false,
        };
        _prDrawer.Setup(d => d.DispatchReworkFromPrDrawerAsync(pr))
            .ReturnsAsync((false, "PR #2 already has queued or running work.", null));
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var (success, error, _) = await svc.DispatchReworkFromPrDrawerAsync(pr);

        Assert.False(success);
        Assert.Equal("PR #2 already has queued or running work.", error);
        _prDrawer.Verify(d => d.DispatchReworkFromPrDrawerAsync(pr), Times.Once);
        _prDrawer.Verify(d => d.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), Times.Never);
    }

    [Fact]
    public async Task DispatchReworkFromPrDrawerAsync_WithoutAPullRequest_Throws()
    {
        var svc = CreateService();

        await Assert.ThrowsAsync<ArgumentNullException>(() => svc.DispatchReworkFromPrDrawerAsync(null!));

        _prDrawer.Verify(d => d.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), Times.Never);
    }

    [Fact]
    public async Task DispatchFromEpicDrawerAsync_DelegatesToDrawerService()
    {
        SetupPage();
        var issue = new IssueSummary { Identifier = "7", Title = "Epic", Labels = [] };
        _epicDrawer.Setup(d => d.DispatchFromEpicDrawerAsync(issue))
            .ReturnsAsync((true, null, "Epic dispatched."));
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var (success, _, msg) = await svc.DispatchFromEpicDrawerAsync(issue);

        Assert.True(success);
        Assert.Equal("Epic dispatched.", msg);
    }

    [Fact]
    public async Task CloseDrawers_CallTheRightServices()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        svc.CloseIssueDrawer();
        svc.ClosePrDrawer();
        svc.CloseEpicDrawer();

        _issueDrawer.Verify(d => d.CloseIssueDrawer(), Times.Once);
        _prDrawer.Verify(d => d.ClosePrDrawer(), Times.Once);
        _epicDrawer.Verify(d => d.CloseEpicDrawer(), Times.Once);
    }

    // ── SaveBindingAsync ──────────────────────────────────────────────────

    [Fact]
    public async Task SaveBindingAsync_HappyPath_SavesAndUpdatesTemplate()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Global(AccessRole.Admin));
        await svc.InitializeAsync(TemplateId);
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var form = new RepositoryPageService.BindingFormModel
        {
            BrainProviderId = "brain-2",
            BrainReadOnly = true,
            PipelineProviderId = "",
            RequiredLabels = ["dotnet"],
            Enabled = false,
        };
        var (success, error, msg) = await svc.SaveBindingAsync(form);

        Assert.True(success, error);
        Assert.Null(error);
        Assert.Contains("Binding saved", msg);
        Assert.Equal("brain-2", svc.Template!.BrainProviderId);
        Assert.True(svc.Template.BrainReadOnly);
        Assert.False(svc.Template.Enabled);
        Assert.Equal(["dotnet"], svc.Template.RequiredLabels);
        // Name (Behaviour field) must be preserved
        Assert.Equal(DefaultTemplate.Name, svc.Template.Name);
    }

    [Fact]
    public async Task SaveBindingAsync_NonAdmin_ReturnsDenied()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.Operator)));
        await svc.InitializeAsync(TemplateId);

        var (success, error, _) = await svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel());

        Assert.False(success);
        Assert.Equal("You don't have permission to do this", error);
    }

    [Fact]
    public async Task SaveBindingAsync_ProjectAdmin_UsesTheirOwnRoute()
    {
        // Access audit: the settings save takes every field, so it stays the global admin's (spec 062 DD4). The binding
        // route takes only what a project admin may change, and on global connections the switch keeps its value.
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.Admin)));
        await svc.InitializeAsync(TemplateId);

        var (success, error, _) = await svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel { Enabled = false });

        Assert.True(success, error);
        _connections.Verify(c => c.SaveBindingAsync(ProjectId, TemplateId,
            new UiRepositoryBinding(null, false, null, null, true), It.IsAny<CancellationToken>()), Times.Once);
        _settings.Verify(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SaveBindingAsync_TemplateNull_ReturnsNotFound()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var (success, error, _) = await svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel());

        Assert.False(success);
        Assert.Equal("Template not found.", error);
    }

    /// <summary>Another enabled template on the same repository or tracker, which a second connection names.</summary>
    private async Task<RepositoryPageService> ServiceWithAConflictAsync(ProviderKind kind)
    {
        static ProviderConfig To(string id, ProviderKind kind, string repo) => new()
        {
            Id = id,
            Kind = kind,
            ProviderType = ProviderTypes.GitHub,
            DisplayName = id,
            Settings = new Dictionary<string, string> { [ProviderSettingKeys.Owner] = "org", [ProviderSettingKeys.Repo] = repo }
        };
        var other = new PipelineJobTemplate { Id = "tmpl-2", Name = "Other", IssueProviderId = "ip-2", RepoProviderId = "rp-2", Enabled = true };
        _configClient.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiPipelinesPage(
                Projects: [DefaultProject with { TemplateIds = [TemplateId, "tmpl-2"] }],
                Templates: [DefaultTemplate, other],
                IssueProviders: [To("ip-1", ProviderKind.Issue, "myrepo"), To("ip-2", ProviderKind.Issue, kind == ProviderKind.Issue ? "myrepo" : "other")],
                RepoProviders: [To("rp-1", ProviderKind.Repository, "myrepo"), To("rp-2", ProviderKind.Repository, kind == ProviderKind.Repository ? "myrepo" : "other")],
                PipelineProviders: [],
                QualityGateConfigs: [],
                ReviewerConfigs: [],
                AgentProfiles: [],
                Routes: new Dictionary<string, IReadOnlyList<UiResolvedRoute>>(),
                MaxRetries: 3));
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        return svc;
    }

    [Theory]
    [InlineData(ProviderKind.Repository, "The repository is already used by the enabled template \"Other\".")]
    [InlineData(ProviderKind.Issue, "The issue tracker is already used by the enabled template \"Other\".")]
    public async Task ASaveOnARepositoryOrTrackerInUse_IsRefused_AlsoThroughAnotherConnection(ProviderKind kind, string expected)
    {
        var svc = await ServiceWithAConflictAsync(kind);

        var binding = await svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel { Enabled = true });
        var behaviour = await svc.SaveBehaviourAsync(new RepositoryPageService.BehaviourFormModel { Name = "My Repo" });

        Assert.False(binding.Success);
        Assert.StartsWith(expected, binding.Error);
        Assert.False(behaviour.Success);
        Assert.StartsWith(expected, behaviour.Error);
        _settings.Verify(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task SaveBindingAsync_SwitchingTheTemplateOff_EndsAConflict()
    {
        var svc = await ServiceWithAConflictAsync(ProviderKind.Repository);

        var (success, error, _) = await svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel { Enabled = false });

        Assert.True(success, error);
    }

    [Fact]
    public async Task SaveBindingAsync_SaveThrows_ReturnsError()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("network error"));

        var (success, error, _) = await svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel { Enabled = true });

        Assert.False(success);
        Assert.Contains("network error", error);
    }

    // ── SaveBehaviourAsync ────────────────────────────────────────────────

    [Fact]
    public async Task SaveBehaviourAsync_HappyPath_SavesAndPreservesBindingFields()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var form = RepositoryPageService.BehaviourFormModel.FromTemplate(DefaultTemplate);
        form.Name = "Renamed Repo";
        form.ImplementationEnabled = false;
        form.SteeringContent = "## Build\n- dotnet build";

        var (success, error, msg) = await svc.SaveBehaviourAsync(form);

        Assert.True(success, error);
        Assert.Null(error);
        Assert.Contains("Behaviour saved", msg);
        Assert.Equal("Renamed Repo", svc.Template!.Name);
        Assert.False(svc.Template.ImplementationEnabled);
        Assert.Equal("## Build\n- dotnet build", svc.Template.SteeringContent);
        // Binding fields must be preserved
        Assert.Equal("brain-1", svc.Template.BrainProviderId);
        Assert.Equal(["kiro"], svc.Template.RequiredLabels);
        Assert.True(svc.Template.Enabled);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SaveBehaviourAsync_StoresTheTriageSwitch(bool enabled)
    {
        // The stored value is the opposite, so keeping it fails in both cases.
        var template = DefaultTemplate with { TriageEnabled = !enabled };
        SetupPage(template);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var form = RepositoryPageService.BehaviourFormModel.FromTemplate(template);
        form.TriageEnabled = enabled;

        var (success, error, _) = await svc.SaveBehaviourAsync(form);

        Assert.True(success, error);
        Assert.Equal(enabled, svc.Template!.TriageEnabled);
    }

    [Fact]
    public async Task SaveBehaviourAsync_EmptyName_ReturnsError()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var (success, error, _) = await svc.SaveBehaviourAsync(new RepositoryPageService.BehaviourFormModel { Name = "" });

        Assert.False(success);
        Assert.Equal("Name is required.", error);
    }

    [Fact]
    public async Task SaveBehaviourAsync_NonAdmin_ReturnsDenied()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.ReadOnly)));
        await svc.InitializeAsync(TemplateId);

        var (success, error, _) = await svc.SaveBehaviourAsync(new RepositoryPageService.BehaviourFormModel { Name = "x" });

        Assert.False(success);
        Assert.Equal("You don't have permission to do this", error);
    }

    [Fact]
    public async Task SaveBehaviourAsync_TemplateNull_ReturnsNotFound()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var (success, error, _) = await svc.SaveBehaviourAsync(new RepositoryPageService.BehaviourFormModel { Name = "x" });

        Assert.False(success);
        Assert.Equal("Template not found.", error);
    }

    [Fact]
    public async Task SaveBehaviourAsync_DuplicateNameInProject_ReturnsConflict()
    {
        var template2 = new PipelineJobTemplate { Id = "tmpl-2", Name = "Other Name", IssueProviderId = "ip-2", RepoProviderId = "rp-2", Enabled = true };
        var project = DefaultProject with { TemplateIds = [TemplateId, "tmpl-2"] };
        _configClient.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiPipelinesPage(
                Projects: [project],
                Templates: [DefaultTemplate, template2],
                IssueProviders: [],
                RepoProviders: [],
                PipelineProviders: [],
                QualityGateConfigs: [],
                ReviewerConfigs: [],
                AgentProfiles: [],
                Routes: new Dictionary<string, IReadOnlyList<UiResolvedRoute>>(),
                MaxRetries: 3));
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        // Try to rename to the name of the other template in the same project
        var form = new RepositoryPageService.BehaviourFormModel { Name = "Other Name" };
        var (success, error, _) = await svc.SaveBehaviourAsync(form);

        Assert.False(success);
        Assert.NotNull(error);
        Assert.Contains("named", error);
    }

    [Fact]
    public async Task SaveBehaviourAsync_SaveThrows_ReturnsError()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("db unavailable"));

        var form = new RepositoryPageService.BehaviourFormModel { Name = "My Repo" };
        var (success, error, _) = await svc.SaveBehaviourAsync(form);

        Assert.False(success);
        Assert.Contains("db unavailable", error);
    }

    // ── Template saves run one after another ──────────────────────────────

    private const string BindingSaved = "Binding saved. Changes apply from the next poll cycle.";
    private const string BehaviourSaved = "Behaviour saved. Changes apply from the next poll cycle.";

    /// <summary>
    /// A second template, in a project of its own, whose connections are global ones. It has the name the Behaviour saves
    /// give the first template: names are unique per project only, so a queued save is checked in its own project.
    /// </summary>
    private static readonly PipelineJobTemplate OtherTemplate = new()
    {
        Id = "tmpl-2",
        Name = "Renamed Repo",
        IssueProviderId = "ip-2",
        RepoProviderId = "rp-2",
        Enabled = true,
    };

    private static readonly Dictionary<WorkItemTaskType, AgentRoute> DecompositionRoutes = new()
    {
        [WorkItemTaskType.Decomposition] = new("p-claude", "claude-opus-5-5", "auto"),
    };

    [Fact]
    public async Task BehaviourSave_DuringAPendingBindingSave_IsSentAfterIt_WithBothChanges()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();

        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));

        sent.Should().HaveCount(1);
        behaviour.IsCompleted.Should().BeFalse();
        first.SetResult();

        (await binding).Should().Be((true, (string?)null, (string?)BindingSaved));
        (await behaviour).Should().Be((true, (string?)null, (string?)BehaviourSaved));
        var both = DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" };
        sent.Should().Equal((ProjectId, DefaultTemplate with { BrainProviderId = "brain-2" }), (ProjectId, both));
        svc.Template.Should().Be(both);
    }

    [Fact]
    public async Task BindingSave_DuringAPendingBehaviourSave_IsSentAfterIt_WithBothChanges()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();

        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));

        sent.Should().HaveCount(1);
        binding.IsCompleted.Should().BeFalse();
        first.SetResult();

        (await behaviour).Success.Should().BeTrue();
        (await binding).Success.Should().BeTrue();
        var both = DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" };
        sent.Should().Equal((ProjectId, DefaultTemplate with { Name = "Renamed Repo" }), (ProjectId, both));
        svc.Template.Should().Be(both);
    }

    [Fact]
    public async Task RoutingSave_DuringAPendingBindingSave_IsSentAfterIt_WithBothChanges()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();

        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        var routing = Save(svc, nameof(RepositoryPageService.SaveRoutesAsync));

        sent.Should().HaveCount(1);
        routing.IsCompleted.Should().BeFalse();
        first.SetResult();

        (await binding).Success.Should().BeTrue();
        (await routing).Success.Should().BeTrue();
        sent.Should().HaveCount(2);
        sent[1].Body.AgentRoutes.Should().BeEquivalentTo(DecompositionRoutes);
        sent[1].Body.Should().Be(DefaultTemplate with { BrainProviderId = "brain-2", AgentRoutes = sent[1].Body.AgentRoutes });
        svc.Template.Should().Be(sent[1].Body);
    }

    [Fact]
    public async Task BehaviourSave_DuringAPendingRoutingSave_IsSentAfterIt_AndThePageKeepsTheRows()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();

        var routing = Save(svc, nameof(RepositoryPageService.SaveRoutesAsync));
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));

        sent.Should().HaveCount(1);
        behaviour.IsCompleted.Should().BeFalse();
        first.SetResult();

        (await routing).Success.Should().BeTrue();
        (await behaviour).Success.Should().BeTrue();
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(DefaultTemplate with { Name = "Renamed Repo" }, "it sends no rows, so the API keeps them");
        svc.Template!.Name.Should().Be("Renamed Repo");
        svc.Template.AgentRoutes.Should().BeEquivalentTo(DecompositionRoutes);
    }

    [Fact]
    public async Task BehaviourSave_DuringAPendingProjectBindingSave_IsSentAfterIt_WithBothChanges()
    {
        var svc = await LoadedServiceAsync(TestAccess.Scoped((ProjectId, AccessRole.Admin)));
        var (sent, settingsAnswer) = HoldTheFirstSave();
        settingsAnswer.SetResult(); // Only the binding route stays pending here.
        var pending = new TaskCompletionSource();
        var bindings = RecordBindings(pending.Task);

        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));

        bindings.Should().HaveCount(1);
        sent.Should().BeEmpty();
        behaviour.IsCompleted.Should().BeFalse();
        pending.SetResult();

        (await binding).Should().Be((true, (string?)null, (string?)BindingSaved));
        (await behaviour).Success.Should().BeTrue();
        var both = DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" };
        sent.Should().Equal((ProjectId, both));
        svc.Template.Should().Be(both);
    }

    [Fact]
    public async Task ProjectBindingSave_DuringAPendingBehaviourSave_IsSentAfterIt_AndThePageKeepsBothChanges()
    {
        var svc = await LoadedServiceAsync(TestAccess.Scoped((ProjectId, AccessRole.Admin)));
        var (_, first) = HoldTheFirstSave();
        var bindings = RecordBindings(Task.CompletedTask);

        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));

        bindings.Should().BeEmpty();
        binding.IsCompleted.Should().BeFalse();
        first.SetResult();

        (await behaviour).Success.Should().BeTrue();
        (await binding).Success.Should().BeTrue();
        bindings.Should().Equal(new UiRepositoryBinding("brain-2", false, "ci-1", DefaultTemplate.RequiredLabels, true));
        svc.Template.Should().Be(DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" });
    }

    [Theory]
    [InlineData(nameof(RepositoryPageService.SaveBindingAsync), nameof(RepositoryPageService.SaveBehaviourAsync))]
    [InlineData(nameof(RepositoryPageService.SaveBehaviourAsync), nameof(RepositoryPageService.SaveBindingAsync))]
    [InlineData(nameof(RepositoryPageService.SaveRoutesAsync), nameof(RepositoryPageService.SaveBehaviourAsync))]
    public async Task Save_AfterAFailedPendingSave_IsSentWithoutTheFailedChange(string failing, string following)
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();

        var failed = Save(svc, failing);
        var next = Save(svc, following);
        sent.Should().HaveCount(1);
        first.SetException(new InvalidOperationException("boom"));

        (await failed).Should().Be((false, "Failed to save: boom", (string?)null));
        (await next).Success.Should().BeTrue();
        var expected = WithChangeOf(DefaultTemplate, following);
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(expected);
        svc.Template.Should().Be(expected);
    }

    [Fact]
    public async Task Save_AfterAFailedPendingProjectBindingSave_IsSentWithoutTheFailedChange()
    {
        var svc = await LoadedServiceAsync(TestAccess.Scoped((ProjectId, AccessRole.Admin)));
        var (sent, settingsAnswer) = HoldTheFirstSave();
        settingsAnswer.SetResult();
        var pending = new TaskCompletionSource();
        RecordBindings(pending.Task);

        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        sent.Should().BeEmpty();
        pending.SetException(new InvalidOperationException("boom"));

        (await binding).Should().Be((false, "Failed to save: boom", (string?)null));
        (await behaviour).Success.Should().BeTrue();
        sent.Should().Equal((ProjectId, DefaultTemplate with { Name = "Renamed Repo" }));
    }

    [Fact]
    public async Task SaveRefusedForAConflict_DoesNotHoldUpTheNextOne()
    {
        var svc = await ServiceWithAConflictAsync(ProviderKind.Repository);

        var refused = await svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel { Enabled = true });
        var next = svc.SaveBindingAsync(new RepositoryPageService.BindingFormModel { Enabled = false });

        refused.Success.Should().BeFalse();
        next.IsCompleted.Should().BeTrue();
        (await next).Success.Should().BeTrue();
    }

    [Fact]
    public async Task QueuedBehaviourSave_IsCheckedAfterThePendingSaveSwitchedTheTemplateOff()
    {
        var svc = await ServiceWithAConflictAsync(ProviderKind.Repository);
        var (sent, first) = HoldTheFirstSave();
        var form = BindingWithBrain(svc, "brain-2");
        form.Enabled = false;

        var binding = svc.SaveBindingAsync(form);
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        first.SetResult();

        (await binding).Success.Should().BeTrue();
        (await behaviour).Should().Be((true, (string?)null, (string?)BehaviourSaved));
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(DefaultTemplate with { BrainProviderId = "brain-2", Enabled = false, Name = "Renamed Repo" });
    }

    [Fact]
    public async Task QueuedBindingSave_IsCheckedWithTheNameThePendingSaveGave()
    {
        // Stored before the rules were enforced: two enabled templates of the project share a name.
        var twin = OtherTemplate with { Name = DefaultTemplate.Name };
        _configClient.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiPipelinesPage(
                Projects: [DefaultProject with { TemplateIds = [TemplateId, twin.Id] }],
                Templates: [DefaultTemplate, twin],
                IssueProviders: [],
                RepoProviders: [],
                PipelineProviders: [],
                QualityGateConfigs: [],
                ReviewerConfigs: [],
                AgentProfiles: [],
                Routes: new Dictionary<string, IReadOnlyList<UiResolvedRoute>>(),
                MaxRetries: 3));
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        var (sent, first) = HoldTheFirstSave();

        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        first.SetResult();

        (await behaviour).Success.Should().BeTrue();
        (await binding).Should().Be((true, (string?)null, (string?)BindingSaved));
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" });
    }

    [Fact]
    public async Task QueuedBehaviourSave_SendsTheFormAsItWasAtTheClick()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();
        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        var form = BehaviourWithName(svc, "Renamed Repo");

        var behaviour = svc.SaveBehaviourAsync(form);
        form.Name = "Typed after the click";
        form.ImplementationEnabled = false;
        first.SetResult();
        await binding;
        await behaviour;

        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" });
    }

    [Fact]
    public async Task QueuedBindingSave_SendsTheFormAsItWasAtTheClick()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        var form = BindingWithBrain(svc, "brain-2");

        var binding = svc.SaveBindingAsync(form);
        form.BrainProviderId = "brain-3";
        form.Enabled = false;
        first.SetResult();
        await behaviour;
        await binding;

        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" });
    }

    [Fact]
    public async Task QueuedProjectBindingSave_SendsTheFormAsItWasAtTheClick()
    {
        var svc = await LoadedServiceAsync(TestAccess.Scoped((ProjectId, AccessRole.Admin)));
        var (_, first) = HoldTheFirstSave();
        var bindings = RecordBindings(Task.CompletedTask);
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        var form = BindingWithBrain(svc, "brain-2");

        var binding = svc.SaveBindingAsync(form);
        form.BrainProviderId = "brain-3";
        first.SetResult();
        await behaviour;
        await binding;

        bindings.Should().Equal(new UiRepositoryBinding("brain-2", false, "ci-1", DefaultTemplate.RequiredLabels, true));
    }

    [Fact]
    public async Task QueuedRoutingSave_SendsTheRowsAsTheyWereAtTheClick()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();
        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        var rows = DecompositionRows();

        var routing = svc.SaveRoutesAsync(rows);
        // The page asks before it saves a model that is not on the tool's list; a row edited now was not asked about.
        rows[2].Model = "typed-after-the-click";
        rows[0].UseRoute = true;
        first.SetResult();
        await binding;
        await routing;

        sent.Should().HaveCount(2);
        sent[1].Body.AgentRoutes.Should().BeEquivalentTo(DecompositionRoutes);
    }

    [Fact]
    public async Task QueuedProjectBindingSave_AfterThePageOpenedAnotherTemplate_KeepsTheSwitchDecisionOfTheClick()
    {
        // The project admin may switch the first template on and off (its connections are the project's), not the other.
        SetupTwoTemplates();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.Admin)));
        await svc.InitializeAsync(TemplateId);
        var (_, first) = HoldTheFirstSave();
        var bindings = RecordBindings(Task.CompletedTask);
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        var form = BindingWithBrain(svc, "brain-2");
        form.Enabled = false;

        var binding = svc.SaveBindingAsync(form);
        form.Enabled = true;
        await svc.InitializeAsync(OtherTemplate.Id);
        first.SetResult();
        await behaviour;
        await binding;

        bindings.Should().Equal(new UiRepositoryBinding("brain-2", false, "ci-1", DefaultTemplate.RequiredLabels, false));
        svc.Template.Should().Be(OtherTemplate);
    }

    [Theory]
    [InlineData(nameof(RepositoryPageService.SaveBindingAsync), nameof(RepositoryPageService.SaveBehaviourAsync), false)]
    [InlineData(nameof(RepositoryPageService.SaveBindingAsync), nameof(RepositoryPageService.SaveBehaviourAsync), true)]
    [InlineData(nameof(RepositoryPageService.SaveBehaviourAsync), nameof(RepositoryPageService.SaveBindingAsync), false)]
    [InlineData(nameof(RepositoryPageService.SaveBindingAsync), nameof(RepositoryPageService.SaveRoutesAsync), false)]
    public async Task QueuedSave_AfterThePageOpenedAnotherTemplate_IsStillSentForItsOwn(
        string pending, string queued, bool pendingFails)
    {
        SetupTwoTemplates();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        var (sent, first) = HoldTheFirstSave();

        var pendingSave = Save(svc, pending);
        var queuedSave = Save(svc, queued);
        await svc.InitializeAsync(OtherTemplate.Id);
        if (pendingFails) first.SetException(new InvalidOperationException("boom"));
        else first.SetResult();

        (await pendingSave).Success.Should().Be(!pendingFails);
        (await queuedSave).Success.Should().BeTrue();
        var expected = WithChangeOf(pendingFails ? DefaultTemplate : WithChangeOf(DefaultTemplate, pending), queued);
        sent.Should().HaveCount(2);
        sent[1].Project.Should().Be(ProjectId);
        (sent[1].Body with { AgentRoutes = null }).Should().Be(expected);
        if (queued == nameof(RepositoryPageService.SaveRoutesAsync))
            sent[1].Body.AgentRoutes.Should().BeEquivalentTo(DecompositionRoutes);
        else
            sent[1].Body.AgentRoutes.Should().BeNull();
        svc.Template.Should().Be(OtherTemplate);
        svc.Project!.Id.Should().Be("proj-2");
    }

    [Fact]
    public async Task Save_AfterTheTemplateWasLoadedAgain_KeepsTheChangeOfThePendingSave()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();

        var binding = Save(svc, nameof(RepositoryPageService.SaveBindingAsync));
        // The page is left and opened again before the save is stored: the load still answers with the old brain.
        await svc.InitializeAsync(TemplateId);
        var behaviour = Save(svc, nameof(RepositoryPageService.SaveBehaviourAsync));
        first.SetResult();
        await binding;
        await behaviour;

        var both = DefaultTemplate with { BrainProviderId = "brain-2", Name = "Renamed Repo" };
        sent.Should().HaveCount(2);
        sent[1].Body.Should().Be(both);
        svc.Template.Should().Be(both);
    }

    [Fact]
    public async Task Save_AfterAReload_StartsFromTheReloadedTemplate()
    {
        var svc = await LoadedServiceAsync();
        var (sent, first) = HoldTheFirstSave();
        first.SetResult();
        SetupPage(DefaultTemplate with { SteeringContent = "changed elsewhere" });
        await svc.InitializeAsync(TemplateId);

        await Save(svc, nameof(RepositoryPageService.SaveBindingAsync));

        sent.Should().Equal((ProjectId, DefaultTemplate with { BrainProviderId = "brain-2", SteeringContent = "changed elsewhere" }));
    }

    private async Task<RepositoryPageService> LoadedServiceAsync(AccessGrant? grant = null)
    {
        SetupPage();
        var svc = CreateService(grant);
        await svc.InitializeAsync(TemplateId);
        return svc;
    }

    /// <summary>One page response with a template in each of two projects.</summary>
    private void SetupTwoTemplates()
    {
        static ProviderConfig Connection(string id, ProviderKind kind, string? owner) =>
            new() { Id = id, Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = id, OwnerProjectId = owner };

        _configClient.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiPipelinesPage(
                Projects: [DefaultProject, new PipelineProject { Id = "proj-2", Name = "Other Project", TemplateIds = [OtherTemplate.Id], Enabled = true }],
                Templates: [DefaultTemplate, OtherTemplate],
                IssueProviders: [Connection("ip-1", ProviderKind.Issue, ProjectId), Connection("ip-2", ProviderKind.Issue, null)],
                RepoProviders: [Connection("rp-1", ProviderKind.Repository, ProjectId), Connection("rp-2", ProviderKind.Repository, null)],
                PipelineProviders: [],
                QualityGateConfigs: [],
                ReviewerConfigs: [],
                AgentProfiles: [],
                Routes: new Dictionary<string, IReadOnlyList<UiResolvedRoute>>(),
                MaxRetries: 3));
    }

    /// <summary>Records every template save. The first one stays pending until the returned source is completed.</summary>
    private (List<(string Project, PipelineJobTemplate Body)> Sent, TaskCompletionSource First) HoldTheFirstSave()
    {
        var sent = new List<(string, PipelineJobTemplate)>();
        var first = new TaskCompletionSource();
        _settings.Setup(s => s.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()))
            .Returns<ProjectId, PipelineJobTemplate, CancellationToken>((project, body, _) =>
            {
                sent.Add((project.Value, body));
                return sent.Count == 1 ? first.Task : Task.CompletedTask;
            });
        return (sent, first);
    }

    /// <summary>Records every save through the project admin's binding route of the first template.</summary>
    private List<UiRepositoryBinding> RecordBindings(Task answer)
    {
        var sent = new List<UiRepositoryBinding>();
        _connections.Setup(c => c.SaveBindingAsync(ProjectId, TemplateId, It.IsAny<UiRepositoryBinding>(), It.IsAny<CancellationToken>()))
            .Returns<string, string, UiRepositoryBinding, CancellationToken>((_, _, binding, _) =>
            {
                sent.Add(binding);
                return answer;
            });
        return sent;
    }

    private static RepositoryPageService.BindingFormModel BindingWithBrain(RepositoryPageService svc, string brain)
    {
        var form = RepositoryPageService.BindingFormModel.FromTemplate(svc.Template!);
        form.BrainProviderId = brain;
        return form;
    }

    private static RepositoryPageService.BehaviourFormModel BehaviourWithName(RepositoryPageService svc, string name)
    {
        var form = RepositoryPageService.BehaviourFormModel.FromTemplate(svc.Template!);
        form.Name = name;
        return form;
    }

    private static List<CodingAgent.Web.Components.Shared.RouteRow> DecompositionRows()
    {
        var rows = CodingAgent.Web.Components.Shared.RouteRow.ForRepository(null);
        rows[2].UseRoute = true;
        rows[2].ProfileId = "p-claude";
        rows[2].Model = "claude-opus-5-5";
        return rows;
    }

    /// <summary>One card's Save with its usual change: a new brain, a new name or a route.</summary>
    private static Task<(bool Success, string? Error, string? SuccessMessage)> Save(RepositoryPageService svc, string method) => method switch
    {
        nameof(RepositoryPageService.SaveBindingAsync) => svc.SaveBindingAsync(BindingWithBrain(svc, "brain-2")),
        nameof(RepositoryPageService.SaveBehaviourAsync) => svc.SaveBehaviourAsync(BehaviourWithName(svc, "Renamed Repo")),
        nameof(RepositoryPageService.SaveRoutesAsync) => svc.SaveRoutesAsync(DecompositionRows()),
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown save method."),
    };

    /// <summary>The template with the change <see cref="Save"/> makes, apart from routes.</summary>
    private static PipelineJobTemplate WithChangeOf(PipelineJobTemplate template, string method) => method switch
    {
        nameof(RepositoryPageService.SaveBindingAsync) => template with { BrainProviderId = "brain-2" },
        nameof(RepositoryPageService.SaveBehaviourAsync) => template with { Name = "Renamed Repo" },
        nameof(RepositoryPageService.SaveRoutesAsync) => template,
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown save method."),
    };

    // ── BehaviourFormModel.FromTemplate ───────────────────────────────────

    [Fact]
    public void BehaviourFormModel_FromTemplate_CopiesAllBehaviourFields()
    {
        var template = DefaultTemplate with
        {
            ImplementationEnabled = false,
            ReviewEnabled = false,
            DecompositionEnabled = true,
            HousekeepingEnabled = true,
            HousekeepingConcurrencyLimit = 5,
            HousekeepingBranchCleanupEnabled = true,
            SteeringContent = "test steering",
            SetupSteps = [new SetupStep { Name = "Build", Command = "dotnet build" }],
            Secrets = new Dictionary<string, string> { ["KEY"] = "value" },
            BlacklistedPaths = [".github"],
        };

        var form = RepositoryPageService.BehaviourFormModel.FromTemplate(template);

        Assert.Equal(template.Name, form.Name);
        Assert.False(form.ImplementationEnabled);
        Assert.False(form.ReviewEnabled);
        Assert.True(form.DecompositionEnabled);
        Assert.True(form.HousekeepingEnabled);
        Assert.Equal(5, form.HousekeepingConcurrencyLimit);
        Assert.True(form.HousekeepingBranchCleanupEnabled);
        Assert.Equal("test steering", form.SteeringContent);
        Assert.Single(form.SetupSteps!);
        Assert.Single(form.Secrets!);
        Assert.Single(form.BlacklistedPaths!);
    }

    [Fact]
    public void BehaviourFormModel_FromTemplate_CopiesTheTriageSwitch()
    {
        var form = RepositoryPageService.BehaviourFormModel.FromTemplate(DefaultTemplate with { TriageEnabled = true });

        Assert.True(form.TriageEnabled);
    }

    // ── BindingFormModel.FromTemplate ─────────────────────────────────────

    [Fact]
    public void BindingFormModel_FromTemplate_CopiesAllBindingFields()
    {
        var form = RepositoryPageService.BindingFormModel.FromTemplate(DefaultTemplate);

        Assert.Equal("brain-1", form.BrainProviderId);
        Assert.False(form.BrainReadOnly);
        Assert.Equal("ci-1", form.PipelineProviderId);
        Assert.Equal(["kiro"], form.RequiredLabels);
        Assert.True(form.Enabled);
    }

    // ── TriggerRefactoringScanAsync ───────────────────────────────────────

    [Fact]
    public async Task TriggerRefactoringScanAsync_OperatorAccess_CallsTrigger()
    {
        SetupPage();
        _consolidation.Setup(c => c.TriggerAsync(
            ConsolidationRunType.RefactoringDetection, TemplateId, false,
            RefactoringScanFocus.All, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Queued.");
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.Operator)));
        await svc.InitializeAsync(TemplateId);

        var (message, error) = await svc.TriggerRefactoringScanAsync(TemplateId, false, RefactoringScanFocus.All);

        Assert.Null(error);
        Assert.Equal("Queued.", message);
    }

    [Fact]
    public async Task TriggerRefactoringScanAsync_NonOperator_ReturnsDenied()
    {
        SetupPage();
        var svc = CreateService(TestAccess.Scoped((ProjectId, AccessRole.ReadOnly)));
        await svc.InitializeAsync(TemplateId);

        var (message, error) = await svc.TriggerRefactoringScanAsync(TemplateId, false, RefactoringScanFocus.All);

        Assert.NotNull(error);
        Assert.Equal("You don't have permission to do this", error);
        Assert.Null(message);
        _consolidation.Verify(c => c.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TriggerRefactoringScanAsync_InvalidOperationException_ReturnsMessage()
    {
        SetupPage();
        _consolidation.Setup(c => c.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("already running"));
        var svc = CreateService(TestAccess.Global(AccessRole.Operator));
        await svc.InitializeAsync(TemplateId);

        var (message, error) = await svc.TriggerRefactoringScanAsync(TemplateId, false, RefactoringScanFocus.All);

        Assert.Equal("already running", error);
        Assert.Null(message);
    }

    [Fact]
    public async Task TriggerRefactoringScanAsync_GenericException_ReturnsFormattedMessage()
    {
        SetupPage();
        _consolidation.Setup(c => c.TriggerAsync(
            It.IsAny<ConsolidationRunType>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<RefactoringScanFocus>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("network failure"));
        var svc = CreateService(TestAccess.Global(AccessRole.Operator));
        await svc.InitializeAsync(TemplateId);

        var (message, error) = await svc.TriggerRefactoringScanAsync(TemplateId, false, RefactoringScanFocus.All);

        Assert.NotNull(error);
        Assert.Contains("network failure", error);
        Assert.Null(message);
    }

    // ── Drawer guard paths ────────────────────────────────────────────────

    [Fact]
    public async Task OpenIssueDrawerAsync_TemplateNull_ReturnsNotFound()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var error = await svc.OpenIssueDrawerAsync(() => Task.CompletedTask);

        Assert.Equal("Template not found.", error);
    }

    [Fact]
    public async Task OpenPrDrawerAsync_TemplateNull_ReturnsNotFound()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var error = await svc.OpenPrDrawerAsync(() => Task.CompletedTask);

        Assert.Equal("Template not found.", error);
    }

    [Fact]
    public async Task OpenEpicDrawerAsync_TemplateNull_ReturnsNotFound()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var error = await svc.OpenEpicDrawerAsync(() => Task.CompletedTask);

        Assert.Equal("Template not found.", error);
    }

    // ── Drawer label filter ───────────────────────────────────────────────

    [Theory]
    [InlineData(nameof(RepositoryPageService.DrawerToggleLabelAsync), "issues failed")]
    [InlineData(nameof(RepositoryPageService.DrawerClearLabelsAsync), "issues failed")]
    [InlineData(nameof(RepositoryPageService.PrDrawerToggleLabelAsync), "pull requests failed")]
    [InlineData(nameof(RepositoryPageService.PrDrawerClearLabelsAsync), "pull requests failed")]
    [InlineData(nameof(RepositoryPageService.EpicDrawerToggleLabelAsync), "epics failed")]
    [InlineData(nameof(RepositoryPageService.EpicDrawerClearLabelsAsync), "epics failed")]
    public async Task LabelChange_ReturnsTheErrorOfTheReload(string method, string expected)
    {
        SetupPage();
        _issueDrawer.Setup(d => d.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), 1)).ReturnsAsync("issues failed");
        _prDrawer.Setup(d => d.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), 1)).ReturnsAsync("pull requests failed");
        _epicDrawer.Setup(d => d.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), 1)).ReturnsAsync("epics failed");
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        _issueDrawer.Object.DrawerState.Template = DefaultTemplate;
        _prDrawer.Object.DrawerState.Template = DefaultTemplate;
        _epicDrawer.Object.DrawerState.Template = DefaultTemplate;

        var error = await ChangeLabels(svc, method);

        Assert.Equal(expected, error);
    }

    [Theory]
    [InlineData(nameof(RepositoryPageService.DrawerToggleLabelAsync))]
    [InlineData(nameof(RepositoryPageService.DrawerClearLabelsAsync))]
    [InlineData(nameof(RepositoryPageService.PrDrawerToggleLabelAsync))]
    [InlineData(nameof(RepositoryPageService.PrDrawerClearLabelsAsync))]
    [InlineData(nameof(RepositoryPageService.EpicDrawerToggleLabelAsync))]
    [InlineData(nameof(RepositoryPageService.EpicDrawerClearLabelsAsync))]
    public async Task LabelChange_TemplateNull_LoadsNothing(string method)
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        var error = await ChangeLabels(svc, method);

        Assert.Null(error);
        _issueDrawer.Verify(d => d.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        _prDrawer.Verify(d => d.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        _epicDrawer.Verify(d => d.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
    }

    // ── Drawer dependency check ───────────────────────────────────────────

    [Fact]
    public async Task CheckDrawerDependenciesAsync_OpenDrawer_ChecksItWithTheDrawersToken()
    {
        var drawer = _issueDrawer.Object.DrawerState;
        drawer.Template = DefaultTemplate;
        var svc = CreateService();
        Action onProgress = () => { };

        await svc.CheckDrawerDependenciesAsync(onProgress);

        Assert.NotEqual(CancellationToken.None, drawer.CancellationToken);
        _issueDrawer.Verify(d => d.CheckDrawerDependenciesAsync(DefaultTemplate, onProgress, drawer.CancellationToken), Times.Once);
    }

    [Fact]
    public async Task CheckDrawerDependenciesAsync_ClosedDrawer_ChecksNothing()
    {
        var svc = CreateService();

        await svc.CheckDrawerDependenciesAsync(() => { });

        _issueDrawer.Verify(d => d.CheckDrawerDependenciesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CheckDrawerDependenciesAsync_CheckCancelled_Completes()
    {
        _issueDrawer.Setup(d => d.CheckDrawerDependenciesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<Action?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        _issueDrawer.Object.DrawerState.Template = DefaultTemplate;
        var svc = CreateService();

        var exception = await Record.ExceptionAsync(() => svc.CheckDrawerDependenciesAsync(() => { }));

        Assert.Null(exception);
        _issueDrawer.Verify(d => d.CheckDrawerDependenciesAsync(DefaultTemplate, It.IsAny<Action?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Drawer status badges ──────────────────────────────────────────────

    [Fact]
    public async Task ProcessingStatus_NoDrawerOpen_IsNullWithoutALookup()
    {
        SetupPage(); // a project without an epic tracker
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        Assert.Null(svc.GetIssueProcessingStatus("7"));
        Assert.Null(svc.GetPrProcessingStatus("7"));
        Assert.Null(svc.GetEpicProcessingStatus("7"));
        _issueDrawer.Verify(d => d.GetIssueWorkItemStatus(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>()), Times.Never);
    }

    [Fact]
    public async Task DrawerMethods_NullArgument_Throw()
    {
        var svc = CreateService();

        await Assert.ThrowsAsync<ArgumentNullException>(() => svc.DrawerToggleLabelAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => svc.PrDrawerToggleLabelAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => svc.EpicDrawerToggleLabelAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => svc.CheckDrawerDependenciesAsync(null!));
        Assert.Throws<ArgumentNullException>(() => svc.GetIssueProcessingStatus(null!));
        Assert.Throws<ArgumentNullException>(() => svc.GetPrProcessingStatus(null!));
        Assert.Throws<ArgumentNullException>(() => svc.GetEpicProcessingStatus(null!));
    }

    [Fact]
    public async Task OpenDrawer_DoesNotHideTheOtherDrawers()
    {
        SetupPage();
        _issueDrawer.Setup(d => d.OpenIssueDrawerAsync(
            It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>>()))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        await svc.OpenIssueDrawerAsync(() => Task.CompletedTask);

        _prDrawer.Verify(d => d.Hide(), Times.Never);
        _epicDrawer.Verify(d => d.Hide(), Times.Never);
    }

    [Fact]
    public async Task Paging_UsesTheDrawersTemplateRatherThanThePages()
    {
        SetupPage();
        var drawerTemplate = DefaultTemplate with { Id = "other-template" };
        _issueDrawer.Object.DrawerState.Template = drawerTemplate;
        _issueDrawer.Object.DrawerState.HasMore = true;
        _issueDrawer.Setup(d => d.LoadDrawerIssuesPageAsync(drawerTemplate, 2)).ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        await svc.DrawerNextPageAsync();

        _issueDrawer.Verify(d => d.LoadDrawerIssuesPageAsync(drawerTemplate, 2), Times.Once);
    }

    [Theory]
    [InlineData("issue-next")]
    [InlineData("issue-prev")]
    [InlineData("issue-toggle")]
    [InlineData("issue-clear")]
    [InlineData("pr-next")]
    [InlineData("pr-prev")]
    [InlineData("pr-toggle")]
    [InlineData("pr-clear")]
    [InlineData("epic-next")]
    [InlineData("epic-prev")]
    [InlineData("epic-toggle")]
    [InlineData("epic-clear")]
    public async Task PagingAndLabels_UseTheDrawersTemplate(string action)
    {
        SetupPage();
        var drawerTemplate = DefaultTemplate with { Id = "other-template" };
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);
        if (action.StartsWith("issue", StringComparison.Ordinal))
        {
            _issueDrawer.Object.DrawerState.Template = drawerTemplate;
            _issueDrawer.Object.DrawerState.HasMore = true;
            _issueDrawer.Object.DrawerState.Page = action == "issue-prev" ? 2 : 1;
            _issueDrawer.Setup(d => d.LoadDrawerIssuesPageAsync(drawerTemplate, It.IsAny<int>())).ReturnsAsync((string?)null);
            if (action == "issue-next") await svc.DrawerNextPageAsync();
            else if (action == "issue-prev") await svc.DrawerPrevPageAsync();
            else if (action == "issue-toggle") await svc.DrawerToggleLabelAsync("bug");
            else await svc.DrawerClearLabelsAsync();
            _issueDrawer.Verify(d => d.LoadDrawerIssuesPageAsync(drawerTemplate, It.IsAny<int>()), Times.Once);
        }
        else if (action.StartsWith("pr", StringComparison.Ordinal))
        {
            _prDrawer.Object.DrawerState.Template = drawerTemplate;
            _prDrawer.Object.DrawerState.HasMore = true;
            _prDrawer.Object.DrawerState.Page = action == "pr-prev" ? 2 : 1;
            _prDrawer.Setup(d => d.LoadPrDrawerPageAsync(drawerTemplate, It.IsAny<int>())).ReturnsAsync((string?)null);
            if (action == "pr-next") await svc.PrDrawerNextPageAsync();
            else if (action == "pr-prev") await svc.PrDrawerPrevPageAsync();
            else if (action == "pr-toggle") await svc.PrDrawerToggleLabelAsync("bug");
            else await svc.PrDrawerClearLabelsAsync();
            _prDrawer.Verify(d => d.LoadPrDrawerPageAsync(drawerTemplate, It.IsAny<int>()), Times.Once);
        }
        else
        {
            _epicDrawer.Object.DrawerState.Template = drawerTemplate;
            _epicDrawer.Object.DrawerState.HasMore = true;
            _epicDrawer.Object.DrawerState.Page = action == "epic-prev" ? 2 : 1;
            _epicDrawer.Setup(d => d.LoadEpicDrawerIssuesAsync(drawerTemplate, It.IsAny<int>())).ReturnsAsync((string?)null);
            if (action == "epic-next") await svc.EpicDrawerNextPageAsync();
            else if (action == "epic-prev") await svc.EpicDrawerPrevPageAsync();
            else if (action == "epic-toggle") await svc.EpicDrawerToggleLabelAsync("bug");
            else await svc.EpicDrawerClearLabelsAsync();
            _epicDrawer.Verify(d => d.LoadEpicDrawerIssuesAsync(drawerTemplate, It.IsAny<int>()), Times.Once);
        }
    }

    [Theory]
    [InlineData("issue")]
    [InlineData("pr")]
    [InlineData("epic")]
    public async Task NextAndPrevAtTheListEnds_LoadNothing(string drawer)
    {
        SetupPage();
        _issueDrawer.Object.DrawerState.Template = DefaultTemplate;
        _issueDrawer.Object.DrawerState.HasMore = false;
        _prDrawer.Object.DrawerState.Template = DefaultTemplate;
        _prDrawer.Object.DrawerState.HasMore = false;
        _epicDrawer.Object.DrawerState.Template = DefaultTemplate;
        _epicDrawer.Object.DrawerState.HasMore = false;
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        if (drawer == "issue")
        {
            (await svc.DrawerNextPageAsync()).Should().BeNull();
            (await svc.DrawerPrevPageAsync()).Should().BeNull();
            _issueDrawer.Verify(d => d.LoadDrawerIssuesPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        }
        else if (drawer == "pr")
        {
            (await svc.PrDrawerNextPageAsync()).Should().BeNull();
            (await svc.PrDrawerPrevPageAsync()).Should().BeNull();
            _prDrawer.Verify(d => d.LoadPrDrawerPageAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        }
        else
        {
            (await svc.EpicDrawerNextPageAsync()).Should().BeNull();
            (await svc.EpicDrawerPrevPageAsync()).Should().BeNull();
            _epicDrawer.Verify(d => d.LoadEpicDrawerIssuesAsync(It.IsAny<PipelineJobTemplate>(), It.IsAny<int>()), Times.Never);
        }
    }

    // ── Dispatch access and failures of the shared coordinator ──

    private static IssueSummary DispatchIssue() => new() { Identifier = "42", Title = "Test", Labels = [] };

    private static PullRequestSummary DispatchPr() => new()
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

    [Theory]
    [InlineData(AccessRole.ReadOnly, false)]
    [InlineData(AccessRole.Operator, true)]
    public async Task DispatchFromIssueDrawer_NeedsOperatorOnTheProjectsTemplate(AccessRole role, bool allowed)
    {
        SetupPage();
        _issueDrawer.Setup(d => d.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()))
            .ReturnsAsync((true, null, "Dispatched."));
        var svc = CreateService(TestAccess.Scoped((ProjectId, role)));
        await svc.InitializeAsync(TemplateId);

        var (success, error, message) = await svc.DispatchFromIssueDrawerAsync(DispatchIssue());

        success.Should().Be(allowed);
        error.Should().Be(allowed ? null : AccessDeniedException.UserMessage);
        message.Should().Be(allowed ? "Dispatched." : null);
        _issueDrawer.Verify(d => d.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>()), allowed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(AccessRole.ReadOnly, false)]
    [InlineData(AccessRole.Operator, true)]
    public async Task DispatchFromPrAndEpicDrawers_NeedOperatorOnTheProjectsTemplate(AccessRole role, bool allowed)
    {
        SetupPage();
        _prDrawer.Setup(d => d.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()))
            .ReturnsAsync((true, null, "PR dispatched."));
        _prDrawer.Setup(d => d.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()))
            .ReturnsAsync((true, null, "Rework dispatched."));
        _epicDrawer.Setup(d => d.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>()))
            .ReturnsAsync((true, null, "Epic dispatched."));
        var svc = CreateService(TestAccess.Scoped((ProjectId, role)));
        await svc.InitializeAsync(TemplateId);

        var review = await svc.DispatchFromPrDrawerAsync(DispatchPr());
        var rework = await svc.DispatchReworkFromPrDrawerAsync(DispatchPr());
        var epic = await svc.DispatchFromEpicDrawerAsync(DispatchIssue());

        review.Success.Should().Be(allowed);
        rework.Success.Should().Be(allowed);
        epic.Success.Should().Be(allowed);
        if (!allowed)
        {
            review.Error.Should().Be(AccessDeniedException.UserMessage);
            rework.Error.Should().Be(AccessDeniedException.UserMessage);
            epic.Error.Should().Be(AccessDeniedException.UserMessage);
        }
        _prDrawer.Verify(d => d.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), allowed ? Times.Once() : Times.Never());
        _prDrawer.Verify(d => d.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>()), allowed ? Times.Once() : Times.Never());
        _epicDrawer.Verify(d => d.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>()), allowed ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData("issue", "Dispatch failed: boom")]
    [InlineData("review", "Failed to dispatch PR review: boom")]
    [InlineData("rework", "Failed to dispatch PR rework: boom")]
    [InlineData("epic", "Dispatch failed: boom")]
    public async Task AnUnexpectedDispatchException_ReturnsThePagesMessage(string action, string expected)
    {
        SetupPage();
        var boom = new InvalidOperationException("boom");
        _issueDrawer.Setup(d => d.DispatchFromIssueDrawerAsync(It.IsAny<IssueSummary>())).ThrowsAsync(boom);
        _prDrawer.Setup(d => d.DispatchFromPrDrawerAsync(It.IsAny<PullRequestSummary>())).ThrowsAsync(boom);
        _prDrawer.Setup(d => d.DispatchReworkFromPrDrawerAsync(It.IsAny<PullRequestSummary>())).ThrowsAsync(boom);
        _epicDrawer.Setup(d => d.DispatchFromEpicDrawerAsync(It.IsAny<IssueSummary>())).ThrowsAsync(boom);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var (success, error, message) = action switch
        {
            "issue" => await svc.DispatchFromIssueDrawerAsync(DispatchIssue()),
            "review" => await svc.DispatchFromPrDrawerAsync(DispatchPr()),
            "rework" => await svc.DispatchReworkFromPrDrawerAsync(DispatchPr()),
            _ => await svc.DispatchFromEpicDrawerAsync(DispatchIssue()),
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
        SetupPage(project: DefaultProject with { EpicIssueProviderId = projectTracker });
        _epicDrawer.Object.DrawerState.Template = DefaultTemplate;
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        svc.GetEpicProcessingStatus("7");

        _issueDrawer.Verify(d => d.GetIssueWorkItemStatus((IssueIdentifier)"7", (ProviderConfigId)expectedProvider), Times.Once);
    }

    // ── Refresh of the active items before a drawer opens ─────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenPrOrEpicDrawer_RefreshesTheActiveItemsBeforeItOpens(bool epic)
    {
        SetupPage();
        var order = new List<string>();
        var refresh = new TaskCompletionSource();
        _issueDrawer.Setup(d => d.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()))
            .Callback<TemplateId, CancellationToken>((id, _) => order.Add($"refresh {id.Value}"))
            .Returns(refresh.Task);
        _prDrawer.Setup(d => d.OpenPrDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open"))
            .ReturnsAsync((string?)null);
        _epicDrawer.Setup(d => d.OpenEpicDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .Callback(() => order.Add("open"))
            .ReturnsAsync((string?)null);
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var opening = OpenPrOrEpicDrawer(svc, epic);

        Assert.Equal([$"refresh {TemplateId}"], order);
        Assert.False(opening.IsCompleted);

        refresh.SetResult();
        await opening;

        Assert.Equal([$"refresh {TemplateId}", "open"], order);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenPrOrEpicDrawer_WhenTheRefreshFails_StillOpensAndReturnsTheDrawersAnswer(bool epic)
    {
        SetupPage();
        _issueDrawer.Setup(d => d.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The API returned 404."));
        _prDrawer.Setup(d => d.OpenPrDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync("the drawer's answer");
        _epicDrawer.Setup(d => d.OpenEpicDrawerAsync(It.IsAny<TemplateId>(), It.IsAny<IReadOnlyList<PipelineJobTemplate>>(), It.IsAny<Func<Task>?>()))
            .ReturnsAsync("the drawer's answer");
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        var error = await OpenPrOrEpicDrawer(svc, epic);

        Assert.Equal("the drawer's answer", error);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpenPrOrEpicDrawer_TemplateNull_RefreshesNothing(bool epic)
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync("unknown");

        await OpenPrOrEpicDrawer(svc, epic);

        _issueDrawer.Verify(d => d.RefreshActiveIssuesAsync(It.IsAny<TemplateId>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OpenIssueDrawerAsync_RefreshesTheActiveItemsBeforeItOpens()
    {
        SetupPage();
        var svc = CreateService();
        await svc.InitializeAsync(TemplateId);

        await svc.OpenIssueDrawerAsync(() => Task.CompletedTask);

        _issueDrawer.Verify(d => d.RefreshActiveIssuesAsync(It.Is<TemplateId>(t => t.Value == TemplateId), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static Task<string?> ChangeLabels(RepositoryPageService svc, string method) => method switch
    {
        nameof(RepositoryPageService.DrawerToggleLabelAsync) => svc.DrawerToggleLabelAsync("bug"),
        nameof(RepositoryPageService.DrawerClearLabelsAsync) => svc.DrawerClearLabelsAsync(),
        nameof(RepositoryPageService.PrDrawerToggleLabelAsync) => svc.PrDrawerToggleLabelAsync("bug"),
        nameof(RepositoryPageService.PrDrawerClearLabelsAsync) => svc.PrDrawerClearLabelsAsync(),
        nameof(RepositoryPageService.EpicDrawerToggleLabelAsync) => svc.EpicDrawerToggleLabelAsync("bug"),
        nameof(RepositoryPageService.EpicDrawerClearLabelsAsync) => svc.EpicDrawerClearLabelsAsync(),
        _ => throw new ArgumentOutOfRangeException(nameof(method), method, "Unknown label method."),
    };

    private static Task<string?> OpenPrOrEpicDrawer(RepositoryPageService svc, bool epic) =>
        epic ? svc.OpenEpicDrawerAsync(() => Task.CompletedTask) : svc.OpenPrDrawerAsync(() => Task.CompletedTask);
}
