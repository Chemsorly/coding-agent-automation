using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>The epic tracker on the Overview tab of a project (spec 062 6): who chooses it, from what, and how it is named.</summary>
public sealed class ProjectEpicTrackerTests : BunitContext
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";

    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly Mock<IUiProjectConnectionClient> _connections = new();
    private readonly List<(string Message, bool IsError)> _statuses = [];
    private PipelineProject _stored = new() { Id = Shop, Name = "Web shop", EpicIssueProviderId = "global-1" };

    private static ProviderConfig Tracker(string id, string? owner) =>
        new() { Id = id, Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = $"Name of {id}", OwnerProjectId = owner };

    private IRenderedComponent<ProjectDetailSection> Show(AccessGrant grant)
    {
        _settings.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        _settings.Setup(c => c.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored);
        _settings.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => [_stored]);
        _settings.Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _connections.Setup(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(() => new UiProjectConnections(
            [
                new UiProjectConnection(Tracker("own-1", Shop), []),
                new UiProjectConnection(new ProviderConfig { Id = "ci", Kind = ProviderKind.Pipeline, ProviderType = "GitHub", DisplayName = "Builds", OwnerProjectId = Shop }, []),
            ], [], _stored.EpicIssueProviderId is { } id ? $"Name of {id}" : null, [], [], 0));
        Services.AddTestAccess(grant);
        Services.AddSingleton(_connections.Object);
        Services.AddSingleton(ProjectPageClients.UiConfig().Object);
        Services.AddSingleton(Mock.Of<IUiProviderClient>(c => c.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>())
            == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig> { Tracker("global-1", null), Tracker("global-2", null), Tracker("own-1", Shop), Tracker("theirs", "0a620000-0000-4000-8000-00000000000b") })));
        return Render<ProjectDetailSection>(p => p.Add(s => s.ProjectId, Shop).Add(s => s.ConfigClient, _settings.Object).Add(s => s.OnShowStatus, s => _statuses.Add(s)));
    }

    private static (string? Group, string Name)[] Options(IRenderedComponent<ProjectDetailSection> cut) =>
        cut.FindAll("[data-testid=project-epic-provider-select] option").Select(o => (o.ParentElement!.GetAttribute("label"), o.TextContent)).ToArray();

    private static Task SaveAsync(IRenderedComponent<ProjectDetailSection> cut) => cut.Find("[data-testid=project-save-overview]").ClickAsync(new());

    [Fact]
    public void AProjectAdmin_SeesTheGlobalTrackerByName_AndIsWarned()
    {
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)));

        Options(cut).Should().Equal((null, "— None —"), ("Global issue trackers", "Name of global-1"), ("Project issue trackers", "Name of own-1"));
        cut.Find("[data-testid=project-epic-provider-select]").GetAttribute("value").Should().Be("global-1");
        cut.Find("[data-testid=epic-tracker-warning]").TextContent.Should().Be("Only a global admin can select this global tracker again.");
    }

    [Theory]
    [InlineData("own-1", "own-1")]
    [InlineData("", null)]
    public async Task AProjectAdmin_ChoosesAnOwnTrackerOrNone(string chosen, string? expected)
    {
        TrackerRouteStores();
        PipelineProject? saved = null;
        _settings.Setup(c => c.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Callback((PipelineProject p, CancellationToken _) => saved = p).Returns(Task.CompletedTask);
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)));

        cut.Find("[data-testid=project-epic-provider-select]").Change(chosen);
        await SaveAsync(cut);

        _connections.Verify(c => c.SetEpicTrackerAsync(Shop, expected, It.IsAny<CancellationToken>()), Times.Once);
        saved!.EpicIssueProviderId.Should().Be(expected);
        cut.FindAll("[data-testid=epic-tracker-warning]").Should().BeEmpty();
        _statuses.Should().Equal(("Project overview saved.", false));
    }

    [Fact]
    public async Task ARefusedTracker_SavesNothingOfThePage()
    {
        _connections.Setup(c => c.SetEpicTrackerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("This tracker is already used in another project."));
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)));

        cut.Find("[data-testid=project-epic-provider-select]").Change("own-1");
        await SaveAsync(cut);
        // The refused tracker is not stored, so the next save tries it again instead of skipping it.
        await SaveAsync(cut);

        var refused = ("Failed to save: This tracker is already used in another project.", true);
        _statuses.Should().Equal(refused, refused);
        _connections.Verify(c => c.SetEpicTrackerAsync(Shop, "own-1", It.IsAny<CancellationToken>()), Times.Exactly(2));
        _settings.Verify(c => c.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnchangedTracker_IsNotSent()
    {
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)));

        await SaveAsync(cut);

        _connections.Verify(c => c.SetEpicTrackerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheGlobalAdmin_AlsoChoosesGlobalTrackers_ButNoneOfAnotherProject()
    {
        PipelineProject? saved = null;
        _settings.Setup(c => c.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Callback((PipelineProject p, CancellationToken _) => saved = p).Returns(Task.CompletedTask);
        var cut = Show(TestAccess.Global(AccessRole.Admin));

        Options(cut).Select(o => o.Name).Should().Equal("— None —", "Name of global-1", "Name of global-2", "Name of own-1");
        cut.FindAll("[data-testid=epic-tracker-warning]").Should().BeEmpty();
        cut.Find("[data-testid=project-epic-provider-select]").Change("global-2");
        await SaveAsync(cut);

        saved!.EpicIssueProviderId.Should().Be("global-2");
        _connections.Verify(c => c.SetEpicTrackerAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void AMissingTracker_StaysSelected_UnderItsId()
    {
        _stored = _stored with { EpicIssueProviderId = "gone" };
        _connections.Setup(c => c.GetConnectionsAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(new UiProjectConnections([], [], "gone", [], [], 0));

        Options(Show(TestAccess.Global(AccessRole.Admin))).Should().Contain(("Global issue trackers", "Name of gone"));
    }

    // ── The tracker after a save (issue #5170) ──────────────────────────

    /// <summary>The project admin's tracker route stores on its own, before the project is saved.</summary>
    private void TrackerRouteStores() =>
        _connections.Setup(c => c.SetEpicTrackerAsync(Shop, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback((string _, string? id, CancellationToken _) => _stored = _stored with { EpicIssueProviderId = id }).Returns(Task.CompletedTask);

    [Fact]
    public async Task ATrackerStoredBeforeARefusedProjectSave_CanStillBeChangedBack()
    {
        _stored = _stored with { EpicIssueProviderId = "own-1" };
        TrackerRouteStores();
        _settings.SetupSequence(c => c.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Refused."))
            .Returns(Task.CompletedTask);
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)));

        cut.Find("[data-testid=project-epic-provider-select]").Change("");
        await SaveAsync(cut);
        cut.Find("[data-testid=project-epic-provider-select]").Change("own-1");
        await SaveAsync(cut);

        _connections.Verify(c => c.SetEpicTrackerAsync(Shop, "own-1", It.IsAny<CancellationToken>()), Times.Once);
        _settings.Verify(c => c.SaveProjectAsync(
            It.Is<PipelineProject>(p => p.EpicIssueProviderId == "own-1"), It.IsAny<CancellationToken>()), Times.Once);
        _statuses.Should().Equal(("Failed to save: Refused.", true), ("Project overview saved.", false));
    }

    [Fact]
    public async Task ATrackerStoredBeforeARefusedProjectSave_ReplacesTheGlobalOneOnThePage()
    {
        TrackerRouteStores();
        _settings.Setup(c => c.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Refused."));
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin)));

        cut.Find("[data-testid=project-epic-provider-select]").Change("own-1");
        await SaveAsync(cut);

        cut.FindAll("[data-testid=epic-tracker-warning]").Should().BeEmpty();
        Options(cut).Should().Equal((null, "— None —"), ("Project issue trackers", "Name of own-1"));
    }

    [Fact]
    public async Task AMissingTracker_LeavesTheListOnceAnotherOneIsSaved()
    {
        _stored = _stored with { EpicIssueProviderId = "gone" };
        var cut = Show(TestAccess.Global(AccessRole.Admin));

        cut.Find("[data-testid=project-epic-provider-select]").Change("global-2");
        await SaveAsync(cut);

        Options(cut).Select(o => o.Name).Should().Equal("— None —", "Name of global-1", "Name of global-2", "Name of own-1");
    }

    [Fact]
    public async Task ATrackerStoredAfterAnotherProjectWasOpened_IsNotTakenForThatProject()
    {
        const string Payments = "0a620000-0000-4000-8000-00000000000c";
        var pending = new TaskCompletionSource();
        var saved = new List<PipelineProject>();
        _stored = _stored with { BrainReadOnly = true };
        _connections.Setup(c => c.SetEpicTrackerAsync(Shop, "own-1", It.IsAny<CancellationToken>())).Returns(pending.Task);
        _connections.Setup(c => c.GetConnectionsAsync(Payments, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiProjectConnections([], [], null, [], [], 0));
        _settings.Setup(c => c.GetProjectByIdAsync(Payments, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineProject { Id = Payments, Name = "Payments" });
        _settings.Setup(c => c.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Callback((PipelineProject p, CancellationToken _) => saved.Add(p)).Returns(Task.CompletedTask);
        var cut = Show(TestAccess.Scoped((Shop, AccessRole.Admin), (Payments, AccessRole.Admin)));

        cut.Find("[data-testid=project-epic-provider-select]").Change("own-1");
        var save = SaveAsync(cut);
        cut.Render(p => p.Add(s => s.ProjectId, Payments));
        await cut.InvokeAsync(() => pending.SetResult());
        await save;
        await SaveAsync(cut);

        saved.Select(p => p.Id).Should().Equal(Shop, Payments);
        saved[0].BrainReadOnly.Should().BeTrue("the operator's fields come from the project that is saved");
        _connections.Verify(c => c.SetEpicTrackerAsync(Payments, It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
