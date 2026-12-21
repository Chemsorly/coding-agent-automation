using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Contracts.Ui;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Spec 059 req 7.1–7.4: Settings → System → Notifications.</summary>
public class NotificationsSectionComponentTests : BunitContext
{
    private static readonly DateTimeOffset Now = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
    private static readonly FakeTimeProvider Time = new(Now);

    private readonly Mock<IUiNotificationClient> _client = new();
    private readonly List<(string Message, bool IsError)> _statuses = [];
    private UiNotificationSettings _settings = Settings();

    public NotificationsSectionComponentTests()
    {
        Services.AddSingleton(_client.Object);
        Services.AddSingleton<TimeProvider>(Time);
        _client.Setup(c => c.GetSettingsAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() => _settings);
    }

    private static UiNotificationSettings Settings(
        string? publicUrl = "https://caa.example.test",
        IReadOnlyList<UiGlobalDestination>? destinations = null,
        IReadOnlyDictionary<string, NotificationTemplate>? templates = null) =>
        new(publicUrl, destinations ?? [Valid("ops")], templates ?? new Dictionary<string, NotificationTemplate>());

    private static UiGlobalDestination Valid(string name, UiDeliveryStatus? last = null, params string[] events) =>
        new(name, NotificationTargets.Discord, "discord.com", events.Length == 0 ? ["run.failed"] : events, true, last);

    private static UiGlobalDestination Invalid(string name, params string[] events) =>
        new(name, NotificationTargets.Teams, "", events.Length == 0 ? ["credential.paused"] : events, false, null);

    private static UiDeliveryStatus Delivered(int minutesAgo = 12) =>
        new(null, "ops", Now.AddMinutes(-minutesAgo), NotificationOutcomes.Delivered, 200, null, Now.AddMinutes(-minutesAgo));

