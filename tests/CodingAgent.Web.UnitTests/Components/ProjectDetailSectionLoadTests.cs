using CodingAgent.Web.Ui;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for ProjectDetailSection — pending, failed and late loads. A page that is only half loaded
/// must not save: it would remove the stored secrets of the project.
/// </summary>
public class ProjectDetailSectionLoadTests : BunitContext
{
    private readonly Mock<IUiSettingsClient> _mockStore;
    private readonly List<(string Message, bool IsError)> _statuses = [];

    public ProjectDetailSectionLoadTests()
    {
        _mockStore = new Mock<IUiSettingsClient>();
        SetupDefaults();
    }

    private void SetupDefaults()
    {
        // Register global admin so all access-gated controls render.
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());
        Services.AddSingleton(Mock.Of<CodingAgent.Web.Ui.IUiProviderClient>(c =>
            c.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig>())));
        Services.AddSingleton(ProjectPageClients.UiConfig().Object);
        Services.AddSingleton(ProjectPageClients.Connections().Object);
        _mockStore.Setup(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockStore.Setup(s => s.MoveTemplateAsync(It.IsAny<ProjectId>(), It.IsAny<ProjectId>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockStore.Setup(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProjectOne());
        _mockStore.Setup(s => s.GetProjectByIdAsync("p2", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProjectTwo());
        _mockStore.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ProjectOne(), ProjectTwo() });
        _mockStore.Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<PipelineJobTemplate>
            {
                new() { Id = "t1", Name = "Template One", IssueProviderId = "ip1", RepoProviderId = "rp1" },
                new() { Id = "t3", Name = "Template Three", IssueProviderId = "ip1", RepoProviderId = "rp1" }
            });
    }

    private static PipelineProject ProjectOne() => new()
    {
        Id = "p1",
        Name = "Project One",
        TemplateIds = ["t1"],
        Secrets = new Dictionary<string, string> { ["NUGET_TOKEN"] = "****" }
    };

    private static PipelineProject ProjectTwo() => new() { Id = "p2", Name = "Project Two", TemplateIds = ["t3"] };

    private IRenderedComponent<ProjectDetailSection> RenderSection() =>
        Render<ProjectDetailSection>(p => p
            .Add(s => s.ProjectId, "p1")
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string Message, bool IsError)>(this, s => _statuses.Add(s))));

    /// <summary>Does what a user could do with a half-loaded page.</summary>
    private static void TryToSaveSecrets(IRenderedComponent<ProjectDetailSection> cut)
    {
        cut.FindAll(".tab-btn").FirstOrDefault(b => b.TextContent.Trim() == "Secrets")?.Click();
        cut.FindAll("button.btn-save").FirstOrDefault(b => b.TextContent.Trim() == "Save Secrets")?.Click();
    }

    private void VerifyNothingSaved() =>
        _mockStore.Verify(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()), Times.Never);

    [Fact]
    public void ALaterReadIsPendingOrFails_StoredSecretsCannotBeRemoved()
    {
        var templates = new TaskCompletionSource<IReadOnlyList<PipelineJobTemplate>>();
        _mockStore.Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .Returns(templates.Task);

        var cut = RenderSection();
        TryToSaveSecrets(cut);

        VerifyNothingSaved();

        templates.SetException(new HttpRequestException("boom"));

        cut.WaitForAssertion(
            () => Assert.Equal("Failed to load the project: boom", cut.Find("[data-testid='project-load-error']").TextContent),
            TimeSpan.FromSeconds(5));
        TryToSaveSecrets(cut);

        VerifyNothingSaved();
    }

    [Fact]
    public void FirstLoad_ShowsNoTabUntilItEnds()
    {
        var pending = new TaskCompletionSource<PipelineProject?>();
        _mockStore.Setup(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task);

        var cut = RenderSection();

        Assert.Contains("Loading…", cut.Markup);
        Assert.Empty(cut.FindAll(".tab-btn"));

        pending.SetResult(ProjectOne());

        cut.WaitForAssertion(
            () =>
            {
                Assert.NotEmpty(cut.FindAll(".tab-btn"));
                Assert.Equal("Project One", cut.Find("h2").TextContent);
            },
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void FirstReadTimesOut_ShowsTheErrorAndNoTab()
    {
        _mockStore.Setup(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request timed out."));

        var cut = RenderSection();

        Assert.Equal("Failed to load the project: The request timed out.", cut.Find("[data-testid='project-load-error']").TextContent);
        Assert.Empty(cut.FindAll(".tab-btn"));
        Assert.Empty(cut.FindAll("button.btn-save"));
    }

    [Fact]
    public void AnotherProjectFailsToLoad_HidesTheOldOne_AndTheNextParameterSetLoadsAgain()
    {
        _mockStore.SetupSequence(s => s.GetProjectByIdAsync("p2", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"))
            .ReturnsAsync(ProjectTwo());
        var cut = RenderSection();

        cut.Render(p => p.Add(s => s.ProjectId, "p2"));

        Assert.Equal("Failed to load the project: boom", cut.Find("[data-testid='project-load-error']").TextContent);
        Assert.Empty(cut.FindAll(".tab-btn"));
        Assert.Equal("", cut.Find("h2").TextContent);

        cut.Render(p => p.Add(s => s.ProjectId, "p2"));

        Assert.Empty(cut.FindAll("[data-testid='project-load-error']"));
        Assert.Equal("Project Two", cut.Find("h2").TextContent);
        Assert.NotEmpty(cut.FindAll(".tab-btn"));
    }

    [Fact]
    public async Task ALateAnswerForTheOldProject_IsIgnored()
    {
        var pending = new TaskCompletionSource<PipelineProject?>();
        _mockStore.Setup(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection();
        cut.Render(p => p.Add(s => s.ProjectId, "p2"));
        Assert.Equal("Project Two", cut.Find("h2").TextContent);

        await cut.InvokeAsync(() => pending.SetResult(ProjectOne()));
        cut.WaitForAssertion(
            () => _mockStore.Verify(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()), Times.Exactly(2)),
            TimeSpan.FromSeconds(5));
        // Runs after the late load on the renderer's dispatcher, so that load has ended.
        await cut.InvokeAsync(() => { });

        Assert.Equal("Project Two", cut.Find("h2").TextContent);
    }

    [Fact]
    public async Task AnOlderAnswerForTheSameProject_IsIgnored()
    {
        var pending = new TaskCompletionSource<PipelineProject?>();
        _mockStore.SetupSequence(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task)
            .ReturnsAsync(ProjectOne())
            .ReturnsAsync(ProjectOne());
        var cut = RenderSection();
        cut.Render(p => p.Add(s => s.ProjectId, "p2"));
        cut.Render(p => p.Add(s => s.ProjectId, "p1"));
        Assert.Equal("Project One", cut.Find("h2").TextContent);

        await cut.InvokeAsync(() => pending.SetResult(ProjectOne() with { Name = "Old Name" }));
        await cut.InvokeAsync(() => { });

        Assert.Equal("Project One", cut.Find("h2").TextContent);
    }

    [Fact]
    public async Task AnOlderFailureForTheSameProject_IsIgnored()
    {
        var pending = new TaskCompletionSource<PipelineProject?>();
        _mockStore.SetupSequence(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task)
            .ReturnsAsync(ProjectOne())
            .ReturnsAsync(ProjectOne());
        var cut = RenderSection();
        cut.Render(p => p.Add(s => s.ProjectId, "p2"));
        cut.Render(p => p.Add(s => s.ProjectId, "p1"));
        Assert.Equal("Project One", cut.Find("h2").TextContent);

        await cut.InvokeAsync(() => pending.SetException(new HttpRequestException("boom")));
        await cut.InvokeAsync(() => { });
        cut.Render(p => p.Add(s => s.ProjectId, "p1"));

        _mockStore.Verify(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ALateFailureForTheOldProject_IsIgnored()
    {
        var pending = new TaskCompletionSource<PipelineProject?>();
        _mockStore.Setup(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderSection();
        cut.Render(p => p.Add(s => s.ProjectId, "p2"));

        await cut.InvokeAsync(() => pending.SetException(new HttpRequestException("boom")));
        // Runs after the late failure on the renderer's dispatcher, so that load has ended.
        await cut.InvokeAsync(() => { });
        // The error is hidden behind the loaded page; a lost marker shows as a second read of p2.
        cut.Render(p => p.Add(s => s.ProjectId, "p2"));

        _mockStore.Verify(s => s.GetProjectByIdAsync("p2", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Empty(cut.FindAll("[data-testid='project-load-error']"));
        Assert.Equal("Project Two", cut.Find("h2").TextContent);
    }

    [Fact]
    public void ARepositoryMovesAway_ReloadFails_SaysThatItMovedAndKeepsThePage()
    {
        _mockStore.SetupSequence(s => s.GetProjectByIdAsync("p1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(ProjectOne())
            .ReturnsAsync(ProjectOne() with { TemplateIds = [] });
        _mockStore.SetupSequence(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { ProjectOne(), ProjectTwo() })
            .ThrowsAsync(new HttpRequestException("boom"));
        var cut = RenderSection();
        cut.FindAll(".tab-btn").First(b => b.TextContent.Contains("Pipelines")).Click();

        cut.Find(".template-move-select").Change("p2");

        var status = Assert.Single(_statuses);
        Assert.Equal(("Moved \"Template One\" to Project Two. The page could not be reloaded and may show old data: boom", true), status);
        Assert.Single(cut.FindAll(".pipeline-card"));
        Assert.NotEmpty(cut.FindAll(".tab-btn"));
    }
}
