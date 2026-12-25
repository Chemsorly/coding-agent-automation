using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The Binding card, the Triage switch and "Let the project manage this repository" by role and by who owns the connections
/// (spec 062 3.2–3.4, 5.3).
/// </summary>
public sealed class RepositoryPageBindingTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private const string Other = "0a620000-0000-4000-8000-00000000000b";

    private readonly Mock<IUiConfigClient> _config = new();
    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly Mock<IUiProjectConnectionClient> _connections = new();
    private readonly Mock<IUiProviderClient> _providers = new();
    private PipelineJobTemplate _template = new()
    {
        Id = "t1", Name = "Api", RepoProviderId = "r1", IssueProviderId = "i1", PipelineProviderId = "c1", BrainProviderId = "g1", RequiredLabels = ["dotnet"]
    };

    private static ProviderConfig Connection(string id, ProviderKind kind, string? owner, RepositoryRole role = RepositoryRole.Work) =>
        new() { Id = id, Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = $"Name of {id}", OwnerProjectId = owner, RepositoryRole = role };

    /// <summary>The page as <paramref name="grant"/> sees it: a project admin gets only the connections the template names.</summary>
    private IRenderedComponent<RepositoryPage> Show(AccessGrant grant, string? repoOwner = null, string? trackerOwner = null, string? ciOwner = null, string project = Shop, bool isOnlyProject = false)
    {
        var isAdmin = grant.GlobalRole == AccessRole.Admin;
        var ownBrain = Connection("b1", ProviderKind.Repository, project, RepositoryRole.Brain);
        _config.Setup(c => c.GetPipelinesPageAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => new UiPipelinesPage(
            [new PipelineProject { Id = project, Name = "Web shop", TemplateIds = ["t1"] }, .. isAdmin && !isOnlyProject ? [new PipelineProject { Id = Other, Name = "Payments" }] : Array.Empty<PipelineProject>()],
            [_template], [Connection("i1", ProviderKind.Issue, trackerOwner)],
            [
                Connection("r1", ProviderKind.Repository, repoOwner), Connection("g1", ProviderKind.Repository, null, RepositoryRole.Brain),
                .. isAdmin && !isOnlyProject ? [ownBrain, Connection("theirs", ProviderKind.Repository, Other, RepositoryRole.Brain)] : Array.Empty<ProviderConfig>()
            ],
            [Connection("c1", ProviderKind.Pipeline, ciOwner), .. isAdmin && !isOnlyProject ? [Connection("c-theirs", ProviderKind.Pipeline, Other)] : Array.Empty<ProviderConfig>()],
            [], [], [], new Dictionary<string, IReadOnlyList<UiResolvedRoute>>(), 3));
        _connections.Setup(c => c.GetConnectionsAsync(project, It.IsAny<CancellationToken>())).ReturnsAsync(new UiProjectConnections(
            [new UiProjectConnection(ownBrain, []), new UiProjectConnection(Connection("c2", ProviderKind.Pipeline, project), [])],
            [new UiConnectionName("g1", "Name of g1"), new UiConnectionName("g2", "Name of g2")], null, [], ["dotnet", "node"], 0));
        _settings.Setup(c => c.GetAgentRoutingAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new UiAgentRoutingPage(AgentRouting.Empty, [], []));

        Services.AddTestAccess(grant);
        Services.AddSingleton(_config.Object);
        Services.AddSingleton(_settings.Object);
        Services.AddSingleton(_connections.Object);
        Services.AddSingleton(_providers.Object);
        Services.AddSingleton(TimeProvider.System);
        Services.AddSingleton(Mock.Of<IUiConsolidationClient>());
        Services.AddSingleton(TestUtilities.UiAgentClientStub.With().Object);
        var issues = new Mock<IIssueDrawerService>();
        issues.Setup(d => d.DrawerState).Returns(Drawer<IssueSummary>());
        issues.Setup(d => d.DrawerReadiness).Returns(new Dictionary<string, DependencyCheckResult>());
        var requests = new Mock<IPrReviewDrawerService>();
        requests.Setup(d => d.DrawerState).Returns(Drawer<PullRequestSummary>());
        var epics = new Mock<IEpicDrawerService>();
        epics.Setup(d => d.DrawerState).Returns(Drawer<IssueSummary>());
        Services.AddSingleton(new DispatchDrawers(issues.Object, requests.Object, epics.Object));
        Services.AddScoped<RepositoryPageClients>();
        Services.AddScoped<RepositoryPageService>();
        return Render<RepositoryPage>(p => p.Add(x => x.TemplateId, "t1"));
    }

    private static DrawerStateService<T> Drawer<T>() where T : class => new(
        _ => Task.FromResult<string?>(null), _ => Task.FromResult<string?>(null), (_, _) => Task.FromResult<(bool, string?, string?)>((false, null, null)), false);

    private static AccessGrant ProjectAdmin => TestAccess.Scoped((Shop, AccessRole.Admin));

    private static AccessGrant GlobalAdmin => TestAccess.Global(AccessRole.Admin);

    private static (string? Group, string Name)[] Options(IRenderedComponent<RepositoryPage> cut, string select) => cut.FindAll($"[data-testid={select}] option").Skip(1)
        .Select(o => (o.ParentElement!.GetAttribute("label"), o.TextContent)).ToArray();

    private static Task SaveAsync(IRenderedComponent<RepositoryPage> cut) =>
        cut.FindAll("[data-testid=binding-card] button.btn-save").First(b => b.TextContent == "Save").ClickAsync(new());

    [Fact]
    public void AnotherProjectAtTheTop_LeavesForItsPipelines()
    {
        Show(GlobalAdmin);
        var state = Services.GetRequiredService<CockpitState>();
        var nav = Services.GetRequiredService<NavigationManager>();
        var here = nav.Uri;

        state.SetProject(Shop, "Web shop");
        nav.Uri.Should().Be(here, "the pipeline is one of this project");
        state.SetProject("", null);
        nav.Uri.Should().Be(here, "all projects include this one");
        state.SetProject(Other, "Payments");

        nav.Uri.Should().EndWith("/pipelines");
    }

    // ── Project admin ───────────────────────────────────────────────────

    [Fact]
    public void AProjectAdmin_ChoosesFromGlobalAndOwnBrains_AndOwnCi_WithoutReachingOthers()
    {
        var cut = Show(ProjectAdmin);

        Options(cut, "binding-brain").Should().Equal(("Global brains", "Name of g1"), ("Global brains", "Name of g2"), ("Project brains", "Name of b1"));
        Options(cut, "binding-ci").Should().Equal(("Global CI connections", "Name of c1"), ("Project CI connections", "Name of c2"));
        cut.Find("[data-testid=binding-ci-warning]").TextContent.Should().Be("Only a global admin can select this global CI connection again.");
        cut.Find("[data-testid=brain-sharing-hint]").GetAttribute("title").Should().StartWith("Any project can use a global brain, only its own project a project brain.");
        cut.Find("[data-testid=stack-labels-hint]").TextContent.Should().EndWith("In use here: dotnet, node.");
        cut.FindAll("[data-testid=binding-card] a").Should().NotContain(a => a.GetAttribute("href")!.Contains("/settings"), "Settings are the global admin's");
        cut.FindAll("[data-testid=hand-over]").Should().BeEmpty();
    }

    [Fact]
    public async Task OnGlobalConnections_AProjectAdminSavesTheBinding_ButNotTheSwitches()
    {
        UiRepositoryBinding? saved = null;
        _connections.Setup(c => c.SaveBindingAsync(Shop, "t1", It.IsAny<UiRepositoryBinding>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, UiRepositoryBinding b, CancellationToken _) => saved = b).Returns(Task.CompletedTask);
        var cut = Show(ProjectAdmin, repoOwner: Shop);
        var status = cut.Find("[data-testid=binding-enabled-readonly]").TextContent;
        status.Should().Contain("Managed by the global admin").And.Contain("ask them to hand it over to the project").And.Contain("Enabled");
        cut.FindAll("input[aria-label='Enable Api']").Should().BeEmpty();
        cut.Find("[data-testid=triage-readonly]").Should().NotBeNull();

        cut.Find("[data-testid=binding-brain]").Change("b1");
        cut.Find("[data-testid=binding-ci]").Change("");
        cut.Find("[data-testid=binding-stack-labels]").Change("node, dotnet");
        await SaveAsync(cut);

        saved.Should().BeEquivalentTo(new UiRepositoryBinding("b1", false, null, ["node", "dotnet"], true));
        cut.Find("[data-testid=binding-card] .status-success").TextContent.Should().Be("Binding saved. Changes apply from the next poll cycle.");
        _settings.Verify(c => c.SaveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<PipelineJobTemplate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OnOwnedConnections_AProjectAdminSwitchesTheRepositoryAndItsTriage()
    {
        UiRepositoryBinding? saved = null;
        _connections.Setup(c => c.SaveBindingAsync(Shop, "t1", It.IsAny<UiRepositoryBinding>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, UiRepositoryBinding b, CancellationToken _) => saved = b).Returns(Task.CompletedTask);
        var cut = Show(ProjectAdmin, Shop, Shop, Shop);

        cut.FindAll("[data-testid=binding-enabled-readonly], [data-testid=binding-ci-warning]").Should().BeEmpty();
        cut.FindAll("input[aria-label='Enable Triage for Api']").Should().ContainSingle();
        cut.Find("input[aria-label='Enable Api']").Change(false);
        await SaveAsync(cut);

        saved!.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task AProjectAdmin_SavesEveryFieldOfTheCard()
    {
        UiRepositoryBinding? saved = null;
        _connections.Setup(c => c.SaveBindingAsync(Shop, "t1", It.IsAny<UiRepositoryBinding>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, UiRepositoryBinding b, CancellationToken _) => saved = b).Returns(Task.CompletedTask);
        var cut = Show(ProjectAdmin, Shop, Shop, Shop);

        cut.Find("[data-testid=binding-brain]").Change("b1");
        cut.FindAll("[data-testid=binding-card] label").Single(l => l.TextContent.Trim().StartsWith("Brain read-only", StringComparison.Ordinal)).QuerySelector("input")!.Change(true);
        cut.Find("[data-testid=binding-ci]").Change("c2");
        cut.Find("[data-testid=binding-stack-labels]").Change("node");
        cut.Find("input[aria-label='Enable Api']").Change(false);
        await SaveAsync(cut);

        saved.Should().BeEquivalentTo(new UiRepositoryBinding("b1", true, "c2", ["node"], false));
    }

    /// <summary>Both must be the project's: with one of them global, the switches stay the global admin's.</summary>
    [Theory]
    [InlineData(Shop, null)]
    [InlineData(null, Shop)]
    public void WithOneGlobalConnection_AProjectAdminGetsNoSwitches(string? repoOwner, string? trackerOwner)
    {
        var cut = Show(ProjectAdmin, repoOwner, trackerOwner, Shop);

        cut.Find("[data-testid=binding-enabled-readonly]").TextContent.Should().Contain("Managed by the global admin");
        cut.Find("[data-testid=triage-readonly]").Should().NotBeNull();
        cut.FindAll("input[aria-label='Enable Api'], input[aria-label='Enable Triage for Api']").Should().BeEmpty();
    }

    [Fact]
    public async Task ARefusedBinding_SaysWhy()
    {
        _connections.Setup(c => c.SaveBindingAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<UiRepositoryBinding>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The connection chosen for brain does not exist."));
        var cut = Show(ProjectAdmin);

        await SaveAsync(cut);

        cut.Find("[data-testid=binding-card] .status-error").TextContent.Should().Be("Failed to save: The connection chosen for brain does not exist.");
    }

    [Fact]
    public void AConnectionThatIsGone_StaysSelected()
    {
        _template = _template with { BrainProviderId = "0123456789abcdef" };

        Options(Show(ProjectAdmin), "binding-brain").Should().Contain(("Global brains", "Unknown (012345678...)"));
    }

    [Theory]
    [InlineData(AccessRole.Operator)]
    [InlineData(AccessRole.ReadOnly)]
    public void OtherRoles_ReadTheCard(AccessRole role)
    {
        var cut = Show(TestAccess.Scoped((Shop, role)), Shop, Shop, Shop);

        cut.FindAll("[data-testid=binding-card] select, [data-testid=binding-card] input, [data-testid=binding-card] button").Should().BeEmpty();
        _connections.Verify(c => c.GetConnectionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Global admin ────────────────────────────────────────────────────

    [Fact]
    public void TheGlobalAdmin_IsNeverOfferedAnotherProjectsConnections()
    {
        var cut = Show(GlobalAdmin);

        Options(cut, "binding-brain").Should().Equal(("Global brains", "Name of g1"), ("Project brains", "Name of b1"));
        Options(cut, "binding-ci").Should().Equal(("Global CI connections", "Name of c1"));
        cut.FindAll("[data-testid=binding-ci-warning]").Should().BeEmpty();
    }

    [Fact]
    public async Task TheGlobalAdmin_HandsTheGlobalConnectionsOver_AfterAConfirmation()
    {
        var owner = (string?)null;
        var cut = Show(GlobalAdmin, repoOwner: null, trackerOwner: Shop, ciOwner: null);
        cut.Find("[data-testid=hand-over]").Click();
        cut.Find("[data-testid=hand-over-confirm] p").TextContent.Should().Be(
            "The admins of \"Web shop\" can then change these connections, switch the repository on and off, and remove it: \"Name of r1\", \"Name of c1\".");
        cut.Find("[data-testid=hand-over-confirm] .btn-cancel").Click();
        _providers.Verify(c => c.SetOwnerAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        _providers.Setup(c => c.SetOwnerAsync(It.Is<IReadOnlyList<string>>(ids => ids.SequenceEqual(new[] { "r1", "c1" })), Shop, It.IsAny<CancellationToken>()))
            .Callback(() => owner = Shop).Returns(Task.CompletedTask);
        cut.Find("[data-testid=hand-over]").Click();
        await cut.Find("[data-testid=hand-over-confirm] .btn-save").ClickAsync(new());

        owner.Should().Be(Shop);
        cut.Find("[data-testid=binding-card] .status-success").TextContent.Should().Be("The admins of \"Web shop\" manage this repository now.");
    }

    [Fact]
    public async Task ABlockedHandOver_NamesWhatBlocksIt()
    {
        _providers.Setup(c => c.SetOwnerAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("\"Name of c1\" is also used by template \"Ledger\" (CI). Only one project can own a connection."));
        var cut = Show(GlobalAdmin);

        cut.Find("[data-testid=hand-over]").Click();
        await cut.Find("[data-testid=hand-over-confirm] .btn-save").ClickAsync(new());

        cut.Find("[data-testid=binding-card] .status-error").TextContent.Should().StartWith("\"Name of c1\" is also used by template \"Ledger\"");
    }

    /// <summary>The Default project has no admins of its own, so there is nobody to hand a repository to.</summary>
    [Fact]
    public void ARepositoryOfTheDefaultProject_IsNotOfferedToIt()
    {
        var cut = Show(GlobalAdmin, project: WellKnownIds.DefaultProjectId);

        cut.FindAll("[data-testid=binding-card] optgroup").Should().NotBeEmpty("there is another project");
        cut.FindAll("[data-testid=hand-over]").Should().BeEmpty();
    }

    [Fact]
    public void AHandedOverRepository_IsNotOfferedAgain() =>
        Show(GlobalAdmin, Shop, Shop, Shop).FindAll("[data-testid=hand-over]").Should().BeEmpty();

    [Fact]
    public void WithoutProjects_TheCardSaysNothingAboutThem()
    {
        var cut = Show(GlobalAdmin, project: WellKnownIds.DefaultProjectId, isOnlyProject: true);

        cut.FindAll("optgroup, [data-testid=hand-over], [data-testid=own-brain-hint]").Should().BeEmpty();
        cut.Find("[data-testid=brain-sharing-hint]").GetAttribute("title").Should().StartWith("Every repository that uses a brain");
        cut.Find("[data-testid=binding-card]").TextContent.ToLowerInvariant().Should().NotContain("global brain").And.NotContain("project brain");
    }
}
