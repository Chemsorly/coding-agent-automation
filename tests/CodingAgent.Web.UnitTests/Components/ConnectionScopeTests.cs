using AngleSharp.Dom;
using AngleSharp.Html.Dom;
using AwesomeAssertions;
using Bunit;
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

/// <summary>The Scope of each connection in Settings → Connections (spec 062 1.3, 5.2, DD10).</summary>
public class ConnectionScopeTests : BunitContext
{
    private const string Shop = "11111111-1111-1111-1111-111111111111";
    private const string Payments = "22222222-2222-2222-2222-222222222222";
    private const string Gone = "33333333-3333-3333-3333-333333333333";

    private readonly Mock<IUiProviderClient> _providers = new();
    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly Dictionary<ProviderKind, List<ProviderConfig>> _stored = new()
    {
        [ProviderKind.Issue] = [], [ProviderKind.Repository] = [], [ProviderKind.Pipeline] = [],
    };
    private List<PipelineProject> _projects =
    [
        new() { Id = WellKnownIds.DefaultProjectId, Name = "Default" },
        new() { Id = Shop, Name = "Web shop" },
        new() { Id = Payments, Name = "Payments" },
    ];

    public ConnectionScopeTests()
    {
        _providers.Setup(c => c.GetProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderKind kind, CancellationToken _) => _stored[kind].ToList());
        _settings.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _projects.ToList());
        Services.AddSingleton(_providers.Object);
        Services.AddSingleton(_settings.Object);
        Services.AddSingleton(Mock.Of<IUiModelListClient>());
        Services.AddSingleton(TimeProvider.System);
        Services.AddScoped<NotificationService>();
        Services.AddTestAccess();
        Services.AddNoCredentials();
    }

    [Theory]
    [InlineData(ProviderKind.Issue, SettingsNodes.ProvidersIssue)]
    [InlineData(ProviderKind.Repository, SettingsNodes.ProvidersRepository)]
    [InlineData(ProviderKind.Pipeline, SettingsNodes.ProvidersPipeline)]
    public void EveryConnection_ShowsItsScope(ProviderKind kind, string section)
    {
        _stored[kind].AddRange([Connection("a", kind), Connection("b", kind, Shop)]);

        var page = RenderSection(section);

        page.WaitForAssertion(() => Scopes(page).Should().HaveCount(2));
        Scopes(page).Select(Chosen).Should().Equal("Global", "Web shop");
        Scopes(page)[0].Options.Select(o => o.Text).Should().Equal(["Global", "Web shop", "Payments"], "Default is not offered");
        Scopes(page)[0].GetAttribute("aria-label").Should().Be("Scope of Connection a");
    }

    [Theory]
    [InlineData(ProviderKind.Issue, SettingsNodes.ProvidersIssue, "gitlab.com · project 42")]
    [InlineData(ProviderKind.Repository, SettingsNodes.ProvidersRepository, "gitlab.com · project 42 → main")]
    [InlineData(ProviderKind.Pipeline, SettingsNodes.ProvidersPipeline, "gitlab.com · project 42")]
    public void AGitLabConnection_NamesItsServerAndProject(ProviderKind kind, string section, string place)
    {
        _stored[kind].Add(new()
        {
            Id = "a", Kind = kind, ProviderType = ProviderTypes.GitLab, DisplayName = "a",
            Settings = new() { [ProviderSettingKeys.ProjectId] = "42" },
        });

        var page = RenderSection(section);

        page.WaitForAssertion(() => page.Find(".provider-detail").TextContent.Should().Be(place));
    }

    [Fact]
    public void AGoneOwner_IsAnUnknownProject_AndDefaultIsListedOnlyWhileItOwnsTheConnection()
    {
        _stored[ProviderKind.Issue].AddRange(
            [Connection("a", ProviderKind.Issue, Gone), Connection("b", ProviderKind.Issue, WellKnownIds.DefaultProjectId)]);

        var page = RenderSection(SettingsNodes.ProvidersIssue);

        page.WaitForAssertion(() => Scopes(page).Should().HaveCount(2));
        Scopes(page)[0].Options.Select(o => o.Text).Should().Equal("Global", "Default", "Web shop", "Payments");
        Scopes(page)[1].Options.Select(o => o.Text).Should().Equal("Global", "Web shop", "Payments", "Unknown project");
        Scopes(page).Select(Chosen).Should().Equal("Default", "Unknown project");
    }

    [Fact]
    public void WithoutProjects_ThereIsNoScope()
    {
        _projects = [new() { Id = WellKnownIds.DefaultProjectId, Name = "Default" }];
        _stored[ProviderKind.Issue].Add(Connection("a", ProviderKind.Issue));

        var page = RenderSection(SettingsNodes.ProvidersIssue);

        page.WaitForAssertion(() => page.Markup.Should().Contain("Connection a"));
        page.Markup.Should().NotContain("Scope");
    }

    [Fact]
    public void ToAProject_AsksFirst_ThenCallsTheOwnerRoute()
    {
        _stored[ProviderKind.Issue].Add(Connection("a", ProviderKind.Issue));
        _providers.Setup(c => c.SetOwnerAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(() => _stored[ProviderKind.Issue] = [Connection("a", ProviderKind.Issue, Shop)]).Returns(Task.CompletedTask);
        var page = RenderSection(SettingsNodes.ProvidersIssue);
        page.WaitForAssertion(() => Scopes(page).Should().ContainSingle());

        page.Find("[data-testid=connection-scope]").Change(Shop);

        page.Find("[data-testid=scope-confirm] p").TextContent.Should().Be(
            "The admins of \"Web shop\" can then change and delete \"Connection a\". Other projects can no longer use it.");
        _providers.Verify(c => c.SetOwnerAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

        page.Find("[data-testid=scope-confirm] .btn-save").Click();

        page.WaitForAssertion(() => page.FindAll("[data-testid=scope-confirm]").Should().BeEmpty());
        _providers.Verify(c => c.SetOwnerAsync(It.Is<IReadOnlyList<string>>(ids => ids.Single() == "a"), Shop, It.IsAny<CancellationToken>()), Times.Once);
        page.WaitForAssertion(() => Groups(page).Should().Equal("Global: ", "Web shop: Connection a"));
        page.Markup.Should().Contain("Scope of \"Connection a\" changed.");
    }

    [Theory]
    [InlineData(RepositoryRole.Work, "Only global admins can then manage \"Connection a\".")]
    [InlineData(RepositoryRole.Brain, "Only global admins can then manage \"Connection a\". Every project can then select this brain and read what it holds.")]
    public void ToGlobal_SaysWhoManagesItAndWhoReadsABrain(RepositoryRole role, string text)
    {
        _stored[ProviderKind.Repository].Add(Connection("a", ProviderKind.Repository, Shop, role));
        var page = RenderSection(SettingsNodes.ProvidersRepository);
        page.WaitForAssertion(() => Scopes(page).Should().ContainSingle());

        page.Find("[data-testid=connection-scope]").Change(string.Empty);

        page.Find("[data-testid=scope-confirm] p").TextContent.Should().Be(text);
        page.Find("[data-testid=scope-confirm] .btn-save").Click();
        _providers.Verify(c => c.SetOwnerAsync(It.Is<IReadOnlyList<string>>(ids => ids.Single() == "a"), null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void Cancel_LeavesTheScope()
    {
        _stored[ProviderKind.Pipeline].Add(Connection("a", ProviderKind.Pipeline, Shop));
        var page = RenderSection(SettingsNodes.ProvidersPipeline);
        page.WaitForAssertion(() => Scopes(page).Should().ContainSingle());

        page.Find("[data-testid=connection-scope]").Change(Payments);
        page.Find("[data-testid=scope-confirm] .btn-cancel").Click();

        Chosen(Scopes(page).Single()).Should().Be("Web shop");
        page.FindAll("[data-testid=scope-confirm]").Should().BeEmpty();
        _providers.Verify(c => c.SetOwnerAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ARefusal_IsShown_AndLeavesTheScope()
    {
        _stored[ProviderKind.Issue].Add(Connection("a", ProviderKind.Issue));
        _providers.Setup(c => c.SetOwnerAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("\"Connection a\" is also used by \"checkout\"."));
        var page = RenderSection(SettingsNodes.ProvidersIssue);
        page.WaitForAssertion(() => Scopes(page).Should().ContainSingle());

        page.Find("[data-testid=connection-scope]").Change(Shop);
        page.Find("[data-testid=scope-confirm] .btn-save").Click();

        page.WaitForAssertion(() => page.Markup.Should().Contain("is also used by"));
        Chosen(Scopes(page).Single()).Should().Be("Global");
        page.FindAll("[data-testid=scope-confirm]").Should().BeEmpty();
    }

    [Fact]
    public void TheFormsSave_DoesNotCallTheOwnerRoute()
    {
        _stored[ProviderKind.Pipeline].Add(Connection("a", ProviderKind.Pipeline, Shop));
        _providers.Setup(c => c.CheckAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CodingAgent.Contracts.Ui.UiProviderCheck(true, "ok"));
        _providers.Setup(c => c.CheckActionsAccessAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CodingAgent.Contracts.Ui.UiProviderCheck(true, "ok"));
        var page = RenderSection(SettingsNodes.ProvidersPipeline);
        page.WaitForAssertion(() => Scopes(page).Should().ContainSingle());

        page.Find(".provider-actions .btn-edit").Click();
        page.Find(".provider-form .btn-save").Click();

        page.WaitForAssertion(() => _providers.Verify(c => c.SaveProviderConfigAsync(It.IsAny<ProviderConfig>(), It.IsAny<CancellationToken>()), Times.Once));
        _providers.Verify(c => c.SetOwnerAsync(It.IsAny<IReadOnlyList<string>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void ANewProject_IsOfferedWithoutAReload()
    {
        _stored[ProviderKind.Issue].Add(Connection("a", ProviderKind.Issue, Gone));
        var page = RenderSection(SettingsNodes.Projects);
        _projects = [.. _projects, new() { Id = Gone, Name = "Back office" }];

        page.InvokeAsync(() => page.FindComponent<ProjectsListSection>().Instance.OnProjectsChanged.InvokeAsync());
        Services.GetRequiredService<NavigationManager>().NavigateTo($"settings?section={SettingsNodes.ProvidersIssue}");

        page.WaitForAssertion(() => Groups(page).Should().Equal("Global: ", "Back office: Connection a"));
    }

    [Fact]
    public void TheConnections_AreGroupedByWhoCanUseThem()
    {
        _stored[ProviderKind.Issue].AddRange(
        [
            Connection("a", ProviderKind.Issue, Shop), Connection("b", ProviderKind.Issue), Connection("c", ProviderKind.Issue, Payments),
            Connection("d", ProviderKind.Issue, Gone), Connection("e", ProviderKind.Issue),
        ]);
        var state = Services.GetRequiredService<CockpitState>();
        var page = RenderSection(SettingsNodes.ProvidersIssue);
        page.WaitForAssertion(() => Groups(page).Should().Equal(
            "Global: Connection b, Connection e", "Payments: Connection c", "Web shop: Connection a", "Unknown project: Connection d"));

        state.SetProject(Shop, "Web shop");

        page.WaitForAssertion(() => Groups(page).Should().Equal(
            "Web shop: Connection a", "Global: Connection b, Connection e", "Unknown project: Connection d"));
        page.FindAll("[data-testid=settings-for-all]").Should().BeEmpty();

        Services.GetRequiredService<NavigationManager>().NavigateTo($"settings?section={SettingsNodes.Projects}");

        page.WaitForAssertion(() => page.Find("[data-testid=settings-for-all] a").GetAttribute("href").Should().Be($"projects/{Shop}?tab=settings"));
    }

    /// <summary>Names of projects are not unique, and one can be called like a fixed group.</summary>
    [Theory]
    [InlineData("Payments", "Global: ", "Payments: Connection a", "Payments: Connection b", "Unknown project: Connection d")]
    [InlineData("Global", "Global: ", "Global: Connection a", "Payments: Connection b", "Unknown project: Connection d")]
    [InlineData("Unknown project", "Global: ", "Payments: Connection b", "Unknown project: Connection a", "Unknown project: Connection d")]
    public void GroupsOfTheSameName_StandNextToEachOther(string shopIsCalled, params string[] groups)
    {
        _projects = [new() { Id = Shop, Name = shopIsCalled }, new() { Id = Payments, Name = "Payments" }];
        _stored[ProviderKind.Issue].AddRange(
            [Connection("a", ProviderKind.Issue, Shop), Connection("b", ProviderKind.Issue, Payments), Connection("d", ProviderKind.Issue, Gone)]);

        var page = RenderSection(SettingsNodes.ProvidersIssue);

        page.WaitForAssertion(() => Groups(page).Should().Equal(groups));
        // Blazor compares the keys when the list is rendered again.
        Services.GetRequiredService<CockpitState>().SetProject(Shop, shopIsCalled);
        page.WaitForAssertion(() => Groups(page).Should().Equal($"{shopIsCalled}: Connection a", "Global: ", "Unknown project: Connection d"));
    }

    [Fact]
    public void AProjectWithoutConnections_SaysSo()
    {
        _stored[ProviderKind.Issue].AddRange([Connection("a", ProviderKind.Issue), Connection("b", ProviderKind.Issue, Payments)]);
        Services.GetRequiredService<CockpitState>().SetProject(Shop, "Web shop");

        var page = RenderSection(SettingsNodes.ProvidersIssue);

        page.WaitForAssertion(() => Groups(page).Should().Equal("Web shop: ", "Global: Connection a"));
        page.Find("[data-testid=connection-group] p").TextContent.Should().Be("None.");
    }

    private IRenderedComponent<Settings> RenderSection(string section)
    {
        Services.GetRequiredService<NavigationManager>().NavigateTo($"settings?section={section}");
        var page = Render<Settings>();
        return page;
    }

    // "Heading: connection, connection" of each group, without the hint beside the heading.
    private static IEnumerable<string> Groups(IRenderedComponent<Settings> page) => page.FindAll("[data-testid=connection-group]").Select(g =>
        $"{g.QuerySelector("h3")!.FirstChild!.TextContent.Trim()}: {string.Join(", ", g.QuerySelectorAll(".provider-card strong").Select(s => s.TextContent))}");

    private static List<IHtmlSelectElement> Scopes(IRenderedComponent<Settings> page) =>
        page.FindAll("[data-testid=connection-scope]").Cast<IHtmlSelectElement>().ToList();

    private static string Chosen(IHtmlSelectElement select) => select.Options.Single(o => o.Value == select.Value).Text;

    private static ProviderConfig Connection(string id, ProviderKind kind, string? owner = null, RepositoryRole role = RepositoryRole.Work) => new()
    {
        Id = id, Kind = kind, ProviderType = "GitHub", DisplayName = $"Connection {id}", OwnerProjectId = owner, RepositoryRole = role,
        Settings = new Dictionary<string, string>
        {
            [ProviderSettingKeys.ApiUrl] = "https://api.github.com", [ProviderSettingKeys.ClientId] = "Iv1.test", [ProviderSettingKeys.InstallationId] = "1",
            [ProviderSettingKeys.PrivateKeyBase64] = "****", [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = id,
        },
    };
}
