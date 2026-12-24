using System.Security.Claims;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Api.Client;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Layout;
using CodingAgent.Web.Models;
using CodingAgent.Web.Services;
using CodingAgent.Web.UnitTests.Components;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.JSInterop;
using Moq;
using Serilog;

namespace CodingAgent.Web.UnitTests.Auth;

/// <summary>Spec 049 Req 5.9, 7.5, 8.1–8.3: what the cockpit layout renders for each kind of principal.</summary>
public class CockpitLayoutAccessTests : BunitContext
{
    private const string PaymentsId = "6f1c2a9e-0000-0000-0000-00000000000a";
    private const string BillingId = "6f1c2a9e-0000-0000-0000-00000000000b";
    private const string AlphaId = "6f1c2a9e-0000-0000-0000-00000000000c";

    private readonly Mock<IPipelineApiConfigClient> _configClient = new();
    private readonly Mock<CodingAgent.Web.Ui.IUiConfigClient> _uiConfig = new();
    private readonly Mock<CodingAgent.Web.Ui.IUiRunClient> _runHistory = new();
    private readonly Mock<IJSRuntime> _js = new();
    private readonly CockpitState _state = new();
    private readonly List<string?> _attentionQueries = [];

    public CockpitLayoutAccessTests()
    {
        // The API filters the list to the readable projects; the layout filters it again, so the
        // full list here also checks that second filter.
        _uiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CodingAgent.Contracts.Ui.UiProject>
            {
                new(PaymentsId, "payments", true),
                new(BillingId, "billing", true),
                new(AlphaId, "alpha", true),
            });
        Services.AddSingleton(_uiConfig.Object);
        _runHistory.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .Callback((RunHistoryQuery query, CancellationToken _) =>
                _attentionQueries.Add(query.ProjectId))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [], Page = 1, PageSize = 100, HasMore = false });

        Services.AddSingleton(_configClient.Object);
        Services.AddSingleton(_runHistory.Object);
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiTriageClient>());
        Services.AddSingleton(_state);
        Services.AddSingleton(new CodingAgent.Web.Services.VersionWatch());
        Services.AddSingleton<IFaroService>(Mock.Of<IFaroService>());
        Services.AddSingleton<NotificationService>();
        Services.AddSingleton(sp => new NotificationFaroBridge(sp.GetRequiredService<NotificationService>(), sp.GetRequiredService<IFaroService>()));
        Services.AddSingleton<CodingAgent.Web.Ui.IUiHealthClient>(new CodingAgent.Web.UnitTests.Components.FakeUiHealthClient());
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiSettingsClient>(s =>
            s.GetFirstRunStateAsync(It.IsAny<CancellationToken>()) == Task.FromResult(new CodingAgent.Contracts.Ui.UiFirstRunState(true, false))));
        Services.AddSingleton(CodingAgent.Web.UnitTests.TestUtilities.UiAgentClientStub.With().Object);
        Services.AddSingleton(_js.Object);
        Services.AddSingleton(new BuildInfo());
        Services.AddSingleton(TimeProvider.System);
        Services.AddNoCredentials();
    }

    private IRenderedComponent<CockpitLayout> RenderLayout(AccessGrant grant, string? storedProjectId = null, string? page = null)
    {
        Services.AddTestAccess(grant);
        if (page is not null)
            Services.GetRequiredService<NavigationManager>().NavigateTo($"http://localhost/{page}");
        _js.Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>())).ReturnsAsync(storedProjectId);
        return Render<CockpitLayout>(p => p.Add(x => x.Body, b =>
        {
            b.OpenComponent<ProjectProbe>(0);
            b.CloseComponent();
        }));
    }

    private static string[] NavLabels(IRenderedComponent<CockpitLayout> cut) =>
        cut.FindAll(".cockpit-nav-link").Select(a => a.GetAttribute("aria-label")!).ToArray();

    private static string[] SwitcherValues(IRenderedComponent<CockpitLayout> cut) =>
        cut.FindAll(".cockpit-project-switcher option").Select(o => o.GetAttribute("value")!).ToArray();

    [Fact]
    public void ScopedUser_FirstPageQueryCarriesAnAllowedProject()
    {
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly)));

        cut.WaitForAssertion(() => cut.FindComponent<ProjectProbe>().Instance.ProjectAtInit.Should().Be(PaymentsId));
        _attentionQueries.Should().NotBeEmpty().And.AllSatisfy(q => q.Should().Be(PaymentsId));
    }

    [Fact]
    public void ScopedUser_DefaultsToFirstAllowedProjectByName()
    {
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly), (AlphaId, AccessRole.Operator)));

        cut.WaitForAssertion(() => cut.FindComponent<ProjectProbe>().Instance.ProjectAtInit.Should().Be(AlphaId));
    }

    [Fact]
    public void ScopedUser_SwitcherListsOnlyAllowedProjects_WithoutAllProjects()
    {
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly), (AlphaId, AccessRole.ReadOnly)));

        cut.WaitForAssertion(() => SwitcherValues(cut).Should().BeEquivalentTo([PaymentsId, AlphaId]));
    }

    [Fact]
    public void GlobalUser_SwitcherKeepsAllProjectsOption()
    {
        var cut = RenderLayout(TestAccess.Global(AccessRole.ReadOnly));

        cut.WaitForAssertion(() => SwitcherValues(cut).Should().BeEquivalentTo(["", PaymentsId, BillingId, AlphaId]));
        _state.SelectedProjectId.Should().BeEmpty();
    }

    [Fact]
    public void ScopedUser_StoredDisallowedProject_IsIgnored()
    {
        RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly)), storedProjectId: BillingId);

        _state.SelectedProjectId.Should().Be(PaymentsId);
    }

    [Fact]
    public void ScopedUser_StoredAllProjects_IsIgnored()
    {
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly)), storedProjectId: "");

        cut.WaitForAssertion(() => _js.Verify(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>()), Times.Once));
        _state.SelectedProjectId.Should().Be(PaymentsId);
    }

    [Fact]
    public void ScopedUser_SwitcherValueOfDisallowedProject_IsIgnored()
    {
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly)));
        cut.WaitForAssertion(() => _state.SelectedProjectId.Should().Be(PaymentsId));

        cut.Find(".cockpit-project-switcher select").Change(BillingId);
        cut.Find(".cockpit-project-switcher select").Change("");

        _state.SelectedProjectId.Should().Be(PaymentsId);
    }

    [Fact]
    public void ScopedUser_WithoutReadableProject_RendersNoPage()
    {
        var cut = RenderLayout(TestAccess.Scoped(("6f1c2a9e-0000-0000-0000-0000000000ff", AccessRole.Operator)));

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=no-readable-project]").Should().ContainSingle());
        cut.FindComponents<ProjectProbe>().Should().BeEmpty();
        _attentionQueries.Should().BeEmpty();
    }

    [Fact]
    public void ScopedUser_ProjectRequestFails_RendersNoPage_AndKeepsSavedProject()
    {
        // #5016: the user is bound to the saved project, so only the failed request leaves them without one.
        _uiConfig.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("config API restarting"));

        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly)), storedProjectId: PaymentsId);

        cut.WaitForAssertion(() =>
            cut.Find("[data-testid=no-readable-project] h1").TextContent.Should().Be("No project available"));
        cut.FindComponents<ProjectProbe>().Should().BeEmpty();
        _attentionQueries.Should().BeEmpty();
        _uiConfig.Verify(c => c.GetProjectsAsync(It.IsAny<CancellationToken>()), Times.Once);
        _js.Verify(
            j => j.InvokeAsync<Microsoft.JSInterop.Infrastructure.IJSVoidResult>(
                "localStorageSet", It.IsAny<object[]?>()),
            Times.Never);
    }

    [Fact]
    public void NoAccessUser_SeesNoAccessPanel_NoNavigation_NoQueries()
    {
        var cut = RenderLayout(AccessGrant.None);

        cut.WaitForAssertion(() => cut.Markup.Should().Contain("You have no access yet"));
        cut.FindComponents<ProjectProbe>().Should().BeEmpty();
        NavLabels(cut).Should().BeEmpty();
        cut.FindAll("[data-testid=topbar-attention-badge]").Should().BeEmpty();
        cut.FindAll(".cockpit-project-switcher").Should().BeEmpty();
        cut.FindAll("[data-testid=user-menu]").Should().ContainSingle("a no-access user still reaches the profile and logout");
        _attentionQueries.Should().BeEmpty();
        _uiConfig.Verify(c => c.GetProjectsAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void AnyAccess_FooterLinksAboutWithVersion()
    {
        Services.AddSingleton(new BuildInfo { Version = "v9.9.9-test" });
        var cut = RenderLayout(TestAccess.Global(AccessRole.ReadOnly));

        cut.WaitForAssertion(() =>
        {
            var link = cut.Find("[data-testid=sidebar-about-link]");
            link.GetAttribute("href").Should().Be("about");
            link.QuerySelector("span")!.TextContent.Should().Be("v9.9.9-test");
        });
    }

    [Fact]
    public void Footer_ShowsSessionVersion_WhenSessionLoadsAfterLayoutIsCreated()
    {
        // #4586: AuthorizeRouteView creates the layout before /bff/session answers. The layout must
        // resolve BuildInfo after Access.InitializeAsync(), not inject it before the session loads.
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        var authProvider = new DeferredAuthenticationStateProvider();
        var rbac = new Mock<IRbacEvaluator>();
        rbac.Setup(r => r.EvaluateAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(TestAccess.Global(AccessRole.Admin));
        Services.RemoveAll<CurrentAccess>();
        Services.AddSingleton(new CurrentAccess(authProvider, rbac.Object));

        var build = new BuildInfo();
        Services.RemoveAll<BuildInfo>();
        Services.AddTransient(_ => build);

        _js.Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>())).ReturnsAsync((string?)null);
        var cut = Render<CockpitLayout>();

        build = new BuildInfo { Version = "v1.2.3" };
        authProvider.Complete(TestAccess.User("alice"));

        cut.WaitForAssertion(() =>
        {
            var link = cut.Find("[data-testid=sidebar-about-link]");
            link.QuerySelector("span")!.TextContent.Should().Contain("v1.2.3");
            link.GetAttribute("title").Should().Be("About · v1.2.3");
        });
    }

    [Fact]
    public void ScopedUser_FooterLinksAbout()
    {
        // #4491: the footer link is gated on AnyAccess, not HasGlobalRead, so a scoped operator
        // keeps the About entry.
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.ReadOnly)));

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=sidebar-about-link]").Should().ContainSingle());
    }

    [Fact]
    public void NoAccess_FooterHasNoAboutLink()
    {
        var cut = RenderLayout(AccessGrant.None);

        cut.WaitForAssertion(() => cut.FindAll("[data-testid=sidebar-about-link]").Should().BeEmpty());
    }

    [Theory]
    [InlineData(AccessRole.Admin, new[] { "Overview", "Work", "Runs", "Triage", "Fleet", "Attention", "Insights", "Pipelines", "Consolidation", "Settings", "Knowledge", "Agent Chat" })]
    [InlineData(AccessRole.Operator, new[] { "Overview", "Work", "Runs", "Triage", "Fleet", "Attention", "Insights", "Pipelines", "Consolidation", "Knowledge", "Agent Chat" })]
    [InlineData(AccessRole.ReadOnly, new[] { "Overview", "Work", "Runs", "Triage", "Fleet", "Attention", "Insights", "Pipelines", "Consolidation", "Knowledge" })]
    public void GlobalRole_NavigationFollowsPagePolicies(AccessRole role, string[] expected)
    {
        var cut = RenderLayout(TestAccess.Global(role));

        cut.WaitForAssertion(() => NavLabels(cut).Should().Equal(expected));
    }

    [Fact]
    public void ScopedOperator_NavigationHasNoGlobalPages_ButAgentChat()
    {
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.Operator)));

        cut.WaitForAssertion(() => NavLabels(cut).Should().Equal(
            "Overview", "Work", "Runs", "Triage", "Attention", "Insights", "Pipelines", "Knowledge", "Agent Chat"));
    }

    [Fact]
    public void ScopedAdmin_NavigationLinksTheirProjectSettings()
    {
        // #3577: only an admin on the selected project gets the project page.
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.Admin)));

        cut.WaitForAssertion(() => NavLabels(cut).Should().Equal(
            "Overview", "Work", "Runs", "Triage", "Attention", "Insights", "Pipelines", "Project settings", "Knowledge", "Agent Chat"));
    }

    [Theory]
    [InlineData("settings", true)]
    [InlineData("settings?section=agent-routing", true)]
    [InlineData("projects/6f1c2a9e-0000-0000-0000-0000000000aa", true)]
    [InlineData("pipelines", false)]
    public void GlobalAdmin_SettingsIsActive_OnSettingsAndTheProjectPagesItsTreeOpens(string page, bool active)
    {
        var cut = RenderLayout(TestAccess.Global(AccessRole.Admin), page: page);

        cut.WaitForAssertion(() => cut.Find(".cockpit-nav-link[aria-label='Settings']").ClassList.Contains("active").Should().Be(active));
    }

    [Fact]
    public void ScopedUser_HasNoHealthIndicatorsAndNoFirstRunBanner()
    {
        var cut = RenderLayout(TestAccess.Scoped((PaymentsId, AccessRole.Operator)));

        cut.WaitForAssertion(() => cut.FindComponents<ProjectProbe>().Should().ContainSingle());
        cut.FindComponents<SidebarHealthIndicators>().Should().BeEmpty();
        cut.FindComponents<CodingAgent.Web.Components.Shared.FirstRunBanner>().Should().BeEmpty();
    }

    [Fact]
    public void UserMenu_ShowsUsername_AndLogoutFormWithAntiforgeryToken()
    {
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly), TestAccess.User("alice"));
        _js.Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>())).ReturnsAsync((string?)null);
        var cut = Render<CockpitLayout>();

        cut.Find("[data-testid=user-menu-name]").TextContent.Should().Be("alice");
        var form = cut.Find("[data-testid=logout-form]");
        form.GetAttribute("method").Should().Be("post");
        form.GetAttribute("action").Should().Be("auth/logout");
        form.InnerHtml.Should().Contain("__RequestVerificationToken");
    }

    [Fact]
    public void UserMenu_NameSpan_CarriesTheHideableClass_AndKeepsItsText()
    {
        // #4205: the phone layout hides the name with CSS only; the text must stay in the DOM.
        Services.AddTestAccess(TestAccess.Global(AccessRole.ReadOnly), TestAccess.User("alice"));
        _js.Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<object[]?>())).ReturnsAsync((string?)null);
        var cut = Render<CockpitLayout>();

        var name = cut.Find("[data-testid=user-menu-name]");
        name.ClassList.Should().Contain("cockpit-user-name");
        name.TextContent.Should().Be("alice");
        cut.FindAll(".cockpit-user-name").Should().ContainSingle();
    }

    private sealed class DeferredAuthenticationStateProvider : AuthenticationStateProvider
    {
        private readonly TaskCompletionSource<AuthenticationState> _completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override Task<AuthenticationState> GetAuthenticationStateAsync() => _completion.Task;

        public void Complete(ClaimsPrincipal user) => _completion.SetResult(new AuthenticationState(user));
    }

    /// <summary>Stands in for a page: records the project scope when it first initializes.</summary>
    private sealed class ProjectProbe : ComponentBase
    {
        [Inject] private CockpitState State { get; set; } = default!;

        public string? ProjectAtInit { get; private set; }

        protected override void OnInitialized() => ProjectAtInit = State.SelectedProjectId;
    }
}
