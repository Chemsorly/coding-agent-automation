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

/// <summary>Tests for the Repositories tab of a project (spec 062 DD10): what each role can do with a repository there.</summary>
public sealed class ProjectRepositoriesTabTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private const string Payments = "0a620000-0000-4000-8000-00000000000b";

    private static readonly PipelineProject Project = new() { Id = Shop, Name = "Web shop", TemplateIds = ["t1", "t2"] };
    private static readonly PipelineJobTemplate[] Templates =
    [
        new() { Id = "t1", Name = "Api", RepoProviderId = "r-own", IssueProviderId = "i1" },
        new() { Id = "t2", Name = "Web", RepoProviderId = "r-global", IssueProviderId = "i2", Enabled = false },
    ];
    private static readonly ProviderConfig Owned = new() { Id = "r-own", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "Own", OwnerProjectId = Shop };

    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly Mock<IUiProjectConnectionClient> _connections = ProjectPageClients.Connections(Owned);
    private readonly List<string> _done = [];
    private bool _isRegistered;
    private readonly List<(string Message, bool IsError)> _statuses = [];

    private IRenderedComponent<ProjectRepositoriesTab> Show(AccessGrant? grant = null, PipelineProject? project = null, bool withTargets = true)
    {
        // bUnit takes no more services once something is rendered.
        if (!_isRegistered)
        {
            Services.AddTestAccess(grant ?? TestAccess.Global(AccessRole.Admin));
            Services.AddSingleton(_connections.Object);
            _isRegistered = true;
        }
        return Render<ProjectRepositoriesTab>(p => p.Add(t => t.Project, project ?? Project).Add(t => t.Templates, Templates)
            .Add(t => t.MoveTargets, withTargets ? [new PipelineProject { Id = Payments, Name = "Payments" }] : [])
            .Add(t => t.OwnedConnections, [Owned]).Add(t => t.ConfigClient, _settings.Object)
            .Add(t => t.OnChanged, done => _done.Add(done)).Add(t => t.OnShowStatus, s => _statuses.Add(s)));
    }

    private static AccessGrant ProjectAdmin => TestAccess.Scoped((Shop, AccessRole.Admin));

    [Fact]
    public void EachRepository_LeadsToItsPage_AndTheFormToItsProject()
    {
        var cut = Show();

        cut.FindAll("a.template-name").Select(a => (a.TextContent, a.GetAttribute("href"))).Should().Equal(("Api", "pipelines/t1"), ("Web", "pipelines/t2"));
        cut.FindAll(".badge-disabled-table").Should().ContainSingle("Web is switched off");
        cut.Find("[data-testid=add-repository]").GetAttribute("href").Should().Be($"projects/{Shop}/repositories/new");
        cut.Markup.Should().Contain("Listed by name");
    }

    [Fact]
    public void AnEmptyProject_SaysSo() => Show(project: Project with { TemplateIds = [] }).Markup.Should().Contain("No repositories yet.");

    [Fact]
    public void TheGlobalAdmin_MovesAndRemovesEveryRepository_AlsoInDefault()
    {
        Show().FindAll(".template-move-select").Should().HaveCount(2);
        Show().FindAll("[data-testid=remove-repository]").Should().HaveCount(2);
        Show(project: Project with { Id = WellKnownIds.DefaultProjectId }).FindAll("[data-testid=remove-repository]").Should().HaveCount(2);
        Show(withTargets: false).FindAll(".template-move-select").Should().BeEmpty("there is no other project");
    }

    [Fact]
    public void AProjectAdmin_RemovesOnlyWhatTheProjectOwns_AndMovesNothing()
    {
        var cut = Show(ProjectAdmin);

        cut.FindAll(".template-move-select").Should().BeEmpty();
        var row = cut.FindAll("[data-testid=remove-repository]").Should().ContainSingle().Which.Closest(".template-row")!;
        row.TextContent.Should().Contain("Api");
    }

    [Fact]
    public async Task Remove_AsksFirst_AndACancelRemovesNothing()
    {
        var cut = Show(ProjectAdmin);

        cut.Find("[data-testid=remove-repository]").Click();
        cut.Find("[data-testid=remove-repository-confirm] p").TextContent.Should().Be("Remove \"Api\"? Agents stop working on it. Its runs and its connections stay.");
        cut.Find("[data-testid=remove-repository-confirm] .btn-cancel").Click();
        cut.FindAll("[data-testid=remove-repository-confirm]").Should().BeEmpty();
        _connections.Verify(c => c.RemoveRepositoryAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        cut.Find("[data-testid=remove-repository]").Click();
        await cut.Find("[data-testid=remove-repository-confirm] .btn-delete").ClickAsync(new());
        _connections.Verify(c => c.RemoveRepositoryAsync(Shop, "t1", It.IsAny<CancellationToken>()), Times.Once);
        _done.Should().Equal("Removed \"Api\".");
    }

    [Fact]
    public async Task TheGlobalAdmin_RemovesThroughTheSettingsRoute_AlsoOnGlobalConnections()
    {
        var cut = Show();

        cut.FindAll("[data-testid=remove-repository]")[1].Click();
        await cut.Find("[data-testid=remove-repository-confirm] .btn-delete").ClickAsync(new());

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
        _statuses.Should().Equal(("Failed to move the repository: The connection \"Brain\" moves with this repository, but is also used by template \"Web\" (brain).", true));
    }

    // ── On the project page ─────────────────────────────────────────────

    private IRenderedComponent<ProjectDetailSection> ShowPage(PipelineProject? stored, string? tab = null)
    {
        if (!_isRegistered)
        {
            Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
            Services.AddSingleton(_connections.Object);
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
        Tabs(ShowPage(Project)).Should().Contain("Repositories").And.NotContain("Templates");
        Tabs(ShowPage(null)).Should().NotContain("Repositories");
    }

    [Fact]
    public void ALink_OpensTheTab_AndAStatusDoesNotSwitchBack()
    {
        var cut = ShowPage(Project, "repositories");
        cut.FindComponents<ProjectRepositoriesTab>().Should().ContainSingle();

        cut.FindAll(".tab-btn").First(b => b.TextContent == "Secrets").Click();
        cut.Render(p => p.Add(s => s.InitialTab, "repositories"));

        cut.FindComponents<ProjectRepositoriesTab>().Should().BeEmpty("the user chose another tab since");
    }

    [Fact]
    public async Task AfterAMove_ThePageIsReadAgain()
    {
        var cut = ShowPage(Project, "repositories");
        _settings.Setup(c => c.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(Project with { TemplateIds = ["t2"] });

        await cut.FindAll(".template-move-select")[0].ChangeAsync(new() { Value = Payments });

        cut.FindAll("a.template-name").Select(a => a.TextContent).Should().Equal("Web");
        _statuses.Should().Equal(("Moved \"Api\" to Payments.", false));
    }

    [Fact]
    public void SeveralProjects_AreAskedForOnThePipelinesPage()
    {
        var opened = new List<string>();
        Services.AddTestAccess();
        PipelineProject[] targets = [new() { Id = Shop, Name = "Web shop" }, new() { Id = Payments, Name = "Payments" }];
        var cut = Render<TemplateTableSection>(p => p.Add(t => t.Templates, []).Add(t => t.Projects, targets).Add(t => t.CanEdit, false).Add(t => t.AddTargets, targets)
            .Add(t => t.OnAddRepository, id => opened.Add(id)));

        cut.Find("button.btn-add").Click();
        opened.Should().BeEmpty();
        cut.Find("#add-repository-target").Change(Payments);
        cut.Find("[data-testid=add-repository-project] .btn-save").Click();

        opened.Should().Equal(Payments);
    }

    [Fact]
    public void WhoAdministersNoProject_GetsNoButtonOnThePipelinesPage()
    {
        Services.AddTestAccess();
        Render<TemplateTableSection>(p => p.Add(t => t.Templates, []).Add(t => t.CanEdit, false)).FindAll("button.btn-add").Should().BeEmpty();
    }
}
