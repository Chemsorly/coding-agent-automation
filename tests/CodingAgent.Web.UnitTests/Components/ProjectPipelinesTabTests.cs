using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Connections;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Tests for the Pipelines tab of a project (spec 062 DD10): what each role can do with a pipeline there, and what it shows of its connections.</summary>
public sealed class ProjectPipelinesTabTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private const string Payments = "0a620000-0000-4000-8000-00000000000b";

    private static readonly PipelineProject Project = new() { Id = Shop, Name = "Web shop", TemplateIds = ["t1", "t2"] };
    private static readonly PipelineJobTemplate[] Templates =
    [
        new() { Id = "t1", Name = "Api", RepoProviderId = "r-own", IssueProviderId = "i1", BrainProviderId = "b-own" },
        new() { Id = "t2", Name = "Web", RepoProviderId = "r-global", IssueProviderId = "i2", Enabled = false },
    ];
    private static readonly ProviderConfig Owned = new() { Id = "r-own", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "Own", OwnerProjectId = Shop };

    private static readonly ProviderConfig OwnBrain = new() { Id = "b-own", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, OwnerProjectId = Shop, DisplayName = "Team brain", RepositoryRole = RepositoryRole.Brain };
    private static readonly ProviderConfig GlobalTracker = new() { Id = "i1", Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = "Shared issues" };
    private static readonly UiProjectConnections Page = new([new(Owned, []), new(OwnBrain, [])], [], null, [], [], 0);

    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly Mock<IUiProjectConnectionClient> _connections = ProjectPageClients.Connections(Owned);
    private readonly List<string> _done = [];
    private bool _isRegistered;
    private readonly List<(string Message, bool IsError)> _statuses = [];

    private IRenderedComponent<ProjectPipelinesTab> Show(AccessGrant? grant = null, PipelineProject? project = null, bool withTargets = true)
    {
        // bUnit takes no more services once something is rendered.
        if (!_isRegistered)
        {
            Services.AddTestAccess(grant ?? TestAccess.Global(AccessRole.Admin));
            Services.AddSingleton(_connections.Object);
            Services.AddSingleton(Mock.Of<IUiConsolidationClient>());
            _isRegistered = true;
        }
        return Render<ProjectPipelinesTab>(p => p.Add(t => t.Project, project ?? Project).Add(t => t.Templates, Templates)
            .Add(t => t.MoveTargets, withTargets ? [new PipelineProject { Id = Payments, Name = "Payments" }] : [])
            .Add(t => t.Page, Page).Add(t => t.KnownConnections, [GlobalTracker]).Add(t => t.ConfigClient, _settings.Object)
            .Add(t => t.OnChanged, done => _done.Add(done)).Add(t => t.OnShowStatus, s => _statuses.Add(s)));
    }

    private static AccessGrant ProjectAdmin => TestAccess.Scoped((Shop, AccessRole.Admin));

    [Fact]
    public void EachRepository_LeadsToItsPage_AndTheFormToItsProject()
    {
        var cut = Show();

        cut.FindAll("a.template-name").Select(a => (a.TextContent, a.GetAttribute("href"))).Should().Equal(("Api", "pipelines/t1"), ("Web", "pipelines/t2"));
        cut.FindAll(".badge-disabled-table").Should().ContainSingle("Web is switched off");
        cut.Find("[data-testid=add-pipeline]").GetAttribute("href").Should().Be($"projects/{Shop}/pipelines/new");
        cut.Markup.Should().Contain("Listed by name");
    }

    [Fact]
    public void APipeline_ShowsItsParts_AndOffersAccessOnlyForWhatTheProjectOwns()
    {
        static string[] Row(AngleSharp.Dom.IElement row) => row.QuerySelectorAll(".connection-part, strong, .provider-type, .provider-info ~ .form-hint, .connection-part ~ .form-hint, .provider-actions > *").Select(e => e.TextContent).ToArray();
        string[][] Rows(IRenderedComponent<ProjectPipelinesTab> tab) => tab.FindAll("[data-testid=pipeline-card]")[0].QuerySelectorAll("[data-testid=connection-row]").Select(Row).ToArray();

        var cut = Show(ProjectAdmin);

        Rows(cut).Should().BeEquivalentTo(new string[][]
        {
            ["Repository", "Own", "GitHub", "Check", "Edit"],
            ["Issue tracker", "Shared issues", "Global"],
            ["CI", "None"],
            ["Brain", "Team brain"],
        }, o => o.WithStrictOrdering());
        cut.FindAll("[data-testid=edit-pipeline]").Select(a => a.GetAttribute("href")).Should().Equal("pipelines/t1", "pipelines/t2");
        cut.FindAll("[data-testid=project-brains] [data-testid=connection-row]").Should().ContainSingle("a brain is managed once, however many pipelines use it");
        cut.FindAll("[data-testid=spare-connections]").Should().BeEmpty("a pipeline uses the repository connection");
    }

    [Fact]
    public void AGlobalConnection_LeadsTheGlobalAdminToSettings() =>
        Show().FindAll("[data-testid=pipeline-card]")[0].QuerySelectorAll("a[href^=settings]").Select(a => a.GetAttribute("href"))
            .Should().Equal($"settings?section={SettingsNodes.ProvidersIssue}");

    [Fact]
    public void AnEmptyProject_SaysSo() => Show(project: Project with { TemplateIds = [] }).Markup.Should().Contain("No pipelines yet.");

    [Fact]
    public void TheGlobalAdmin_MovesAndRemovesEveryRepository_AlsoInDefault()
    {
        Show().FindAll(".template-move-select").Should().HaveCount(2);
        Show().FindAll("[data-testid=remove-pipeline]").Should().HaveCount(2);
        Show(project: Project with { Id = WellKnownIds.DefaultProjectId }).FindAll("[data-testid=remove-pipeline]").Should().HaveCount(2);
        Show(withTargets: false).FindAll(".template-move-select").Should().BeEmpty("there is no other project");
    }

    [Fact]
    public void AProjectAdmin_RemovesOnlyWhatTheProjectOwns_AndMovesNothing()
    {
        var cut = Show(ProjectAdmin);

        cut.FindAll(".template-move-select").Should().BeEmpty();
        var row = cut.FindAll("[data-testid=remove-pipeline]").Should().ContainSingle().Which.Closest(".pipeline-card")!;
        row.TextContent.Should().Contain("Api");
    }

    [Fact]
    public async Task Remove_AsksFirst_AndACancelRemovesNothing()
    {
        var cut = Show(ProjectAdmin);

        cut.Find("[data-testid=remove-pipeline]").Click();
        cut.Find("[data-testid=remove-pipeline-confirm] p").TextContent.Should().Be("Remove \"Api\"? Agents stop working on it from the next poll cycle. Its runs and its connections stay.");
        cut.Find("[data-testid=remove-pipeline-confirm] .btn-cancel").Click();
        cut.FindAll("[data-testid=remove-pipeline-confirm]").Should().BeEmpty();
        _connections.Verify(c => c.RemoveRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        cut.Find("[data-testid=remove-pipeline]").Click();
        await cut.Find("[data-testid=remove-pipeline-confirm] .btn-delete").ClickAsync(new());
        _connections.Verify(c => c.RemoveRepositoryAsync(Shop, "t1", It.IsAny<CancellationToken>()), Times.Once);
        _done.Should().Equal("Removed \"Api\".");
    }

    [Fact]
    public async Task TheGlobalAdmin_RemovesThroughTheSettingsRoute_AlsoOnGlobalConnections()
    {
        var cut = Show();

        cut.FindAll("[data-testid=remove-pipeline]")[1].Click();
        await cut.Find("[data-testid=remove-pipeline-confirm] .btn-delete").ClickAsync(new());

        _settings.Verify(c => c.DeleteTemplateAsync(Shop, "t2", It.IsAny<CancellationToken>()), Times.Once);
        _connections.Verify(c => c.RemoveRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AMove_NamesTheTarget_AndARefusalSaysWhy()
    {
        var cut = Show();
        await cut.FindAll(".template-move-select")[0].ChangeAsync(new() { Value = "" });
        await cut.FindAll(".template-move-select")[0].ChangeAsync(new() { Value = Payments });

        _settings.Verify(c => c.MoveTemplateAsync(Shop, Payments, "t1", It.IsAny<CancellationToken>()), Times.Once);
        _done.Should().Equal("Moved \"Api\" to Payments.");

        _settings.Setup(c => c.MoveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<ProjectId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("The connection \"Brain\" moves with this repository, but is also used by template \"Web\" (brain)."));
        await cut.FindAll(".template-move-select")[0].ChangeAsync(new() { Value = Payments });

        _done.Should().ContainSingle("nothing moved the second time");
        cut.FindAll(".template-move-select")[0].GetAttribute("value").Should().BeEmpty("the repository is still here");
        _statuses.Should().Equal(("Failed to move the pipeline: The connection \"Brain\" moves with this repository, but is also used by template \"Web\" (brain).", true));
    }

    // ── On the project page ─────────────────────────────────────────────

    private IRenderedComponent<ProjectDetailSection> ShowPage(PipelineProject? stored, string? tab = null)
    {
        if (!_isRegistered)
        {
            Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
            Services.AddSingleton(_connections.Object);
            Services.AddSingleton(Mock.Of<IUiConsolidationClient>());
            Services.AddSingleton(ProjectPageClients.UiConfig().Object);
            Services.AddSingleton(Mock.Of<IUiProviderClient>(c =>
                c.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig>())));
            _isRegistered = true;
        }
        _settings.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        _settings.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([Project, new PipelineProject { Id = Payments, Name = "Payments" }]);
        _settings.Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Templates);
        _settings.Setup(c => c.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(stored);
        return Render<ProjectDetailSection>(p => p.Add(s => s.ProjectId, Shop).Add(s => s.ConfigClient, _settings.Object).Add(s => s.InitialTab, tab)
            .Add(s => s.OnShowStatus, s => _statuses.Add(s)));
    }

    private static string[] Tabs(IRenderedComponent<ProjectDetailSection> cut) => cut.FindAll(".tab-btn").Select(b => b.TextContent).ToArray();

    [Fact]
    public void TheTab_IsThereForAStoredProjectOnly()
    {
        Tabs(ShowPage(Project)).Should().Contain("Pipelines").And.NotContain("Repositories").And.NotContain("Connections");
        Tabs(ShowPage(null)).Should().NotContain("Pipelines");
    }

    private static async Task SaveOverviewAsync(IRenderedComponent<ProjectDetailSection> cut)
    {
        cut.Find("[data-testid=project-name-input]").Change("Web shop");
        await cut.FindAll("button.btn-save").Single(b => b.TextContent.Trim() == "Save Overview").ClickAsync(new());
    }

    [Fact]
    public async Task TheFirstSaveOfANewProject_BringsTheTab_AndKeepsWhatOtherTabsHold()
    {
        var cut = ShowPage(null);
        cut.FindAll(".tab-btn").First(b => b.TextContent == "Settings").Click();
        cut.Find(".provider-form textarea").Change("Use tabs");
        cut.FindAll(".tab-btn").First(b => b.TextContent == "Overview").Click();

        await SaveOverviewAsync(cut);

        Tabs(cut).Should().Contain("Pipelines");
        _statuses.Should().Equal(("Project overview saved.", false));
        cut.FindAll(".tab-btn").First(b => b.TextContent == "Settings").Click();
        cut.Find(".provider-form textarea").GetAttribute("value").Should().Be("Use tabs");
        cut.FindAll(".tab-btn").First(b => b.TextContent == "Pipelines").Click();
        cut.Find("[data-testid=add-pipeline]").GetAttribute("href").Should().Be($"projects/{Shop}/pipelines/new");
        cut.FindAll("button.btn-add").Should().ContainSingle("the project can add its own connections");

        cut.FindAll(".tab-btn").First(b => b.TextContent == "Overview").Click();
        await SaveOverviewAsync(cut);
        _connections.Verify(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>()), Times.Once, "a later save changes no connections");
    }

    [Fact]
    public async Task ANewProjectWhoseConnectionsCannotBeRead_IsStillSaved()
    {
        _connections.Setup(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("no connection"));
        var cut = ShowPage(null);

        await SaveOverviewAsync(cut);

        _statuses.Should().Equal(("Project overview saved. Reload the page to add pipelines: no connection", true));
        Tabs(cut).Should().NotContain("Pipelines");
    }

    [Fact]
    public void ALink_OpensTheTab_AndAStatusDoesNotSwitchBack()
    {
        var cut = ShowPage(Project, "pipelines");
        cut.FindComponents<ProjectPipelinesTab>().Should().ContainSingle();

        cut.FindAll(".tab-btn").First(b => b.TextContent == "Secrets").Click();
        cut.Render(p => p.Add(s => s.InitialTab, "pipelines"));

        cut.FindComponents<ProjectPipelinesTab>().Should().BeEmpty("the user chose another tab since");
    }

    [Fact]
    public async Task AfterAMove_ThePageIsReadAgain()
    {
        var cut = ShowPage(Project, "pipelines");
        _settings.Setup(c => c.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(Project with { TemplateIds = ["t2"] });

        await cut.FindAll(".template-move-select")[0].ChangeAsync(new() { Value = Payments });

        cut.FindAll("a.template-name").Select(a => a.TextContent).Should().Equal("Web");
        _statuses.Should().Equal(("Moved \"Api\" to Payments.", false));
    }

    /// <summary>Every change on the tab reads the page again, so that must not drop what the user typed on another tab.</summary>
    [Fact]
    public async Task AChangeOnTheTab_KeepsUnsavedEditsOfTheOtherTabs()
    {
        var cut = ShowPage(Project with { Description = "Stored" });
        void Open(string tab) => cut.FindAll(".tab-btn").First(b => b.TextContent == tab).Click();
        cut.Find("[data-testid=project-description-input]").Change("Typed");
        Open("Settings");
        cut.Find(".provider-form textarea").Change("Use tabs");
        Open("Pipelines");
        var renamed = new ProviderConfig { Id = "r-own", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "Renamed", OwnerProjectId = Shop };
        _connections.Setup(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(new UiProjectConnections([new(renamed, [])], [], null, [], [], 0));
        _settings.Setup(c => c.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(Project with { Description = "Stored", TemplateIds = ["t1"] });

        await cut.FindAll(".template-move-select")[1].ChangeAsync(new() { Value = Payments });

        cut.FindAll("a.template-name").Select(a => a.TextContent).Should().Equal("Api");
        cut.Find("[data-testid=connection-row] strong").TextContent.Should().Be("Renamed");
        Open("Settings");
        cut.Find(".provider-form textarea").GetAttribute("value").Should().Be("Use tabs");
        Open("Overview");
        cut.Find("[data-testid=project-description-input]").GetAttribute("value").Should().Be("Typed");

        // What is saved now combines the typed text with the pipelines as they are after the change.
        await SaveOverviewAsync(cut);
        _settings.Verify(c => c.SaveProjectAsync(
            It.Is<PipelineProject>(p => p.Description == "Typed" && p.TemplateIds.SequenceEqual(new[] { "t1" })), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task AChangeOnTheTab_KeepsAnOpenServerForm()
    {
        var cut = ShowPage(Project);
        void Open(string tab) => cut.FindAll(".tab-btn").First(b => b.TextContent == tab).Click();
        Open("MCP Servers");
        cut.Find(".btn-add").Click();
        cut.Find("input[placeholder='e.g. context7']").Change("typed");
        Open("Pipelines");

        await cut.FindAll(".template-move-select")[0].ChangeAsync(new() { Value = Payments });
        Open("MCP Servers");

        _statuses.Should().Equal([("Moved \"Api\" to Payments.", false)], "the page was read again");
        cut.Find("input[placeholder='e.g. context7']").GetAttribute("value").Should().Be("typed");
    }

    // ── A row and its form ──────────────────────────────────────────────

    [Fact]
    public async Task LeavingTheTab_EndsACheck_ButNotASave()
    {
        CancellationToken check = default, save = default;
        _connections.Setup(c => c.CheckConnectionAsync(Shop, "r-own", It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string? _, ProviderConfig _, CancellationToken t) => check = t).Returns(new TaskCompletionSource<UiProviderCheck>().Task);
        _connections.Setup(c => c.AddConnectionAsync(Shop, It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Callback((string _, ProviderConfig _, CancellationToken t) => save = t).Returns(new TaskCompletionSource<UiSavedConnection>().Task);
        var cut = Show(ProjectAdmin);

        _ = cut.FindAll("[data-testid=connection-row] button").First(b => b.TextContent == "Check").ClickAsync(new());
        cut.FindAll("button.btn-add").Single().Click();
        cut.Find("[data-testid=connection-provider]").Change(ProviderTypes.GitLab);
        cut.Find("[data-testid=connection-name]").Input("Team");
        void Enter(string label, string value) => cut.FindAll("[data-testid=connection-part] .form-group")
            .Single(g => g.QuerySelector("label")!.TextContent.Trim() == label).QuerySelector("input")!.Input(value);
        Enter("Access Token", "glpat");
        Enter("Project ID", "42");
        _ = cut.Find("[data-testid=connection-form] .btn-save").ClickAsync(new());
        _connections.Verify(c => c.AddConnectionAsync(Shop, It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()), Times.Once, cut.Markup);
        check.IsCancellationRequested.Should().BeFalse();

        await DisposeComponentsAsync();

        check.IsCancellationRequested.Should().BeTrue();
        save.IsCancellationRequested.Should().BeFalse("the user started the save, and it reports itself to the page");
    }

    /// <summary>Another kind starts with an empty draft, so the repositories the old credentials reached must not be offered.</summary>
    [Fact]
    public async Task AnotherUse_ForgetsTheFetchedRepositories_AlsoThoseStillOnTheirWay()
    {
        _connections.Setup(c => c.ListRepositoriesAsync(Shop, It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new UiRepository("acme/api", "acme", "api")]);
        var cut = Show(ProjectAdmin);
        cut.FindAll("button.btn-add").Single().Click();
        AngleSharp.Dom.IElement Fetch() => cut.FindAll("[data-testid=connection-form] button").First(b => b.TextContent.Contains("Fetch"));
        void UseAs(string label) => cut.Find("[data-testid=connection-purpose]").Change(
            cut.FindAll("[data-testid=connection-purpose] option").First(o => o.TextContent == label).GetAttribute("value"));
        await Fetch().ClickAsync(new());
        cut.Markup.Should().Contain("1 repositories found");

        UseAs("Issue tracker");
        cut.Markup.Should().NotContain("repositories found").And.NotContain("acme/api");

        var late = new TaskCompletionSource<IReadOnlyList<UiRepository>>();
        _connections.Setup(c => c.ListRepositoriesAsync(Shop, It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).Returns(late.Task);
        var fetching = Fetch().ClickAsync(new());
        UseAs("CI");
        late.SetResult([new UiRepository("acme/api", "acme", "api")]);
        await fetching;
        cut.Markup.Should().NotContain("repositories found").And.NotContain("acme/api");
    }

    [Fact]
    public void SeveralProjects_AreAskedForOnThePipelinesPage()
    {
        var opened = new List<string>();
        Services.AddTestAccess();
        PipelineProject[] targets = [new() { Id = Shop, Name = "Web shop" }, new() { Id = Payments, Name = "Payments" }];
        var cut = Render<TemplateTableSection>(p => p.Add(t => t.Templates, []).Add(t => t.Projects, targets).Add(t => t.CanEdit, false).Add(t => t.AddTargets, targets)
            .Add(t => t.OnAddPipeline, id => opened.Add(id)));

        cut.Find("button.btn-add").Click();
        opened.Should().BeEmpty();
        cut.Find("#add-pipeline-target").Change(Payments);
        cut.Find("[data-testid=add-pipeline-project] .btn-save").Click();

        opened.Should().Equal(Payments);
    }

    [Fact]
    public void WhoAdministersNoProject_GetsNoButtonOnThePipelinesPage()
    {
        Services.AddTestAccess();
        Render<TemplateTableSection>(p => p.Add(t => t.Templates, []).Add(t => t.CanEdit, false)).FindAll("button.btn-add").Should().BeEmpty();
    }
}
