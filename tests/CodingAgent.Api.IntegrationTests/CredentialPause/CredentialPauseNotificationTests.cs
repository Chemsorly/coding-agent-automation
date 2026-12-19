using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Web.TestUtilities;
using Moq;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.CredentialPause;

/// <summary>
/// Spec 059 DD4: the credential pause store publishes one event per available→paused and paused→available transition.
/// </summary>
[Collection(CredentialPauseCollection.Name)]
public sealed class CredentialPauseNotificationTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 6, 26, 0, TimeSpan.Zero);

    private readonly AgentRoutingTestSupport.InMemoryFactory _db = new(Guid.NewGuid().ToString());
    private readonly AgentRoutingTestSupport.SemaphoreLockProvider _locks = new();
    private readonly SettableTime _time = new(Now);
    private readonly FakeNotificationPublisher _publisher = new();

    private CredentialPauseStore Store() =>
        new(_db, _locks, _time, Serilog.Core.Logger.None, _publisher);

    private static AgentCredentialPause Auto(DateTimeOffset? until, string detail = "monthly usage limit") => new(
        AgentCredentials.Kiro, CredentialPauseReasons.QuotaExhausted, CredentialPauseSources.Auto, Now, until, detail,
        WorkItemId: Guid.NewGuid(), RunId: "run-1");

    private static AgentCredentialPause Manual(DateTimeOffset? until = null) => new(
        AgentCredentials.Kiro, CredentialPauseReasons.Manual, CredentialPauseSources.Manual, Now, until, "note", PausedBy: "alice");

    [Fact]
    public async Task Pause_FromAvailable_PublishesOneCredentialPaused()
    {
        var stored = await Store().PauseAsync(Auto(Now.AddDays(3)), CancellationToken.None);

        stored.Should().NotBeNull();
        var notification = _publisher.Events.Should().ContainSingle().Subject;
        notification.Kind.Should().Be(NotificationEventKinds.CredentialPaused);
        notification.ProjectId.Should().BeNull();
        notification.Credential.Should().Be("kiro");
        notification.OccurredAt.Should().Be(Now);
    }

    [Fact]
    public async Task Pause_AutoOverManual_PublishesNothingMore()
    {
        var store = Store();
        await store.PauseAsync(Manual(), CancellationToken.None);

        (await store.PauseAsync(Auto(Now.AddDays(1)), CancellationToken.None)).Should().BeNull();

        _publisher.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task Pause_ManualOverAuto_PublishesNothingMore()
    {
        var store = Store();
        await store.PauseAsync(Auto(Now.AddDays(1)), CancellationToken.None);

        await store.PauseAsync(Manual(), CancellationToken.None);

        _publisher.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task Pause_ExtendingAnAutoPause_PublishesNothingMore()
    {
        var store = Store();
        await store.PauseAsync(Auto(Now.AddDays(5)), CancellationToken.None);

        await store.PauseAsync(Auto(Now.AddDays(9)), CancellationToken.None);

        _publisher.Events.Should().ContainSingle();
    }

    [Fact]
    public async Task Resume_PublishesOneCredentialResumed_WithSourceManual()
    {
        var store = Store();
        await store.PauseAsync(Manual(), CancellationToken.None);

        (await store.ResumeAsync(AgentCredentials.Kiro, "bob", CancellationToken.None)).Should().BeTrue();
        (await store.ResumeAsync(AgentCredentials.Kiro, "bob", CancellationToken.None)).Should().BeFalse();

        var resumed = _publisher.Events.Where(e => e.Kind == NotificationEventKinds.CredentialResumed).ToList();
        resumed.Should().ContainSingle();
        resumed[0].Values["source"].Should().Be("manual");
    }

    [Fact]
    public async Task ExpiredPause_ReadTwice_PublishesOneCredentialResumed_WithSourceReset()
    {
        var store = Store();
        await store.PauseAsync(Auto(Now.AddMinutes(10)), CancellationToken.None);
        _time.Now = Now.AddMinutes(11);

        await store.LoadAsync(AgentCredentials.Kiro, CancellationToken.None);
        await store.LoadAllAsync(CancellationToken.None);
        await store.LoadAsync(AgentCredentials.Kiro, CancellationToken.None);

        var resumed = _publisher.Events.Where(e => e.Kind == NotificationEventKinds.CredentialResumed).ToList();
        resumed.Should().ContainSingle();
        resumed[0].Values["source"].Should().Be("reset");
        resumed[0].OccurredAt.Should().Be(Now.AddMinutes(11));
    }

    [Fact]
    public async Task Expire_BeforeTheEndTime_PublishesNoResume()
    {
        var store = Store();
        await store.PauseAsync(Auto(Now.AddMinutes(10)), CancellationToken.None);

        (await store.ExpireAsync(AgentCredentials.Kiro, CancellationToken.None)).Should().BeFalse();

        _publisher.Events.Where(e => e.Kind == NotificationEventKinds.CredentialResumed).Should().BeEmpty();
    }

    [Fact]
    public async Task TwoConcurrentResumes_PublishOneEvent()
    {
        var first = Store();
        var second = Store();
        await first.PauseAsync(Manual(), CancellationToken.None);

        await Task.WhenAll(
            first.ResumeAsync(AgentCredentials.Kiro, "a", CancellationToken.None),
            second.ResumeAsync(AgentCredentials.Kiro, "b", CancellationToken.None));

        _publisher.Events.Where(e => e.Kind == NotificationEventKinds.CredentialResumed).Should().ContainSingle();
    }

    [Fact]
    public async Task ThresholdChange_EndsTheUsagePause_PublishesOneCredentialResumed_WithSourceManual()
    {
        var store = Store();
        const string subscription = AgentCredentials.ClaudeSubscription;
        await store.PauseAsync(
            new AgentCredentialPause(subscription, CredentialPauseReasons.UsageThreshold, CredentialPauseSources.Auto,
                Now, Now.AddHours(2), "5-hour window at 80 %"),
            CancellationToken.None);

        await new CredentialUsageMonitor(
            _db, new CredentialUsageStore(_db, _locks, _time), Store(), _time, Serilog.Core.Logger.None)
            .ReevaluateAsync("adrian", CancellationToken.None);

        (await store.LoadAsync(subscription, CancellationToken.None)).Should().BeNull();
        var resumed = _publisher.Events.Where(e => e.Kind == NotificationEventKinds.CredentialResumed).ToList();
        resumed.Should().ContainSingle();
        resumed[0].Values["source"].Should().Be("manual");
    }

    [Fact]
    public async Task Pause_WhenPublisherThrows_IsStillStored()
    {
        var throwing = new Mock<INotificationPublisher>();
        throwing.Setup(p => p.Publish(It.IsAny<NotificationEvent>()))
            .Throws(new InvalidOperationException("boom"));
        var store = new CredentialPauseStore(
            _db, _locks, _time, Serilog.Core.Logger.None, throwing.Object);

        var stored = await store.PauseAsync(Manual(), CancellationToken.None);

        stored.Should().NotBeNull();
        throwing.Verify(p => p.Publish(It.IsAny<NotificationEvent>()), Times.Once);
        (await store.LoadAsync(AgentCredentials.Kiro, CancellationToken.None)).Should().Be(stored);
    }
}
