using Bunit;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using CodingAgent.Web.UnitTests.Auth;
using CodingAgent.Web.UnitTests.TestUtilities;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Spec 059: the project page's Notifications tab.</summary>
public class ProjectNotificationsTabComponentTests : BunitContext
{
    private const string ProjectId = "p1";
    private const string DiscordUrl = "https://discord.com/api/webhooks/423456789012345678/e2e-token_AbC";
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

    private readonly Mock<IUiNotificationClient> _notificationClient = new();
    private readonly Mock<IUiSettingsClient> _mockStore = new();
    private readonly FakeTimeProvider _time = new(Now);
    private readonly List<(string Message, bool IsError)> _statuses = [];
    private readonly List<ProjectNotifications> _saves = [];

    public ProjectNotificationsTabComponentTests()
    {
        Services.AddSingleton(_notificationClient.Object);
        Services.AddSingleton<TimeProvider>(_time);
        _notificationClient.Setup(c => c.GetProjectStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<UiDeliveryStatus>());
        _notificationClient.Setup(c => c.SendProjectTestAsync(It.IsAny<string>(), It.IsAny<NotificationDestination>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiNotificationTestResult(true, 200, "Test notification delivered."));
    }

    private void SetupSectionDefaults(bool globalAdmin = true, AccessRole projectRole = AccessRole.Admin)
    {
        if (globalAdmin)
            Services.AddTestAccess(TestAccess.Global(AccessRole.Admin));
        else
            Services.AddTestAccess(TestAccess.Scoped((ProjectId, projectRole)));

        _mockStore.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineConfiguration());
        Services.AddSingleton(Mock.Of<IUiProviderClient>(c =>
            c.GetProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>()) == Task.FromResult<IReadOnlyList<ProviderConfig>>(new List<ProviderConfig>())));
        Services.AddSingleton(ProjectPageClients.UiConfig().Object);
        Services.AddSingleton(ProjectPageClients.Connections().Object);
        _mockStore.Setup(s => s.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineProject>());
        _mockStore.Setup(s => s.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());
        _mockStore.Setup(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private IRenderedComponent<ProjectDetailSection> RenderSection() =>
        Render<ProjectDetailSection>(p => p
            .Add(s => s.ProjectId, ProjectId)
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string Message, bool IsError)>(this, s => _statuses.Add(s))));

    private IRenderedComponent<ProjectNotificationsTab> RenderTab(
        ProjectNotifications? notifications = null,
        Action<ProjectNotifications>? onSave = null,
        Action<(string Message, bool IsError)>? onShowStatus = null) =>
        Render<ProjectNotificationsTab>(p =>
        {
            AddTabParameters(p, notifications, onSave, onShowStatus);
        });

    private async Task SetTabParametersAsync(IRenderedComponent<ProjectNotificationsTab> cut, ProjectNotifications? notifications)
    {
        var parameters = new Dictionary<string, object?>
        {
            [nameof(ProjectNotificationsTab.ProjectId)] = ProjectId,
            [nameof(ProjectNotificationsTab.Notifications)] = notifications,
            [nameof(ProjectNotificationsTab.OnSave)] = EventCallback.Factory.Create<ProjectNotifications>(this, n => _saves.Add(n)),
            [nameof(ProjectNotificationsTab.OnShowStatus)] = EventCallback.Factory.Create<(string Message, bool IsError)>(this, s => _statuses.Add(s)),
        };
        await cut.InvokeAsync(() => cut.Instance.SetParametersAsync(ParameterView.FromDictionary(parameters)));
    }

    private void AddTabParameters(
        ComponentParameterCollectionBuilder<ProjectNotificationsTab> p,
        ProjectNotifications? notifications,
        Action<ProjectNotifications>? onSave,
        Action<(string Message, bool IsError)>? onShowStatus)
    {
        p.Add(x => x.ProjectId, ProjectId);
        p.Add(x => x.Notifications, notifications);
        p.Add(x => x.OnSave, EventCallback.Factory.Create<ProjectNotifications>(this, n =>
        {
            _saves.Add(n);
            onSave?.Invoke(n);
        }));
        p.Add(x => x.OnShowStatus, EventCallback.Factory.Create<(string Message, bool IsError)>(this, s =>
        {
            _statuses.Add(s);
            onShowStatus?.Invoke(s);
        }));
    }

    private static ProjectNotifications Notifications(params NotificationDestination[] destinations) =>
        new()
        {
            Destinations = destinations,
            Templates = new Dictionary<string, NotificationTemplate>(),
        };

    private static NotificationDestination Destination(
        string name = "team",
        Guid? id = null,
        string type = NotificationTargets.Discord,
        string url = "****",
        string host = "discord.com",
        IReadOnlyList<string>? events = null,
        bool enabled = true) =>
        new()
        {
            Id = id ?? Guid.Empty,
            Name = name,
            Type = type,
            Url = url,
            Host = host,
            Events = events ?? NotificationEventKinds.ProjectEvents.ToList(),
            Enabled = enabled,
        };

    private static void FillDestination<TComponent>(IRenderedComponent<TComponent> cut, string name, string url)
        where TComponent : IComponent
    {
        cut.Find("[data-testid='project-destination-name']").Input(name);
        cut.Find("[data-testid='project-destination-url']").Input(url);
    }

    private static void OpenAddForm<TComponent>(IRenderedComponent<TComponent> cut)
        where TComponent : IComponent =>
        cut.Find("[data-testid='project-destination-add']").Click();

    // ── Project page integration ─────────────────────────────────────────

    [Fact]
    public void NotificationsTab_IsShownOnTheProjectPage_AndOpensTheTab()
    {
        SetupSectionDefaults();
        _mockStore.Setup(s => s.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineProject { Id = ProjectId, Name = "Test" });

        var cut = RenderSection();

        var button = cut.FindAll(".tab-btn").First(b => b.TextContent.Trim() == "Notifications");
        button.Click();

        Assert.NotNull(cut.Find("[data-testid='project-notifications-tab']"));
    }

    [Fact]
    public void NotificationsTab_IsHidden_ForNonAdmin()
    {
        SetupSectionDefaults(globalAdmin: false, projectRole: AccessRole.Operator);
        _mockStore.Setup(s => s.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineProject { Id = ProjectId, Name = "Test" });

        var cut = RenderSection();

        Assert.DoesNotContain(cut.FindAll(".tab-btn"), b => b.TextContent.Trim() == "Notifications");
        Assert.Empty(cut.FindAll("[data-testid='project-notifications-tab']"));
    }

    [Fact]
    public void SaveNotifications_SavesTheProject_AndReloadsIt()
    {
        SetupSectionDefaults();
        var project = new PipelineProject { Id = ProjectId, Name = "Test" };
        var getCalls = 0;
        var saveCompleted = false;
        var savedId = Guid.NewGuid();
        _mockStore.Setup(s => s.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                getCalls++;
                return saveCompleted
                    ? project with
                    {
                        Notifications = new ProjectNotifications
                        {
                            Destinations = [Destination("team", id: savedId, url: "****", events: [NotificationEventKinds.RunFailed])],
                            Templates = new Dictionary<string, NotificationTemplate>(),
                        },
                    }
                    : project;
            });
        PipelineProject? saved = null;
        _mockStore.Setup(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Callback<PipelineProject, CancellationToken>((p, _) =>
            {
                saved = p;
                saveCompleted = true;
            })
            .Returns(Task.CompletedTask);

        var cut = RenderSection();
        cut.FindAll(".tab-btn").First(b => b.TextContent.Trim() == "Notifications").Click();
        OpenAddForm(cut);
        FillDestination(cut, "team", DiscordUrl);
        cut.Find("[data-testid='project-destination-save']").Click();
        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() => Assert.NotNull(saved));
        var savedDestination = Assert.Single(saved!.Notifications!.Destinations);
        Assert.Equal("team", savedDestination.Name);
        Assert.Equal(DiscordUrl, savedDestination.Url);
        Assert.Equal(Guid.Empty, savedDestination.Id);
        Assert.True(NotificationEventKinds.ProjectEvents.SequenceEqual(savedDestination.Events));
        Assert.Equal(2, getCalls);
        Assert.Contains(_statuses, s => s.Message == "Project notifications saved." && !s.IsError);
    }

    [Fact]
    public void SettingsSave_AfterNotificationsSave_SendsTheSavedDestinations()
    {
        SetupSectionDefaults();
        var project = new PipelineProject { Id = ProjectId, Name = "Test" };
        var savedId = Guid.NewGuid();
        var saveCompleted = false;
        var saves = new List<PipelineProject>();
        _mockStore.Setup(s => s.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => saveCompleted
                ? project with
                {
                    Notifications = new ProjectNotifications
                    {
                        Destinations = [Destination("team", id: savedId, url: "****", host: "discord.com")],
                        Templates = new Dictionary<string, NotificationTemplate>(),
                    },
                }
                : project);
        _mockStore.Setup(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Callback<PipelineProject, CancellationToken>((p, _) =>
            {
                saves.Add(p);
                saveCompleted = true;
            })
            .Returns(Task.CompletedTask);

        var cut = RenderSection();
        cut.FindAll(".tab-btn").First(b => b.TextContent.Trim() == "Notifications").Click();
        cut.Find("[data-testid='project-notifications-save']").Click();
        cut.WaitForAssertion(() => Assert.Single(saves));
        cut.WaitForAssertion(() =>
            _mockStore.Verify(s => s.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()), Times.Exactly(2)));

        // Secrets builds on the project the page holds. It is saved first: a Settings save puts the draft's notifications
        // into that project.
        cut.FindAll(".tab-btn").First(b => b.TextContent.Trim() == "Secrets").Click();
        cut.FindAll("button.btn-save").Single(b => b.TextContent.Trim() == "Save Secrets").Click();
        cut.WaitForAssertion(() => Assert.Equal(2, saves.Count));
        Assert.Equal(savedId, Assert.Single(saves[^1].Notifications!.Destinations).Id);

        cut.FindAll(".tab-btn").First(b => b.TextContent.Trim() == "Settings").Click();
        cut.FindAll("button.btn-save").Single(b => b.TextContent.Trim() == "Save Settings").Click();
        cut.WaitForAssertion(() => Assert.Equal(3, saves.Count));

        var savedDestination = Assert.Single(saves[^1].Notifications!.Destinations);
        Assert.Equal(savedId, savedDestination.Id);
        Assert.Equal("****", savedDestination.Url);
    }

    [Fact]
    public void SaveNotifications_AsProjectAdmin_PreservesOperatorFields_AndReloads()
    {
        SetupSectionDefaults(globalAdmin: false);
        var stored = new PipelineProject
        {
            Id = ProjectId,
            Name = "Test",
            Enabled = false,
            EpicIssueProviderId = "epic",
            BrainReadOnly = true,
            BrainConsolidationReviewEnabled = true,
        };
        var getCalls = 0;
        _mockStore.Setup(s => s.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()))
            .Callback(() => getCalls++)
            .ReturnsAsync(stored);
        PipelineProject? saved = null;
        _mockStore.Setup(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .Callback<PipelineProject, CancellationToken>((p, _) => saved = p)
            .Returns(Task.CompletedTask);

        var cut = RenderSection();
        cut.FindAll(".tab-btn").First(b => b.TextContent.Trim() == "Notifications").Click();
        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() => Assert.NotNull(saved));
        Assert.False(saved!.Enabled);
        Assert.Equal("epic", saved.EpicIssueProviderId);
        Assert.True(saved.BrainReadOnly);
        Assert.True(saved.BrainConsolidationReviewEnabled);
        cut.WaitForAssertion(() => Assert.Equal(3, getCalls));
    }

    [Fact]
    public void SaveNotifications_WhenSaveThrows_ReportsTheError()
    {
        SetupSectionDefaults();
        var project = new PipelineProject { Id = ProjectId, Name = "Test" };
        _mockStore.Setup(s => s.GetProjectByIdAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(project);
        _mockStore.Setup(s => s.SaveProjectAsync(It.IsAny<PipelineProject>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down"));

        var cut = RenderSection();
        cut.FindAll(".tab-btn").First(b => b.TextContent.Trim() == "Notifications").Click();
        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() =>
            Assert.Contains(_statuses, s => s.Message == "Failed to save: db down" && s.IsError));
    }

    // ── Notifications tab component ──────────────────────────────────────

    [Fact]
    public void ANewDestination_HasAllEventsChecked_AndDiscordSelected()
    {
        var cut = RenderTab(new ProjectNotifications());

        OpenAddForm(cut);

        Assert.Equal("discord", cut.Find("[data-testid='project-destination-type']").GetAttribute("value"));
        foreach (var kind in NotificationEventKinds.ProjectEvents)
        {
            var checkbox = cut.Find($"[data-testid='project-destination-event-{kind}']");
            Assert.True(checkbox.HasAttribute("checked"));
        }
        Assert.True(cut.Find("[data-testid='project-destination-enabled']").HasAttribute("checked"));
        Assert.Equal("", cut.Find("[data-testid='project-destination-url']").GetAttribute("value"));
    }

    [Fact]
    public void EditingAStoredDestination_StartsWithTheMask()
    {
        var destination = Destination("team", id: Guid.NewGuid(), url: "****");
        var cut = RenderTab(Notifications(destination));

        cut.Find("[data-testid='project-destination-row-0'] .btn-edit").Click();

        Assert.Equal("****", cut.Find("[data-testid='project-destination-url']").GetAttribute("value"));
        Assert.Equal("team", cut.Find("[data-testid='project-destination-name']").GetAttribute("value"));
        Assert.Contains("Edit destination", cut.Find("[data-testid='project-destination-form']").TextContent);
    }

    [Fact]
    public void EditingAStoredDestination_AndSaving_ReplacesInPlace_KeepingTheId()
    {
        var id = Guid.NewGuid();
        var cut = RenderTab(Notifications(Destination("team", id: id, url: "****")));

        cut.Find("[data-testid='project-destination-row-0'] .btn-edit").Click();
        cut.Find("[data-testid='project-destination-name']").Input("renamed");
        cut.Find("[data-testid='project-destination-save']").Click();

        var row = cut.Find("[data-testid='project-destination-row-0']");
        Assert.Contains("renamed", row.TextContent);
        Assert.Single(cut.FindAll("[data-testid^='project-destination-row-']"));

        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() => Assert.Single(_saves));
        var saved = Assert.Single(_saves[0].Destinations);
        Assert.Equal(id, saved.Id);
        Assert.Equal("renamed", saved.Name);
        Assert.Equal("****", saved.Url);
    }

    [Fact]
    public void Remove_AsksForConfirmation_ThenRemovesTheRow()
    {
        var cut = RenderTab(Notifications(Destination("team", id: Guid.NewGuid())));

        cut.Find("[data-testid='project-destination-row-0'] .btn-delete").Click();

        var confirm = cut.Find("[data-testid='project-destination-confirm']");
        Assert.Contains("Remove destination team? It is deleted when you save the notifications.", confirm.TextContent);
        Assert.NotNull(cut.Find("[data-testid='project-destination-row-0']"));

        confirm.QuerySelector(".btn-cancel")!.Click();
        Assert.Empty(cut.FindAll("[data-testid='project-destination-confirm']"));
        Assert.NotNull(cut.Find("[data-testid='project-destination-row-0']"));

        cut.Find("[data-testid='project-destination-row-0'] .btn-delete").Click();
        cut.Find("[data-testid='project-destination-remove-confirm']").Click();

        Assert.Empty(cut.FindAll("[data-testid='project-destination-row-0']"));
        Assert.Empty(cut.FindAll("[data-testid='project-destinations-table']"));
        Assert.Empty(_saves);
    }

    [Fact]
    public void SendTest_PostsTheFormValues_AndShowsTheResult()
    {
        NotificationDestination? sent = null;
        _notificationClient.Setup(c => c.SendProjectTestAsync(ProjectId, It.IsAny<NotificationDestination>(), It.IsAny<CancellationToken>()))
            .Callback<string, NotificationDestination, CancellationToken>((_, d, _) => sent = d)
            .ReturnsAsync(new UiNotificationTestResult(true, 200, "Test notification delivered."));
        var cut = RenderTab(new ProjectNotifications());
        OpenAddForm(cut);
        FillDestination(cut, "team", DiscordUrl);

        cut.Find("[data-testid='project-destination-test']").Click();

        cut.WaitForAssertion(() => Assert.NotNull(sent));
        Assert.Equal("team", sent!.Name);
        Assert.Equal(NotificationTargets.Discord, sent.Type);
        Assert.Equal(DiscordUrl, sent.Url);
        Assert.Equal(Guid.Empty, sent.Id);
        Assert.True(NotificationEventKinds.ProjectEvents.SequenceEqual(sent.Events));
        Assert.True(sent.Enabled);
        cut.WaitForAssertion(() =>
            Assert.Contains(_statuses, s => s.Message == "Test notification delivered." && !s.IsError));
        cut.WaitForAssertion(() =>
            _notificationClient.Verify(c => c.GetProjectStatusAsync(ProjectId, It.IsAny<CancellationToken>()), Times.Exactly(2)));
    }

    [Fact]
    public void SendTest_Refusal_ShowsTheMessage_AndReenablesTheButton()
    {
        _notificationClient.Setup(c => c.SendProjectTestAsync(ProjectId, It.IsAny<NotificationDestination>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Destination 'team': the URL is not a Discord webhook URL."));
        var cut = RenderTab(new ProjectNotifications());
        OpenAddForm(cut);
        FillDestination(cut, "team", "not-a-url");

        cut.Find("[data-testid='project-destination-test']").Click();

        cut.WaitForAssertion(() =>
        {
            var errors = cut.Find("[data-testid='project-destination-errors']");
            Assert.Contains("the URL is not a Discord webhook URL", errors.TextContent);
            Assert.False(cut.Find("[data-testid='project-destination-test']").HasAttribute("disabled"));
            Assert.NotNull(cut.Find("[data-testid='project-destination-form']"));
        });
    }

    [Fact]
    public void SendTest_UnsuccessfulResult_ReportsAnError_AndReloadsStatuses()
    {
        _notificationClient.Setup(c => c.SendProjectTestAsync(ProjectId, It.IsAny<NotificationDestination>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiNotificationTestResult(false, 500, "Delivery failed."));
        var cut = RenderTab(new ProjectNotifications());
        OpenAddForm(cut);
        FillDestination(cut, "team", DiscordUrl);

        cut.Find("[data-testid='project-destination-test']").Click();

        cut.WaitForAssertion(() =>
            Assert.Contains(_statuses, s => s.Message == "Delivery failed." && s.IsError));
        cut.WaitForAssertion(() =>
            _notificationClient.Verify(c => c.GetProjectStatusAsync(ProjectId, It.IsAny<CancellationToken>()), Times.Exactly(2)));
    }

    [Fact]
    public void SendTest_WhenTheRequestFails_ShowsTheMessageAsAnError()
    {
        _notificationClient.Setup(c => c.SendProjectTestAsync(ProjectId, It.IsAny<NotificationDestination>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("service unavailable"));
        var cut = RenderTab(new ProjectNotifications());
        OpenAddForm(cut);
        FillDestination(cut, "team", DiscordUrl);

        cut.Find("[data-testid='project-destination-test']").Click();

        cut.WaitForAssertion(() =>
        {
            var errors = cut.Find("[data-testid='project-destination-errors']");
            Assert.Contains("service unavailable", errors.TextContent);
            Assert.False(cut.Find("[data-testid='project-destination-test']").HasAttribute("disabled"));
        });
    }

    [Fact]
    public void SendTest_IsDisabledWhileTheRequestRuns()
    {
        var pending = new TaskCompletionSource<UiNotificationTestResult>();
        _notificationClient.Setup(c => c.SendProjectTestAsync(ProjectId, It.IsAny<NotificationDestination>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = RenderTab(new ProjectNotifications());
        OpenAddForm(cut);
        FillDestination(cut, "team", DiscordUrl);

        cut.Find("[data-testid='project-destination-test']").Click();
        Assert.True(cut.Find("[data-testid='project-destination-test']").HasAttribute("disabled"));

        pending.SetResult(new UiNotificationTestResult(true, 200, "Test notification delivered."));
        cut.WaitForAssertion(() =>
            Assert.False(cut.Find("[data-testid='project-destination-test']").HasAttribute("disabled")));
    }

    [Fact]
    public void ShowsTheLastDeliveryOfEachSavedDestination()
    {
        var savedId = Guid.NewGuid();
        _notificationClient.Setup(c => c.GetProjectStatusAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiDeliveryStatus[]
            {
                new(savedId, "ops", Now.AddMinutes(-12), NotificationOutcomes.Delivered, 200, null, Now.AddMinutes(-12)),
            });
        var cut = RenderTab(Notifications(
            Destination("ops", id: savedId, host: "discord.com", events: [NotificationEventKinds.RunFailed]),
            Destination("new-one", id: Guid.Empty, url: "****", host: "", events: [NotificationEventKinds.RunPrReady], enabled: false)));

        var ops = cut.Find("[data-testid='project-destination-row-0']");
        Assert.Contains("ops", ops.TextContent);
        Assert.Contains("Discord", ops.TextContent);
        Assert.Contains("discord.com", ops.TextContent);
        Assert.Contains("Run failed", ops.TextContent);
        Assert.Contains("✓", ops.TextContent);
        Assert.Contains("Delivered 12 min ago", ops.TextContent);

        var unsaved = cut.Find("[data-testid='project-destination-row-1']");
        Assert.Contains("new-one", unsaved.TextContent);
        Assert.Contains("—", unsaved.TextContent);
        Assert.Contains("PR ready for review", unsaved.TextContent);
        Assert.Contains("✗", unsaved.TextContent);
        Assert.Contains("Not saved yet", unsaved.TextContent);
    }

    [Fact]
    public void StatusLoadFailure_ShowsTheErrorText()
    {
        _notificationClient.Setup(c => c.GetProjectStatusAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("status down"));
        var withDestination = RenderTab(Notifications(Destination("ops", id: Guid.NewGuid())));
        Assert.Contains("Last delivery could not be loaded.",
            withDestination.Find("[data-testid='project-destination-row-0']").TextContent);

        var withoutDestination = RenderTab(new ProjectNotifications());
        Assert.Equal("Last delivery could not be loaded.",
            withoutDestination.Find("[data-testid='project-destination-status-error']").TextContent);
    }

    [Fact]
    public void FirstLoad_WithNullNotifications_StillLoadsStatuses_AndShowsFailure()
    {
        _notificationClient.Setup(c => c.GetProjectStatusAsync(ProjectId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("status down"));

        var cut = RenderTab(notifications: null);

        Assert.Equal("Last delivery could not be loaded.",
            cut.Find("[data-testid='project-destination-status-error']").TextContent);
        _notificationClient.Verify(c => c.GetProjectStatusAsync(ProjectId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StaleStatusLoad_DoesNotOverwriteANewerStatus()
    {
        var savedId = Guid.NewGuid();
        var initial = new TaskCompletionSource<IReadOnlyList<UiDeliveryStatus>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        _notificationClient.Setup(c => c.GetProjectStatusAsync(ProjectId, It.IsAny<CancellationToken>()))
            .Returns(() => ++calls == 1
                ? initial.Task
                : Task.FromResult<IReadOnlyList<UiDeliveryStatus>>([
                    new(savedId, "ops", Now, NotificationOutcomes.Delivered, 200, null, Now)]));
        var cut = RenderTab(Notifications(Destination("ops", id: savedId)));
        OpenAddForm(cut);
        FillDestination(cut, "team", DiscordUrl);

        cut.Find("[data-testid='project-destination-test']").Click();

        cut.WaitForAssertion(() => Assert.Contains("Delivered just now",
            cut.Find("[data-testid='project-destination-row-0']").TextContent));
        Assert.Equal(2, calls);

        await cut.InvokeAsync(() => initial.SetResult(Array.Empty<UiDeliveryStatus>()));
        await Task.Delay(50);
        cut.Render();

        Assert.Contains("Delivered just now", cut.Find("[data-testid='project-destination-row-0']").TextContent);
    }

    [Fact]
    public void TeamsType_ShowsTheAnyoneTriggerHint()
    {
        var cut = RenderTab(new ProjectNotifications());
        OpenAddForm(cut);
        Assert.Equal("In Discord: Server settings → Integrations → Webhooks → New webhook → Copy webhook URL.",
            cut.Find("[data-testid='project-destination-hint']").TextContent);

        cut.Find("[data-testid='project-destination-type']").Change("teams");

        Assert.Equal(
            "Create a workflow from the template 'Send webhook alerts to a channel' with the trigger 'Anyone'. The workflow belongs to the person who created it: add a co-owner.",
            cut.Find("[data-testid='project-destination-hint']").TextContent);
    }

    [Fact]
    public void FormTypeEventsAndEnabled_PropagateOnSave_AndRenderInTheTable()
    {
        var cut = RenderTab(Notifications(Destination("team", id: Guid.NewGuid(), url: "****")));

        cut.Find("[data-testid='project-destination-row-0'] .btn-edit").Click();
        cut.Find("[data-testid='project-destination-type']").Change(NotificationTargets.Teams);
        cut.Find($"[data-testid='project-destination-event-{NotificationEventKinds.RunFailed}']").Change(false);
        cut.Find("[data-testid='project-destination-enabled']").Change(false);
        cut.Find("[data-testid='project-destination-save']").Click();

        var row = cut.Find("[data-testid='project-destination-row-0']");
        Assert.Contains("Teams", row.TextContent);
        Assert.DoesNotContain("Run failed", row.TextContent);
        Assert.Contains("✗", row.TextContent);

        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() => Assert.Single(_saves));
        var saved = Assert.Single(_saves[0].Destinations);
        Assert.Equal(NotificationTargets.Teams, saved.Type);
        Assert.DoesNotContain(NotificationEventKinds.RunFailed, saved.Events);
        Assert.Equal(
            NotificationEventKinds.ProjectEvents.Where(e => e != NotificationEventKinds.RunFailed),
            saved.Events);
        Assert.False(saved.Enabled);
    }

    [Fact]
    public void AnInvalidUrl_ShowsTheValidationText_AndKeepsTheFormOpen()
    {
        var cut = RenderTab(new ProjectNotifications());
        OpenAddForm(cut);
        FillDestination(cut, "team", "not-a-url");

        cut.Find("[data-testid='project-destination-save']").Click();

        var errors = cut.Find("[data-testid='project-destination-errors']");
        Assert.Contains("Destination 'team':", errors.TextContent);
        Assert.Contains("the URL is not a Discord webhook URL", errors.TextContent);
        Assert.NotNull(cut.Find("[data-testid='project-destination-form']"));
        Assert.Empty(cut.FindAll("[data-testid='project-destination-row-0']"));
    }

    [Fact]
    public async Task ANewParameterInstance_ReplacesTheWorkingList_ButARerenderDoesNot()
    {
        var notifications = new ProjectNotifications();
        var cut = RenderTab(notifications);
        OpenAddForm(cut);
        FillDestination(cut, "team", DiscordUrl);
        cut.Find("[data-testid='project-destination-save']").Click();
        Assert.Contains("team", cut.Find("[data-testid='project-destination-row-0']").TextContent);

        await SetTabParametersAsync(cut, notifications);
        Assert.Contains("team", cut.Find("[data-testid='project-destination-row-0']").TextContent);

        var replacement = Notifications(Destination("other", id: Guid.NewGuid()));
        await SetTabParametersAsync(cut, replacement);
        Assert.Single(cut.FindAll("[data-testid^='project-destination-row-']"));
        Assert.Contains("other", cut.Find("[data-testid='project-destination-row-0']").TextContent);
        Assert.DoesNotContain("team", cut.Find("[data-testid='project-destination-row-0']").TextContent);
    }

    [Fact]
    public void TemplateOverride_IsSaved_AndResetRemovesIt()
    {
        var cut = RenderTab(new ProjectNotifications());
        var kind = NotificationEventKinds.RunFailed;

        cut.Find($"[data-testid='template-customise-{kind}']").Click();
        cut.Find($"[data-testid='template-title-{kind}']").Input("Saved: {{issue.title}}");
        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() => Assert.Single(_saves));
        Assert.True(_saves[0].Templates.ContainsKey(kind));
        Assert.Equal("Saved: {{issue.title}}", _saves[0].Templates[kind].Title);

        cut.Find($"[data-testid='template-reset-{kind}']").Click();
        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() => Assert.Equal(2, _saves.Count));
        Assert.DoesNotContain(kind, _saves[1].Templates.Keys);
    }

    [Fact]
    public void SaveNotifications_WithTemplateErrors_DoesNotSave()
    {
        var bad = new NotificationTemplate("Title", "Body {{bogus.placeholder}}");
        var notifications = new ProjectNotifications
        {
            Templates = new Dictionary<string, NotificationTemplate> { [NotificationEventKinds.RunFailed] = bad },
        };
        var cut = RenderTab(notifications);

        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() =>
            Assert.Contains(_statuses, s => s.Message == "Fix the template errors before saving." && s.IsError));
        Assert.Empty(_saves);
    }

    [Fact]
    public void SaveNotifications_WithNoDestinationsOrTemplates_SendsEmptyNonNullCollections()
    {
        var cut = RenderTab(new ProjectNotifications());

        cut.Find("[data-testid='project-notifications-save']").Click();

        cut.WaitForAssertion(() => Assert.Single(_saves));
        var saved = _saves[0];
        Assert.NotNull(saved.Destinations);
        Assert.Empty(saved.Destinations);
        Assert.NotNull(saved.Templates);
        Assert.Empty(saved.Templates);
    }

    [Fact]
    public void AddButton_IsHiddenAtTheDestinationLimit()
    {
        var atLimit = Enumerable.Range(0, NotificationDestinationRules.MaxPerProject)
            .Select(i => Destination($"d{i}", id: Guid.NewGuid()))
            .ToList();
        var atLimitCut = RenderTab(Notifications(atLimit.ToArray()));
        Assert.Empty(atLimitCut.FindAll("[data-testid='project-destination-add']"));

        var belowLimitCut = RenderTab(Notifications(atLimit.Take(NotificationDestinationRules.MaxPerProject - 1).ToArray()));
        Assert.Single(belowLimitCut.FindAll("[data-testid='project-destination-add']"));
    }
}