    private IRenderedComponent<NotificationsSection> RenderSection() =>
        Render<NotificationsSection>(p => p.Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, s => _statuses.Add(s))));

    [Fact]
    public void PublicUrlLine_IsAFormHint()
    {
        var cut = RenderSection();

        cut.Find("[data-testid='notifications-public-url']").ClassList.Should().Contain("form-hint");
    }

    [Fact]
    public void PublicUrl_On_And_Off()
    {
        var on = RenderSection();
        on.Find("[data-testid='notifications-public-url']").TextContent.Should()
            .Be("Links to runs: on (https://caa.example.test)");

        _settings = Settings(publicUrl: null);
        var off = RenderSection();
        off.Find("[data-testid='notifications-public-url']").TextContent.Should()
            .Be("Links to runs: off. Set web.publicUrl in the Helm values to add \"Open run\" and \"Open triage\" links.");
    }

    [Fact]
    public void ListsTheDestinations_WithHostEventsLastDeliveryAndInvalidUrl()
    {
        _settings = Settings(destinations:
        [
            Valid("ops", Delivered()),
            Invalid("old-teams"),
        ]);

        var cut = RenderSection();

        var ops = cut.Find("[data-testid='destination-row-ops']");
        ops.QuerySelectorAll("td").Select(td => td.TextContent.Trim()).Should().Equal(
            "ops", "Discord", "discord.com", "Run failed", "Delivered 12 min ago", "Send test");
        ops.QuerySelector("[data-testid='destination-test-ops']")!.TextContent.Should().Be("Send test");

        var oldTeams = cut.Find("[data-testid='destination-row-old-teams']");
        oldTeams.QuerySelector("[data-testid='destination-invalid-old-teams']")!.TextContent.Should().Be("invalid URL");
        oldTeams.QuerySelector("[data-testid='destination-test-old-teams']").Should().BeNull();
        oldTeams.TextContent.Should().Contain("Teams").And.Contain("Credential paused");
    }

    [Fact]
    public void ListsEvents_AllEventsAndMultipleDisplayNames()
    {
        _settings = Settings(destinations:
        [
            new UiGlobalDestination("all", NotificationTargets.Discord, "discord.com", [], true, null),
            Valid("multi", null, NotificationEventKinds.RunFailed, NotificationEventKinds.RunPrReady, NotificationEventKinds.CredentialPaused),
        ]);

        var cut = RenderSection();

        cut.Find("[data-testid='destination-row-all']").QuerySelectorAll("td")[3].TextContent.Trim().Should()
            .Be("All events");
        cut.Find("[data-testid='destination-row-multi']").QuerySelectorAll("td")[3].TextContent.Trim().Should()
            .Be("Run failed, PR ready for review, Credential paused");
    }

    [Fact]
    public void NoDestinations_ShowsTheHelmHint()
    {
        _settings = Settings(destinations: []);

        var cut = RenderSection();

        cut.Find("[data-testid='notifications-no-destinations']").TextContent.Should()
            .Be("No global destinations. Add them in the Helm values under notifications.destinations.");
        cut.FindAll("[data-testid^='destination-row-']").Should().BeEmpty();
    }

    [Fact]
    public async Task SendTest_CallsTheClient_ShowsTheResult_AndReloads()
    {
        _settings = Settings(destinations: [Valid("ops")]);
        var calls = 0;
        _client.Setup(c => c.SendGlobalTestAsync("ops", It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                calls++;
                _settings = Settings(destinations: [Valid("ops", Delivered(), "run.failed")]);
            })
            .ReturnsAsync(new UiNotificationTestResult(true, 200, "Test notification delivered."));

        var cut = RenderSection();
        cut.Find("[data-testid='destination-test-ops']").Click();

        _client.Verify(c => c.SendGlobalTestAsync("ops", It.IsAny<CancellationToken>()), Times.Once);
        _statuses.Should().ContainSingle(s => s.Message == "Test notification delivered." && !s.IsError);
        cut.WaitForAssertion(() => _client.Verify(c => c.GetSettingsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2)), TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => cut.Find("[data-testid='destination-row-ops']").TextContent.Should().Contain("Delivered 12 min ago"),
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendTest_WithAFailureResult_ReportsTheError_AndReloads()
    {
        _settings = Settings(destinations: [Valid("ops")]);
        _client.Setup(c => c.SendGlobalTestAsync("ops", It.IsAny<CancellationToken>()))
            .Callback(() => _settings = Settings(destinations:
            [
                Valid("ops", new UiDeliveryStatus(null, "ops", Now, NotificationOutcomes.Rejected, 404, "webhook deleted", null)),
            ]))
            .ReturnsAsync(new UiNotificationTestResult(false, 404, "Not delivered: rejected 404 (webhook deleted)"));

        var cut = RenderSection();
        cut.Find("[data-testid='destination-test-ops']").Click();

        cut.WaitForAssertion(() => _statuses.Should().ContainSingle(s =>
            s.Message == "Not delivered: rejected 404 (webhook deleted)" && s.IsError), TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => _client.Verify(c => c.GetSettingsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2)),
            TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => cut.Find("[data-testid='destination-row-ops']").TextContent.Should()
            .Contain("Rejected just now: 404 (webhook deleted)"), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendTest_PreservesUnsavedTemplateEdits_WhenReloading()
    {
        _settings = Settings(destinations: [Valid("ops")]);
        _client.Setup(c => c.SendGlobalTestAsync("ops", It.IsAny<CancellationToken>()))
            .Callback(() => _settings = Settings(destinations: [Valid("ops", Delivered())]))
            .ReturnsAsync(new UiNotificationTestResult(true, 200, "Test notification delivered."));

        var cut = RenderSection();
        cut.Find("[data-testid='template-customise-run.failed']").Click();
        cut.Find("[data-testid='template-title-run.failed']").Input("Unsaved: {{issue.title}}");

        cut.Find("[data-testid='destination-test-ops']").Click();

        cut.WaitForAssertion(() => _client.Verify(c => c.GetSettingsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2)), TimeSpan.FromSeconds(5));
        cut.WaitForAssertion(() => cut.Find("[data-testid='template-title-run.failed']").GetAttribute("value").Should().Be("Unsaved: {{issue.title}}"),
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendTest_DisablesTheButtonWhileTheRequestRuns()
    {
        var pending = new TaskCompletionSource<UiNotificationTestResult>();
        _client.Setup(c => c.SendGlobalTestAsync("ops", It.IsAny<CancellationToken>())).Returns(pending.Task);
        var cut = RenderSection();

        cut.Find("[data-testid='destination-test-ops']").Click();
        cut.Find("[data-testid='destination-test-ops']").HasAttribute("disabled").Should().BeTrue();

        pending.SetResult(new UiNotificationTestResult(true, 200, "Test notification delivered."));
        cut.WaitForAssertion(() => cut.Find("[data-testid='destination-test-ops']").HasAttribute("disabled").Should().BeFalse(),
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendTest_WhenTheClientThrows_ReportsTheError()
    {
        _client.Setup(c => c.SendGlobalTestAsync("ops", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("gone"));
        var cut = RenderSection();

        cut.Find("[data-testid='destination-test-ops']").Click();

        cut.WaitForAssertion(() => _statuses.Should().Contain(("Failed to send test: gone", true)), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task SendTest_WhenTheRequestTimesOut_ReportsTheError()
    {
        _client.Setup(c => c.SendGlobalTestAsync("ops", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request timed out."));
        var cut = RenderSection();

        cut.Find("[data-testid='destination-test-ops']").Click();

        cut.WaitForAssertion(() => _statuses.Should().Contain(("Failed to send test: The request timed out.", true)),
            TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void SaveTemplates_SendsTheOverrides()
    {
        var template = new NotificationTemplate("Saved: {{issue.title}}", "Body {{issue.id}}");
        _settings = Settings(templates: new Dictionary<string, NotificationTemplate> { [NotificationEventKinds.RunFailed] = template });
        Dictionary<string, NotificationTemplate>? saved = null;
        _client.Setup(c => c.SaveTemplatesAsync(It.IsAny<Dictionary<string, NotificationTemplate>>(), It.IsAny<CancellationToken>()))
            .Callback<Dictionary<string, NotificationTemplate>, CancellationToken>((templates, _) => saved = templates)
            .Returns(Task.CompletedTask);
        var cut = RenderSection();

        cut.Find("[data-testid='notifications-save-templates']").Click();

        saved.Should().NotBeNull();
        saved.Should().ContainKey(NotificationEventKinds.RunFailed);
        saved![NotificationEventKinds.RunFailed].Should().Be(template);
        _statuses.Should().ContainSingle(s => s.Message == "Notification templates saved." && !s.IsError);
    }

    [Fact]
    public void SaveTemplates_WithAnError_DoesNotCallTheApi()
    {
        _settings = Settings(templates: new Dictionary<string, NotificationTemplate>
        {
            [NotificationEventKinds.RunFailed] = new("Title", "Body {{bogus.placeholder}}"),
        });
        var cut = RenderSection();

        cut.Find("[data-testid='notifications-save-templates']").Click();

        _client.Verify(c => c.SaveTemplatesAsync(It.IsAny<Dictionary<string, NotificationTemplate>>(), It.IsAny<CancellationToken>()), Times.Never);
        _statuses.Should().ContainSingle(s => s.Message == "Fix the template errors before saving." && s.IsError);
    }

    [Fact]
    public void SaveTemplates_WhenTheClientThrows_ReportsTheError()
    {
        _client.Setup(c => c.SaveTemplatesAsync(It.IsAny<Dictionary<string, NotificationTemplate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("refused"));
        var cut = RenderSection();

        cut.Find("[data-testid='notifications-save-templates']").Click();

        _statuses.Should().ContainSingle(s => s.Message == "Failed to save: refused" && s.IsError);
    }

    [Fact]
    public void SaveTemplates_WhenTheRequestTimesOut_ReportsTheError()
    {
        _client.Setup(c => c.SaveTemplatesAsync(It.IsAny<Dictionary<string, NotificationTemplate>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request timed out."));
        var cut = RenderSection();

        cut.Find("[data-testid='notifications-save-templates']").Click();

        _statuses.Should().ContainSingle(s => s.Message == "Failed to save: The request timed out." && s.IsError);
    }

    [Fact]
    public void LoadFailure_ShowsTheErrorAndNoContent()
    {
        _client.Setup(c => c.GetSettingsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new HttpRequestException("down"));

        var cut = RenderSection();

        cut.Find("[data-testid='notifications-load-error']").TextContent.Should()
            .Be("Could not load the notification settings: down");
        cut.FindAll("[data-testid='notifications-public-url']").Should().BeEmpty();
    }

    [Fact]
    public void LoadTimeout_ShowsTheErrorAndNoContent()
    {
        _client.Setup(c => c.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException("The request timed out."));

        var cut = RenderSection();

        cut.Find("[data-testid='notifications-load-error']").TextContent.Should()
            .Be("Could not load the notification settings: The request timed out.");
        cut.FindAll("[data-testid='notifications-public-url']").Should().BeEmpty();
    }

    [Fact]
    public void LeavingTheSection_CancelsTheInFlightRequest()
    {
        CancellationToken token = default;
        var pending = new TaskCompletionSource<UiNotificationSettings>();
        _client.Setup(c => c.GetSettingsAsync(It.IsAny<CancellationToken>()))
            .Callback<CancellationToken>(ct => token = ct)
            .Returns(pending.Task);

        var cut = RenderSection();
        cut.Instance.Dispose();

        token.IsCancellationRequested.Should().BeTrue();
        pending.TrySetCanceled(token);
    }
}
