using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Connections;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Tests for the page <c>/projects/{id}/pipelines/new</c>: who gets it, how it names the project, and where it leads.</summary>
public sealed class AddPipelinePageTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";
    private const string Default = WellKnownIds.DefaultProjectId;

    private readonly Mock<IUiProjectConnectionClient> _connections = new();
    private readonly Mock<IUiProviderClient> _providers = new();
    private readonly Mock<IUiConfigClient> _config = new();

    private IRenderedComponent<AddPipelinePage> Show(AccessGrant grant, string projectId, params UiProject[] readable)
    {
        _config.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(readable);
        _connections.Setup(c => c.GetConnectionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiProjectConnections([], [], null, [], [], 0));
        _providers.Setup(c => c.GetProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderKind kind, CancellationToken _) =>
            [
                new ProviderConfig { Id = $"global-{kind}", Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = "Global" },
                .. projectId == Default ? Array.Empty<ProviderConfig>()
                    : [new ProviderConfig { Id = $"owned-{kind}", Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = "Owned", OwnerProjectId = Shop }],
            ]);
        Services.AddTestAccess(grant);
        Services.AddSingleton(_connections.Object);
        Services.AddSingleton(_providers.Object);
        Services.AddSingleton(_config.Object);
        return Render<AddPipelinePage>(p => p.Add(x => x.ProjectId, projectId));
    }

    private string Location => Services.GetRequiredService<NavigationManager>().Uri;

    private static Task AddAsync(IRenderedComponent<AddPipelinePage> cut) => cut.InvokeAsync(() => cut.FindComponent<AddPipelineForm>().Instance.Add(
        new UiAddRepositoryRequest { Name = "Api", Repository = new UiConnectionPart("r", false, null), IssueTracker = new UiConnectionPart(null, true, null) }));

    [Fact]
    public void AProjectAdmin_AddsToTheirProject_WithoutAnyCallForGlobalConnections()
    {
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)), Shop, new UiProject(Shop, "Web shop", true));

        cut.Find("[data-testid=add-pipeline-sub]").TextContent.Should().Be("Connects a repository to the project Web shop, so agents can work on its issues.");
        string.Join(" ", cut.Find(".cockpit-breadcrumb").TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Should().Be("Web shop › Pipelines › Add");
        cut.FindComponent<AddPipelineForm>().Instance.GlobalConnections.Should().BeNull();
        _providers.Verify(c => c.GetProviderConfigsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void AnotherProjectAtTheTop_ShowsItsForm()
    {
        var cut = Show(TestAccess.Global(AccessRole.Admin), Shop, new UiProject(Shop, "Web shop", true), new UiProject(Payments, "Payments", true));

        cut.Render(p => p.Add(x => x.ProjectId, Payments));

        cut.WaitForAssertion(() => cut.Find("[data-testid=add-pipeline-sub]").TextContent.Should().Contain("the project Payments"));
        cut.FindComponent<AddPipelineForm>().Instance.ProjectId.Should().Be(Payments);
    }

    private const string Payments = "0a620000-0000-4000-8000-00000000000b";

    /// <summary>The answer for the first project arrives after the second one is shown, as a result or as a failure.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ALateAnswerForTheProjectBefore_ChangesNothing(bool succeeds)
    {
        var cut = Show(TestAccess.Global(AccessRole.Admin), Default, new UiProject(Shop, "Web shop", true), new UiProject(Payments, "Payments", true));
        var late = new TaskCompletionSource<UiProjectConnections?>();
        _connections.Setup(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>())).Returns(late.Task);
        _connections.Setup(c => c.GetConnectionsAsync(Payments, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiProjectConnections([], [new UiConnectionName("g1", "Brain for Payments")], null, [], [], 0));
        cut.Render(p => p.Add(x => x.ProjectId, Shop));
        cut.Render(p => p.Add(x => x.ProjectId, Payments));

        await cut.InvokeAsync(() =>
        {
            if (succeeds)
                late.SetResult(new UiProjectConnections([], [new UiConnectionName("g2", "Brain for the shop")], null, [], [], 0));
            else
                late.SetException(new HttpRequestException("no connection"));
        });

        cut.FindAll("[data-testid=add-pipeline-load-error]").Should().BeEmpty();
        var form = cut.FindComponent<AddPipelineForm>().Instance;
        form.ProjectId.Should().Be(Payments);
        form.Page.GlobalBrains.Select(b => b.Name).Should().Equal("Brain for Payments");
    }

    [Fact]
    public async Task WhileTheNewProjectLoads_AnAnswerForTheOneBefore_DoesNotEndTheLoading()
    {
        var cut = Show(TestAccess.Global(AccessRole.Admin), Default, new UiProject(Shop, "Web shop", true), new UiProject(Payments, "Payments", true));
        var first = new TaskCompletionSource<UiProjectConnections?>();
        _connections.Setup(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>())).Returns(first.Task);
        _connections.Setup(c => c.GetConnectionsAsync(Payments, It.IsAny<CancellationToken>())).Returns(new TaskCompletionSource<UiProjectConnections?>().Task);
        cut.Render(p => p.Add(x => x.ProjectId, Shop));
        cut.Render(p => p.Add(x => x.ProjectId, Payments));

        await cut.InvokeAsync(() => first.SetResult(new UiProjectConnections([], [], null, [], [], 0)));

        cut.Markup.Should().Contain("Loading…");
    }

    /// <summary>The checks before a save can take half a minute; whoever went elsewhere meanwhile must not be pulled back.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoLeftWhileTheRepositoryWasChecked_IsNotLedToItsPage(bool leavesThePage)
    {
        var cut = Show(TestAccess.Global(AccessRole.Admin), Shop, new UiProject(Shop, "Web shop", true), new UiProject(Payments, "Payments", true));
        var added = new TaskCompletionSource<UiAddedRepository>();
        _connections.Setup(c => c.AddRepositoryAsync(Shop, It.IsAny<UiAddRepositoryRequest>(), It.IsAny<CancellationToken>())).Returns(added.Task);
        var adding = AddAsync(cut);
        var here = Location;

        if (leavesThePage)
            await DisposeComponentsAsync();
        else
            cut.Render(p => p.Add(x => x.ProjectId, Payments));
        added.SetResult(new UiAddedRepository("t1", null));
        await adding;

        Location.Should().Be(here);
    }

    [Fact]
    public async Task LeavingThePage_EndsItsReads()
    {
        var token = CancellationToken.None;
        var cut = Show(TestAccess.Global(AccessRole.Admin), Default, new UiProject(Shop, "Web shop", true));
        _connections.Setup(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>()))
            .Callback((string _, CancellationToken t) => token = t).Returns(new TaskCompletionSource<UiProjectConnections?>().Task);
        cut.Render(p => p.Add(x => x.ProjectId, Shop));
        token.IsCancellationRequested.Should().BeFalse();

        await DisposeComponentsAsync();

        token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public void TheGlobalAdmin_GetsTheGlobalConnections()
    {
        var cut = Show(TestAccess.Global(AccessRole.Admin), Shop, new UiProject(Default, "Default", true), new UiProject(Shop, "Web shop", true));

        cut.FindComponent<AddPipelineForm>().Instance.GlobalConnections!.Select(c => c.Id)
            .Should().Equal("global-Repository", "global-Issue", "global-Pipeline");
        cut.FindComponent<AddPipelineForm>().Instance.ProjectsInUse.Should().BeTrue();
    }

    [Fact]
    public void WithoutProjects_HeadingAndLine_NameNone()
    {
        var cut = Show(TestAccess.Global(AccessRole.Admin), Default, new UiProject(Default, "Default", true));

        cut.Find("[data-testid=add-pipeline-sub]").TextContent.Should().Be("Connects a repository, so agents can work on its issues.");
        string.Join(" ", cut.Find(".cockpit-breadcrumb").TextContent.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Should().Be("Pipelines › Add pipeline");
        cut.Markup.Should().NotContain("Default");
        cut.Find(".form-buttons .btn-cancel").Click();
        Location.Should().EndWith("/pipelines");
    }

    [Theory]
    [InlineData(AccessRole.ReadOnly)]
    [InlineData(AccessRole.Operator)]
    public void WhoDoesNotAdministerTheProject_DoesNotSeeIt(AccessRole role)
    {
        var cut = Show(TestAccess.Scoped((Shop, role)), Shop, new UiProject(Shop, "Web shop", true));

        cut.Find("[data-testid=project-not-found]").TextContent.Should().Be("Project not found.");
        _connections.VerifyNoOtherCalls();
    }

    [Fact]
    public void AMissingProject_AndAFailedLoad_SaySo()
    {
        Show(TestAccess.Scoped((Shop, AccessRole.Admin)), Shop).Find("[data-testid=project-not-found]").Should().NotBeNull();

        _config.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("no connection"));
        Render<AddPipelinePage>(p => p.Add(x => x.ProjectId, Shop)).Find("[data-testid=add-pipeline-load-error]").TextContent
            .Should().Be("Failed to load the connections: no connection");
    }

    [Fact]
    public async Task AnAddedRepository_OpensItsPage()
    {
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)), Shop, new UiProject(Shop, "Web shop", true));
        _connections.Setup(c => c.AddRepositoryAsync(Shop, It.IsAny<UiAddRepositoryRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync(new UiAddedRepository("t1", null));

        await AddAsync(cut);

        Location.Should().EndWith("/pipelines/t1");
    }

    [Fact]
    public async Task ANoteAboutTheLabels_IsShownFirst()
    {
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)), Shop, new UiProject(Shop, "Web shop", true));
        _connections.Setup(c => c.AddRepositoryAsync(Shop, It.IsAny<UiAddRepositoryRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiAddedRepository("t1", "The repository was added, but its agent labels were not created: no access"));

        await AddAsync(cut);

        cut.Find("[data-testid=add-pipeline-done]").TextContent.Should().Contain("its agent labels were not created: no access").And.Contain("Create labels");
        cut.Find("[data-testid=add-pipeline-done] a").GetAttribute("href").Should().Be("pipelines/t1");
        cut.FindComponents<AddPipelineForm>().Should().BeEmpty();
    }

    [Fact]
    public void Cancel_LeadsBackToThePipelinesOfTheProject()
    {
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)), Shop, new UiProject(Shop, "Web shop", true));

        cut.Find(".form-buttons .btn-cancel").Click();

        Location.Should().EndWith($"/projects/{Shop}?tab=pipelines");
    }
}
