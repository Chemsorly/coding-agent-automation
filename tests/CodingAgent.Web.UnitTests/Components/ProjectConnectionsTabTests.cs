using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Connections;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Tests for the Connections tab of a project (spec 062 5.1).</summary>
public sealed class ProjectConnectionsTabTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";

    private readonly Mock<IUiProjectConnectionClient> _client = new();
    private readonly Mock<IUiConsolidationClient> _consolidation = new();
    private readonly List<string> _done = [];
    private readonly List<(string Message, bool IsError)> _statuses = [];
    private bool _isRegistered;

    private static UiProjectConnection Row(
        string name, ProviderKind kind, RepositoryRole role = RepositoryRole.Work, string? use = null, string? review = null, string? noReview = null, string type = ProviderTypes.GitHub) => new(
        new ProviderConfig
        {
            Id = name, Kind = kind, ProviderType = type, DisplayName = name, RepositoryRole = role, OwnerProjectId = Shop,
            Settings = type == ProviderTypes.GitLab
                ? new() { [ProviderSettingKeys.ApiUrl] = "https://gitlab.com", [ProviderSettingKeys.AccessToken] = "****", [ProviderSettingKeys.ProjectId] = "3907" }
                : new()
                {
                    [ProviderSettingKeys.ApiUrl] = "https://api.github.com", [ProviderSettingKeys.ClientId] = "Iv1.shop", [ProviderSettingKeys.InstallationId] = "42",
                    [ProviderSettingKeys.PrivateKeyBase64] = "****", [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = "storefront"
                }
        }, use is null ? [] : [use], review, noReview);

    private static UiProjectConnections PageWith(params UiProjectConnection[] rows) => new(rows, [], null, ["https://api.github.com"], [], 7);

    private IRenderedComponent<ProjectConnectionsTab> Show(UiProjectConnections page, AccessGrant? grant = null)
    {
        if (!_isRegistered)
        {
            Services.AddTestAccess(grant ?? TestAccess.Scoped((Shop, AccessRole.Admin)));
            Services.AddSingleton(_client.Object);
            Services.AddSingleton(_consolidation.Object);
            _isRegistered = true;
        }
        return Render<ProjectConnectionsTab>(p => p.Add(t => t.ProjectId, Shop).Add(t => t.Page, page)
            .Add(t => t.OnChanged, d => _done.Add(d)).Add(t => t.OnShowStatus, s => _statuses.Add(s)));
    }

    private static AngleSharp.Dom.IElement Button(IRenderedComponent<ProjectConnectionsTab> cut, string text) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text);

    private static AngleSharp.Dom.IElement Field(IRenderedComponent<ProjectConnectionsTab> cut, string label) =>
        cut.FindAll("[data-testid=connection-form] .form-group").Single(g => g.QuerySelector("label")!.TextContent.Trim() == label).QuerySelector("input, select")!;

    // ── The list ────────────────────────────────────────────────────────

    [Fact]
    public void TheConnections_StandInTheirGroups_WithPlaceAndUses()
    {
        var cut = Show(PageWith(
            Row("storefront", ProviderKind.Repository, use: "template \"storefront\" (repository)"),
            Row("old-shop", ProviderKind.Repository, type: ProviderTypes.GitLab),
            Row("Team brain", ProviderKind.Repository, RepositoryRole.Brain, noReview: "No repository uses this brain."),
            Row("issues", ProviderKind.Issue), Row("builds", ProviderKind.Pipeline)));

        cut.FindAll("h4").Select(h => h.TextContent).Should().Equal("Repository connections", "Brains", "Issue trackers", "CI");
        cut.FindAll("[data-testid=connections-repository] .provider-detail").Select(d => d.TextContent)
            .Should().Equal("acme/storefront → main", "gitlab.com · project 3907 → main");
        cut.Find("[data-testid=connections-tracker] .provider-detail").TextContent.Should().Be("acme/storefront");
        cut.FindAll("[data-testid=connection-uses]").Select(u => u.TextContent).Take(2).Should().Equal("Used by template \"storefront\" (repository)", "Not used");
        cut.Markup.Should().Contain("Project connections");
    }

    [Fact]
    public void AnEmptyProject_SaysSo_AndLeadsToTheForm()
    {
        var cut = Show(PageWith());

        cut.Find(".monitoring-empty").TextContent.Should().Be("No connections yet.");
        cut.FindAll("h4").Should().BeEmpty();
        cut.Find("a").GetAttribute("href").Should().Be($"projects/{Shop}/repositories/new");
    }

    [Theory]
    [InlineData(0, "Automatic review is off")]
    [InlineData(1, "Reviewed automatically after 1 run")]
    [InlineData(7, "Reviewed automatically after 7 runs")]
    public void ABrain_SaysWhenItIsReviewed(int runs, string expected) =>
        Show(PageWith(Row("Team brain", ProviderKind.Repository, RepositoryRole.Brain)) with { BrainReviewAfterRuns = runs })
            .Find("[data-testid=brain-review]").TextContent.Should().Be(expected);

    [Fact]
    public void EachKind_HasItsOwnActions()
    {
        string[] Actions(UiProjectConnection row) => Show(PageWith(row)).FindAll(".provider-actions button").Select(b => b.TextContent).ToArray();

        Actions(Row("r", ProviderKind.Repository)).Should().Equal("Check", "Edit", "Delete");
        Actions(Row("b", ProviderKind.Repository, RepositoryRole.Brain)).Should().Equal("Review now", "Check", "Edit", "Delete");
        Actions(Row("t", ProviderKind.Issue)).Should().Equal("Create labels", "Check", "Edit", "Delete");
        Actions(Row("c", ProviderKind.Pipeline)).Should().Equal("Check", "Edit", "Delete");
    }

    // ── Delete ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AUsedConnection_CannotBeDeleted_AndSaysWhy()
    {
        var used = Button(Show(PageWith(Row("r", ProviderKind.Repository, use: "template \"Api\" (repository)"))), "Delete");
        used.HasAttribute("disabled").Should().BeTrue();
        used.GetAttribute("title").Should().Be("In use: template \"Api\" (repository)");

        var cut = Show(PageWith(Row("spare", ProviderKind.Repository)));
        Button(cut, "Delete").Click();
        cut.Find("[data-testid=delete-connection-confirm] p").TextContent.Should().Be("Delete the connection \"spare\"?");
        await cut.Find("[data-testid=delete-connection-confirm] .btn-delete").ClickAsync(new());

        _client.Verify(c => c.DeleteConnectionAsync(Shop, "spare", It.IsAny<CancellationToken>()), Times.Once);
        _done.Should().Equal("Connection \"spare\" deleted.");
    }

    [Fact]
    public async Task ARefusedDelete_SaysWhy()
    {
        _client.Setup(c => c.DeleteConnectionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("\"spare\" is used by 1 queued or running job."));
        var cut = Show(PageWith(Row("spare", ProviderKind.Repository)));

        Button(cut, "Delete").Click();
        await cut.Find("[data-testid=delete-connection-confirm] .btn-delete").ClickAsync(new());

        _statuses.Should().Equal(("\"spare\" is used by 1 queued or running job.", true));
        _done.Should().BeEmpty();
    }

    // ── Check, labels, review ───────────────────────────────────────────

    [Theory]
    [InlineData(true, "status-success")]
    [InlineData(false, "status-error")]
    public async Task ACheck_SendsTheMaskAsItCame_AndAnswersBelowTheRow(bool passes, string css)
    {
        ProviderConfig? sent = null;
        _client.Setup(c => c.CheckConnectionAsync(Shop, "issues", It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string? _, ProviderConfig d, CancellationToken _) => sent = d).ReturnsAsync(new UiProviderCheck(passes, "said so"));
        var cut = Show(PageWith(Row("issues", ProviderKind.Issue)));

        await Button(cut, "Check").ClickAsync(new());

        sent!.Settings[ProviderSettingKeys.PrivateKeyBase64].Should().Be("****");
        cut.Find($"[data-testid=connection-row] .settings-status.{css}").TextContent.Should().Be("said so");
    }

    [Fact]
    public async Task WhileARowIsAsked_ItsButtonsWait_AndAFailureEndsThat()
    {
        var answer = new TaskCompletionSource<bool>();
        _client.Setup(c => c.EnsureAgentLabelsAsync(Shop, "issues", It.IsAny<CancellationToken>())).Returns(answer.Task);
        var cut = Show(PageWith(Row("issues", ProviderKind.Issue)));

        var click = Button(cut, "Create labels").ClickAsync(new());
        cut.FindAll(".provider-actions button").Should().OnlyContain(b => b.HasAttribute("disabled"));
        answer.SetException(new InvalidOperationException("no access"));
        await click;

        cut.FindAll(".provider-actions button").Should().OnlyContain(b => !b.HasAttribute("disabled"));
        cut.Find(".settings-status.status-error").TextContent.Should().Be("no access");
    }

    [Theory]
    [InlineData(true, "The agent labels exist.")]
    [InlineData(false, "Some agent labels could not be created. Check the permissions of the app or token.")]
    public async Task CreateLabels_SaysWhetherAllExist(bool all, string expected)
    {
        _client.Setup(c => c.EnsureAgentLabelsAsync(Shop, "issues", It.IsAny<CancellationToken>())).ReturnsAsync(all);
        var cut = Show(PageWith(Row("issues", ProviderKind.Issue)));

        await Button(cut, "Create labels").ClickAsync(new());

        cut.Find(".settings-status").TextContent.Should().Be(expected);
    }

    [Fact]
    public async Task ReviewNow_StartsFromTheRepositoryTheApiNamed_OrSaysWhyNot()
    {
        var blocked = Button(Show(PageWith(Row("b", ProviderKind.Repository, RepositoryRole.Brain, noReview: "No repository uses this brain."))), "Review now");
        blocked.HasAttribute("disabled").Should().BeTrue();
        blocked.GetAttribute("title").Should().Be("No repository uses this brain.");

        _consolidation.Setup(c => c.TriggerAsync(ConsolidationRunType.BrainConsolidation, "t9", false, RefactoringScanFocus.All, It.IsAny<CancellationToken>()))
            .ReturnsAsync("Brain Consolidation queued — waiting for an idle agent.");
        var cut = Show(PageWith(Row("b", ProviderKind.Repository, RepositoryRole.Brain, review: "t9")));
        await Button(cut, "Review now").ClickAsync(new());

        cut.Find(".settings-status.status-success").TextContent.Should().StartWith("Brain Consolidation queued");
    }

    // ── Add and edit ────────────────────────────────────────────────────

    [Fact]
    public async Task ABrain_IsAddedHere_WithItsPermissions()
    {
        ProviderConfig? sent = null;
        _client.Setup(c => c.AddConnectionAsync(Shop, It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Callback((string _, ProviderConfig d, CancellationToken _) => sent = d).ReturnsAsync(new UiSavedConnection("new", "ok"));
        var cut = Show(PageWith());

        cut.Find(".btn-add").Click();
        cut.FindAll("[data-testid=connection-purpose] option").Select(o => o.TextContent).Should().Equal("Repository", "Brain", "Issue tracker", "CI");
        cut.Find("[data-testid=allowed-servers]").TextContent.Should().Contain("https://api.github.com");
        cut.Find("[data-testid=connection-provider]").Change(ProviderTypes.GitLab);
        Field(cut, "Access Token").Input("glpat");
        cut.Find("[data-testid=connection-purpose]").Change("brain");
        cut.Find("[data-testid=connection-permissions]").TextContent.Should().Contain("may push to the base branch");
        cut.Find("[data-testid=connection-name]").Input("Team brain");
        Field(cut, "Project ID").Input("12");
        await Button(cut, "Save").ClickAsync(new());

        (sent!.DisplayName, sent.Kind, sent.RepositoryRole, sent.ProviderType).Should().Be(("Team brain", ProviderKind.Repository, RepositoryRole.Brain, ProviderTypes.GitLab));
        sent.Settings.Should().Contain(ProviderSettingKeys.AccessToken, "glpat").And.Contain(ProviderSettingKeys.BaseBranch, "main");
        _done.Should().Equal("Connection \"Team brain\" saved.");
        cut.FindAll("[data-testid=connection-form]").Should().BeEmpty();
    }

    [Fact]
    public void AnotherKind_StartsWithItsOwnFields()
    {
        var cut = Show(PageWith());
        cut.Find(".btn-add").Click();
        Field(cut, "Base Branch").Should().NotBeNull();

        cut.Find("[data-testid=connection-purpose]").Change("ci");

        cut.FindAll("[data-testid=connection-form] label").Select(l => l.TextContent).Should().NotContain("Base Branch");
    }

    [Fact]
    public async Task ARename_SendsTheMaskAsItCame()
    {
        ProviderConfig? sent = null;
        _client.Setup(c => c.ChangeConnectionAsync(Shop, "issues", It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string _, ProviderConfig d, CancellationToken _) => sent = d).ReturnsAsync(new UiSavedConnection("issues", ""));
        var cut = Show(PageWith(Row("issues", ProviderKind.Issue)));

        Button(cut, "Edit").Click();
        cut.Find("[data-testid=connection-form] h4").TextContent.Should().Be("Edit \"issues\"");
        cut.FindAll("[data-testid=connection-purpose]").Should().BeEmpty("a connection keeps its kind");
        cut.Find("[data-testid=connection-name]").Input("Tracker");
        await Button(cut, "Save").ClickAsync(new());

        sent!.DisplayName.Should().Be("Tracker");
        sent.Settings.Should().Equal(Row("issues", ProviderKind.Issue).Connection.Settings);
        _done.Should().Equal("Connection \"Tracker\" saved.");
    }

    [Fact]
    public async Task ARefusedSave_KeepsTheForm()
    {
        _client.Setup(c => c.ChangeConnectionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Enter the credentials again. A stored credential only works for the repository it was entered for."));
        var cut = Show(PageWith(Row("issues", ProviderKind.Issue)));
        Button(cut, "Edit").Click();
        Field(cut, "Repository").Input("");
        await Button(cut, "Save").ClickAsync(new());
        cut.Find("[data-testid=connection-form-error]").TextContent.Should().Be("Repository is required.");

        Field(cut, "Repository").Input("other");
        await Button(cut, "Save").ClickAsync(new());

        cut.Find("[data-testid=connection-form-error]").TextContent.Should().StartWith("Enter the credentials again.");
        Field(cut, "Repository").GetAttribute("value").Should().Be("other");
        _done.Should().BeEmpty();
    }

    [Fact]
    public void EditingAnotherConnection_ShowsItsValues()
    {
        var cut = Show(PageWith(Row("storefront", ProviderKind.Repository), Row("old-shop", ProviderKind.Repository, type: ProviderTypes.GitLab)));

        cut.FindAll("button").First(b => b.TextContent == "Edit").Click();
        Field(cut, "Client ID").GetAttribute("value").Should().Be("Iv1.shop");
        cut.FindAll("button").Last(b => b.TextContent == "Edit").Click();

        Field(cut, "Project ID").GetAttribute("value").Should().Be("3907");
        cut.Find("[data-testid=connection-name]").GetAttribute("value").Should().Be("old-shop");
    }

    [Fact]
    public void TheGlobalAdmin_IsNotShownTheListOfServers()
    {
        var cut = Show(PageWith(), TestAccess.Global(AccessRole.Admin));

        cut.Find(".btn-add").Click();

        cut.FindAll("[data-testid=allowed-servers]").Should().BeEmpty();
    }

    // ── On the project page ─────────────────────────────────────────────

    [Theory]
    [InlineData(Shop, false, true)]
    [InlineData(WellKnownIds.DefaultProjectId, false, false)]
    [InlineData(WellKnownIds.DefaultProjectId, true, true)]
    public void TheTab_IsOnDefaultOnlyWhileItOwnsAConnection(string projectId, bool ownsOne, bool shown)
    {
        var settings = new Mock<IUiSettingsClient>();
        settings.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        settings.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        settings.Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        settings.Setup(c => c.GetProjectByIdAsync(projectId, It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineProject { Id = projectId, Name = "P" });
        Services.AddTestAccess();
        Services.AddSingleton(ProjectPageClients.Connections(ownsOne ? [Row("issues", ProviderKind.Issue).Connection] : []).Object);
        Services.AddSingleton(_consolidation.Object);
        Services.AddSingleton(ProjectPageClients.UiConfig().Object);
        Services.AddSingleton(Mock.Of<IUiProviderClient>(c =>
            c.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig>())));

        var cut = Render<ProjectDetailSection>(p => p.Add(s => s.ProjectId, projectId).Add(s => s.ConfigClient, settings.Object).Add(s => s.InitialTab, "connections"));

        cut.FindAll(".tab-btn").Any(b => b.TextContent == "Connections").Should().Be(shown);
        cut.FindComponents<ProjectConnectionsTab>().Should().HaveCount(shown ? 1 : 0);
        cut.Find(".tab-btn.active").TextContent.Should().Be(shown ? "Connections" : "Overview", "a link to a tab that is not there opens the first one");
    }
}
