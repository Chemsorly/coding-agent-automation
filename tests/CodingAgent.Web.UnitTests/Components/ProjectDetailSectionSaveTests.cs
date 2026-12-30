using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Auth;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// The save buttons of the project page (issue #5170). All six share one flow, and every tab builds its save from the
/// project the page holds, so that project takes new values only after the API accepted them.
/// </summary>
public sealed class ProjectDetailSectionSaveTests : BunitContext
{
    private const string Shop = "p1";
    private const string Other = "p2";

    private readonly Mock<IUiSettingsClient> _settings = new();
    private readonly List<PipelineProject> _saved = [];
    private readonly List<(string Message, bool IsError)> _statuses = [];
    private int _projectSavedCalls;
    // The API's answer to the next save; it accepts every other one.
    private Task? _nextAnswer;

    private PipelineProject _stored = new()
    {
        Id = Shop,
        Name = "Shop",
        Description = "Stored description",
        Enabled = true,
        EpicIssueProviderId = "ep-1",
        Secrets = new Dictionary<string, string> { ["TOKEN"] = "stored-token" },
        McpServers = [new McpServerConfig { Name = "stored-server", Command = "uvx" }],
    };

    private readonly PipelineProject _other = new()
    {
        Id = Other,
        Name = "Other",
        Description = "Other description",
        Enabled = true,
        Secrets = new Dictionary<string, string> { ["OTHER"] = "other-value" },
    };

    public ProjectDetailSectionSaveTests()
    {
        _settings.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        _settings.Setup(s => s.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored);
        _settings.Setup(s => s.GetProjectByIdAsync(Other, It.IsAny<CancellationToken>())).ReturnsAsync(_other);
        _settings.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _settings.Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>())).ReturnsAsync([]);
        _settings.Setup(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Returns((PipelineProject project, CancellationToken _) =>
            {
                _saved.Add(project);
                var answer = _nextAnswer ?? Task.CompletedTask;
                _nextAnswer = null;
                return answer;
            });
        Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        Services.AddSingleton(ProjectPageClients.UiConfig().Object);
        Services.AddSingleton(ProjectPageClients.Connections().Object);
        Services.AddSingleton(Mock.Of<IUiProviderClient>(c => c.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>())
            == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig> { Tracker("ep-1"), Tracker("ep-2") })));
        Services.AddSingleton(Mock.Of<IUiNotificationClient>());
        Services.AddSingleton<TimeProvider>(new FakeTimeProvider());
    }

    private static ProviderConfig Tracker(string id) =>
        new() { Id = id, Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = $"Name of {id}" };

    private IRenderedComponent<ProjectDetailSection> Show() =>
        Render<ProjectDetailSection>(p => p
            .Add(s => s.ProjectId, Shop)
            .Add(s => s.ConfigClient, _settings.Object)
            .Add(s => s.OnShowStatus, s => _statuses.Add(s))
            .Add(s => s.OnProjectSaved, () => _projectSavedCalls++));

    private static void OpenTab(IRenderedComponent<ProjectDetailSection> cut, string name) =>
        cut.FindAll(".tab-btn").Single(b => b.TextContent.Trim() == name).Click();

    private static void Click(IRenderedComponent<ProjectDetailSection> cut, string text) =>
        cut.FindAll("button").Single(b => b.TextContent.Trim() == text).Click();

    /// <summary>Saves the two tabs that send what the page holds: Secrets builds on the project, Settings on its draft.</summary>
    private static void SaveSecretsAndSettings(IRenderedComponent<ProjectDetailSection> cut)
    {
        OpenTab(cut, "Secrets");
        Click(cut, "Save Secrets");
        OpenTab(cut, "Settings");
        Click(cut, "Save Settings");
    }

    /// <summary>Changes what the tab saves, and returns the project its save must then send.</summary>
    private PipelineProject Edit(IRenderedComponent<ProjectDetailSection> cut, string tab)
    {
        switch (tab)
        {
            case "Overview":
                cut.Find("[data-testid=project-name-input]").Change("Typed name");
                cut.Find("[data-testid=project-description-input]").Change("Typed description");
                cut.Find(".form-checkbox input").Change(false);
                cut.Find("[data-testid=project-epic-provider-select]").Change("ep-2");
                return _stored with { Name = "Typed name", Description = "Typed description", Enabled = false, EpicIssueProviderId = "ep-2" };
            case "Secrets":
                cut.Find("input.secret-value-input").Change("typed-token");
                Click(cut, "+ Add Secret");
                cut.FindAll("input.secret-key-input")[1].Change("NEW_KEY");
                cut.FindAll("input.secret-value-input")[1].Change("new-value");
                return _stored with { Secrets = new Dictionary<string, string> { ["TOKEN"] = "typed-token", ["NEW_KEY"] = "new-value" } };
            default:
                cut.Find(".btn-add").Click();
                cut.Find("input[placeholder='e.g. context7']").Change("typed-server");
                cut.Find("input[placeholder='e.g. uvx']").Change("npx");
                Click(cut, "Save Server");
                return _stored with { McpServers = [.. _stored.McpServers!, new McpServerConfig { Name = "typed-server", Command = "npx" }] };
        }
    }

    // ── A refused save ──────────────────────────────────────────────────

    [Theory]
    [InlineData("Overview", "Save Overview")]
    [InlineData("Secrets", "Save Secrets")]
    [InlineData("MCP Servers", "Save MCP Servers")]
    public void ARefusedSave_IsNotSentByAnotherTab_UntilItsOwnTabSavesIt(string tab, string button)
    {
        var cut = Show();
        OpenTab(cut, tab);
        var edited = Edit(cut, tab);
        _nextAnswer = Task.FromException(new InvalidOperationException("Refused."));

        Click(cut, button);

        _statuses.Should().Equal(("Failed to save: Refused.", true));
        _saved.Should().ContainSingle().Which.Should().BeEquivalentTo(edited);

        OpenTab(cut, "Settings");
        Click(cut, "Save Settings");

        _saved.Should().HaveCount(2);
        _saved[1].Should().BeEquivalentTo(_stored);

        // The tab still shows the edit; once its own save is accepted, the other tabs send it too.
        OpenTab(cut, tab);
        Click(cut, button);
        OpenTab(cut, "Settings");
        Click(cut, "Save Settings");

        _saved.Should().HaveCount(4);
        _saved[3].Should().BeEquivalentTo(edited);
    }

    // ── Another project opened while a save runs ────────────────────────

    [Theory]
    [InlineData("Overview", "Save Overview", "Project overview saved.")]
    [InlineData("Secrets", "Save Secrets", "Project secrets saved.")]
    [InlineData("Project Review", "Save Project Review", "Project review saved.")]
    [InlineData("Settings", "Save Settings", "Project settings saved.")]
    [InlineData("MCP Servers", "Save MCP Servers", "Project MCP servers saved.")]
    public async Task ASaveThatEndsAfterAnotherProjectWasOpened_LeavesThatProjectAlone(string tab, string button, string done)
    {
        var pending = new TaskCompletionSource();
        var cut = Show();
        OpenTab(cut, tab);
        _nextAnswer = pending.Task;
        Click(cut, button);

        cut.Render(p => p.Add(s => s.ProjectId, Other));
        await cut.InvokeAsync(() => pending.SetResult());
        // Runs after the late save on the renderer's dispatcher, so that save has ended.
        await cut.InvokeAsync(() => { });

        // The project was stored, so the late save is still reported.
        _statuses.Should().Equal((done, false));
        _projectSavedCalls.Should().Be(1);
        SaveSecretsAndSettings(cut);

        _saved.Skip(1).Should().HaveCount(2).And.AllSatisfy(p => p.Should().BeEquivalentTo(_other));
    }

    [Fact]
    public async Task ANotificationsReloadThatEndsAfterAnotherProjectWasOpened_LeavesThatProjectAlone()
    {
        var reload = new TaskCompletionSource<PipelineProject?>();
        _settings.SetupSequence(s => s.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_stored)
            .Returns(reload.Task);
        var cut = Show();
        OpenTab(cut, "Notifications");
        Click(cut, "Save notifications");

        cut.Render(p => p.Add(s => s.ProjectId, Other));
        await cut.InvokeAsync(() => reload.SetResult(_stored with
        {
            Notifications = new ProjectNotifications { Destinations = [], Templates = new Dictionary<string, NotificationTemplate>() },
        }));
        // Runs after the late reload on the renderer's dispatcher, so that save has ended.
        await cut.InvokeAsync(() => { });
        SaveSecretsAndSettings(cut);

        _saved.Skip(1).Should().HaveCount(2).And.AllSatisfy(p => p.Should().BeEquivalentTo(_other));
    }

    // ── What every save button does ─────────────────────────────────────

    /// <summary>Tab, its save button, and the name the permission check is asked for.</summary>
    public static TheoryData<string, string, string> GuardNames => new()
    {
        { "Overview", "Save Overview", "SaveOverview" },
        { "Secrets", "Save Secrets", "SaveSecrets" },
        { "Project Review", "Save Project Review", "SaveProjectReview" },
        { "Settings", "Save Settings", "SaveSettings" },
        { "MCP Servers", "Save MCP Servers", "SaveMcpServers" },
        { "Notifications", "Save notifications", "SaveNotifications" },
    };

    /// <summary>Tab, its save button, and the message after a stored project.</summary>
    public static TheoryData<string, string, string> SuccessTexts => new()
    {
        { "Overview", "Save Overview", "Project overview saved." },
        { "Secrets", "Save Secrets", "Project secrets saved." },
        { "Project Review", "Save Project Review", "Project review saved." },
        { "Settings", "Save Settings", "Project settings saved." },
        { "MCP Servers", "Save MCP Servers", "Project MCP servers saved." },
        { "Notifications", "Save notifications", "Project notifications saved." },
    };

    private Mock<IAccessGuard> DenyingGuard()
    {
        var guard = new Mock<IAccessGuard>();
        guard.Setup(g => g.DemandAsync(It.IsAny<AccessRole>(), It.IsAny<string?>(), It.IsAny<string>()))
            .ThrowsAsync(new AccessDeniedException("denied"));
        Services.AddSingleton(guard.Object);
        return guard;
    }

    [Theory]
    [MemberData(nameof(GuardNames))]
    public void ADeniedSave_SaysSo_AndStoresNothing(string tab, string button, string action)
    {
        var guard = DenyingGuard();
        var cut = Show();
        OpenTab(cut, tab);

        Click(cut, button);

        guard.Verify(g => g.DemandAsync(AccessRole.Admin, Shop, action), Times.Once);
        guard.VerifyNoOtherCalls();
        _statuses.Should().Equal((AccessDeniedException.UserMessage, true));
        _saved.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(SuccessTexts))]
    public void AnAcceptedSave_StoresTheProjectOnce_AndSaysWhatItSaved(string tab, string button, string done)
    {
        var cut = Show();
        OpenTab(cut, tab);

        Click(cut, button);

        _statuses.Should().Equal((done, false));
        _saved.Should().ContainSingle();
    }

    [Theory]
    [MemberData(nameof(GuardNames))]
    public void AProjectAdminsSaveOfADeletedProject_SaysSo_AndStoresNothing(string tab, string button, string action)
    {
        _settings.SetupSequence(s => s.GetProjectByIdAsync(Shop, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_stored)
            .ReturnsAsync((PipelineProject?)null);
        Services.AddTestAccess(TestAccess.Scoped((Shop, AccessRole.Admin)));
        var cut = Show();
        OpenTab(cut, tab);

        Click(cut, button);

        _statuses.Should().Equal([("Failed to save: project no longer exists.", true)], action);
        _saved.Should().BeEmpty();
    }

    // ── What differs between the save buttons ───────────────────────────

    [Theory]
    [InlineData("Secrets", "Save Secrets")]
    [InlineData("Settings", "Save Settings")]
    public void AWrongSecretRow_IsReportedBeforeThePermissionCheck(string tab, string button)
    {
        var guard = DenyingGuard();
        var cut = Show();
        OpenTab(cut, "Secrets");
        cut.Find("input.secret-key-input").Change("1BAD");
        OpenTab(cut, tab);

        Click(cut, button);

        guard.VerifyNoOtherCalls();
        _statuses.Should().BeEmpty();
        _saved.Should().BeEmpty();
    }

    [Theory]
    [InlineData("", null, 0)]
    [InlineData("b.txt", new[] { "b.txt" }, 1)]
    public void AfterASettingsSave_TheOverridesShowWhatWasStored(string typed, string[]? expected, int rows)
    {
        _stored = _stored with { BlacklistedPaths = ["a.txt"] };
        var cut = Show();
        OpenTab(cut, "Settings");
        cut.Find("[data-setting='BlacklistedPaths'] input").Change(typed);

        Click(cut, "Save Settings");

        // An emptied list is stored as no override, so its row is gone.
        Assert.Equal(expected, Assert.Single(_saved).BlacklistedPaths);
        cut.FindAll("[data-setting='BlacklistedPaths']").Should().HaveCount(rows);
    }

    [Fact]
    public void AReviewerStoredWithoutAName_IsSavedUnderTheDefaultName()
    {
        _stored = _stored with { ProjectReviewers = [new ReviewAgent { Name = "  ", Prompt = "Check the contracts" }] };
        var cut = Show();
        OpenTab(cut, "Project Review");

        Click(cut, "Save Project Review");

        Assert.Single(Assert.Single(_saved).ProjectReviewers, r => r.Name == PipelineConfigurationDefaults.DefaultProjectReviewerName);
    }

    [Fact]
    public void AServerRemovedAfterASave_IsStillSentUntilTheMcpTabIsSavedAgain()
    {
        var cut = Show();
        OpenTab(cut, "MCP Servers");
        Click(cut, "Save MCP Servers");

        cut.Find("tbody .btn-delete").Click();
        OpenTab(cut, "Settings");
        Click(cut, "Save Settings");

        _saved.Should().HaveCount(2);
        _saved[1].McpServers.Should().ContainSingle().Which.Name.Should().Be("stored-server");
    }
}
