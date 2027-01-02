using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.Dispatch;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Web.TestUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Serilog.Events;
using Xunit;

namespace CodingAgent.Api.IntegrationTests.CredentialPause;

/// <summary>
/// Spec 056 DD11, req 6.2–6.7 (task 6.5): a run whose credential could not be used ends once, pauses its credential
/// once and its work is queued again as a new Pending item — whichever completion path arrives first.
/// </summary>
[Collection(CredentialPauseCollection.Name)]
public sealed class ProviderFailureHandlerTests
{
    private const string Job = "agent-job-1";
    private static readonly DateTimeOffset Now = new(2026, 11, 2, 6, 26, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Enqueued = new(2026, 11, 1, 20, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Resets = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly AgentRoutingTestSupport.InMemoryFactory _db = new(Guid.NewGuid().ToString());
    private readonly SettableTime _time = new(Now);
    private readonly Mock<IRunLifecycleManager> _lifecycle = new();
    private readonly Mock<IAgentProfileStore> _profiles = new();
    private readonly CredentialPauseStore _pauses;
    private readonly WorkItemTransitionService _transitions;

    public ProviderFailureHandlerTests()
    {
        _pauses = new CredentialPauseStore(_db, new AgentRoutingTestSupport.SemaphoreLockProvider(), _time, Serilog.Core.Logger.None);
        _transitions = new WorkItemTransitionService(_db, NullLogger<WorkItemTransitionService>.Instance);
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([AgentRoutingTestData.Profile()]);
    }

    private ProviderFailureHandler Handler(
        Serilog.ILogger? logger = null, CredentialPauseStore? pauses = null, ConnectionLock? storeLock = null) =>
        new(_db, _transitions, pauses ?? _pauses, _lifecycle.Object,
            new WorkItemStore(_db, Mock.Of<IOrchestratorRunService>(), Connections.JobConnectionCheckTests.AllowsAll(),
                storeLock ?? Connections.JobConnectionCheckTests.FreeLock()),
            _profiles.Object, _time, logger ?? Serilog.Core.Logger.None);

    /// <summary>A lock provider that answers every acquire with <paramref name="acquire"/>.</summary>
    private static Mock<IDistributedLockProvider> Locks(Func<string, CancellationToken, Task<IAsyncDisposable>> acquire)
    {
        var locks = new Mock<IDistributedLockProvider>();
        locks.Setup(l => l.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(acquire);
        return locks;
    }

    private CredentialPauseStore PauseStore(Mock<IDistributedLockProvider> locks) =>
        new(_db, locks.Object, _time, Serilog.Core.Logger.None);

    private WorkItemStatusTransitionService StatusService(IProviderFailureHandler? handler) =>
        new(_transitions, _lifecycle.Object, NullLogger<WorkItemStatusTransitionService>.Instance, _db, handler);

    private static AgentProviderFailure Quota(string detail = "monthly usage limit reached") =>
        AgentProviderFailure.Create(AgentProviderFailure.QuotaExhausted, Resets, detail);

    private static string FailedPayload(AgentProviderFailure? failure) =>
        JsonSerializer.Serialize(new JobCompletionPayload
        {
            FinalStep = PipelineStep.Failed,
            CompletedAt = Now,
            FailureReason = "kiro-cli exited with code 1",
            ProviderFailure = failure,
        }, PipelineJsonOptions.Default);

    private Task<WorkItemEntity> SeedRunningAsync(
        WorkItemTaskType taskType = WorkItemTaskType.Implementation, Action<WorkItemEntity>? configure = null) =>
        WorkItemTestData.SeedRoutedPendingAsync(_db, e =>
        {
            e.Status = WorkItemStatus.Running;
            e.K8sJobName = Job;
            e.AssignedAgentId = Job;
            e.Credential = AgentCredentials.Kiro;
            e.AgentSelector = AgentRoutingTestData.DefaultJobTemplate;
            e.RetryCount = 2;
            e.PriorityWeight = 7;
            e.OriginalEnqueuedAt = Enqueued;
            configure?.Invoke(e);
        }, taskType: taskType);

    private static void PinRoute(WorkItemEntity entity, AgentRouteSnapshot route, string profileId)
    {
        var changed = JsonSerializer.Deserialize<JobDistributionRequest>(entity.Payload!, PipelineJsonOptions.Lenient)! with
        {
            Route = route,
            ResolvedProfileId = profileId,
        };
        entity.Payload = JsonSerializer.Serialize(changed, PipelineJsonOptions.Default);
    }

    private async Task<WorkItemEntity> SeedOpencodeRunningAsync()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([AgentRoutingTestData.Profile("profile-oc", "opencode")]);
        var route = new AgentRouteSnapshot(
            "profile-oc", "OpenCode", "opencode", "commandcode/deepseek/deepseek-v4.1-flash", "auto",
            AgentRouteSource.GlobalDefault, "inferx/deepseek-v4.1");
        return await SeedRunningAsync(configure: e =>
        {
            e.Credential = "opencode:commandcode";
            PinRoute(e, route, "profile-oc");
        });
    }

    private async Task<List<WorkItemEntity>> AllAsync()
    {
        await using var db = _db.CreateDbContext();
        return await db.WorkItems.AsNoTracking().ToListAsync();
    }

    [Fact]
    public async Task WhenTheRunningAgentReports_ShouldEndTheItem_PauseOnce_AndQueueTheWorkAgain()
    {
        var item = await SeedRunningAsync();

        var handled = await Handler().HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        var items = await AllAsync();
        items.Should().HaveCount(2);
        var old = items.Single(w => w.Id == item.Id);
        old.Status.Should().Be(WorkItemStatus.Failed);
        old.FailureReason.Should().Be(FailureReason.ProviderUnavailable);
        old.ErrorMessage.Should().StartWith("Requeued: Kiro paused — monthly usage limit reached");

        var requeued = items.Single(w => w.Id != item.Id);
        requeued.Status.Should().Be(WorkItemStatus.Pending);
        requeued.RetryCount.Should().Be(2);
        requeued.PriorityWeight.Should().Be(7);
        requeued.OriginalEnqueuedAt.Should().Be(Enqueued);
        requeued.IssueIdentifier.Should().Be(item.IssueIdentifier);
        requeued.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        requeued.HoldText.Should().StartWith("Kiro paused — quota used up");
        requeued.Credential.Should().Be(AgentCredentials.Kiro);

        var pause = await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None);
        pause.Should().NotBeNull();
        pause!.Source.Should().Be(CredentialPauseSources.Auto);
        pause.Reason.Should().Be(CredentialPauseReasons.QuotaExhausted);
        pause.Until.Should().Be(Resets);
        pause.WorkItemId.Should().Be(item.Id);

        _lifecycle.Verify(l => l.RequeueRunAsync(new RunId(item.Id.ToString()), It.IsAny<string>(),
            It.Is<RequeueTarget>(t => t.RunType == PipelineRunType.Implementation && t.AgentId == Job),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenHttpThenHubReportTheSameRun_ShouldRequeueExactlyOnce()
    {
        var item = await SeedRunningAsync();
        var handler = Handler();

        // The agent is still Busy and both paths race: the second sees the item Failed and stops.
        var first = await handler.HandleAsync(item.Id, Job, Quota(), CancellationToken.None);
        var second = await handler.HandleAsync(item.Id, Job, Quota("second report"), CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeFalse();
        (await AllAsync()).Should().HaveCount(2);
        (await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None))!.Detail
            .Should().Be("monthly usage limit reached");
        _lifecycle.Verify(l => l.RequeueRunAsync(It.IsAny<RunId>(), It.IsAny<string>(), It.IsAny<RequeueTarget>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // Review of spec 056: once the item is Failed every other path loses the swap, so a failing pause write must not
    // lose the requeue.
    [Fact]
    public async Task WhenThePauseWriteFails_TheWorkIsStillQueuedAgain_AndTheRunEnded()
    {
        var item = await SeedRunningAsync();
        var lockFails = new Mock<CodingAgent.Infrastructure.Locking.IDistributedLockProvider>();
        lockFails.Setup(l => l.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("advisory lock timed out"));
        var failingPauses = new CredentialPauseStore(_db, lockFails.Object, _time, Serilog.Core.Logger.None);
        var handler = new ProviderFailureHandler(_db, _transitions, failingPauses, _lifecycle.Object,
            new WorkItemStore(_db, Mock.Of<IOrchestratorRunService>(), Connections.JobConnectionCheckTests.AllowsAll(), Connections.JobConnectionCheckTests.FreeLock()), _profiles.Object, _time, Serilog.Core.Logger.None);

        var handled = await handler.HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        var requeued = (await AllAsync()).Single(w => w.Id != item.Id);
        requeued.Status.Should().Be(WorkItemStatus.Pending);
        requeued.HoldReason.Should().Be(HoldReasons.CredentialPaused, "the intended pause still names why it waits");
        _lifecycle.Verify(l => l.RequeueRunAsync(It.IsAny<RunId>(), It.IsAny<string>(), It.IsAny<RequeueTarget>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // #5168: a dependency's own timeout can surface as a cancellation. After the swap it is a failure like any other.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenEndingTheRunFails_TheWorkIsStillQueuedAgain(bool asCancellation)
    {
        var item = await SeedRunningAsync();
        Exception failure = asCancellation
            ? new TaskCanceledException("label service timed out")
            : new InvalidOperationException("label service down");
        _lifecycle.Setup(l => l.RequeueRunAsync(It.IsAny<RunId>(), It.IsAny<string>(), It.IsAny<RequeueTarget>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var events = new List<LogEvent>();

        var handled = await Handler(AgentRoutingTestSupport.Logger(events)).HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        (await AllAsync()).Should().ContainSingle(w => w.Id != item.Id && w.Status == WorkItemStatus.Pending);
        events.Should().Contain(e => e.Level == LogEventLevel.Error
            && e.RenderMessage().Contains("Ending the run of work item", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WhenAnotherAgentReports_ShouldDoNothing()
    {
        var item = await SeedRunningAsync();

        var handled = await Handler().HandleAsync(item.Id, "someone-else", Quota(), CancellationToken.None);

        handled.Should().BeFalse();
        (await AllAsync()).Single().Status.Should().Be(WorkItemStatus.Running);
        (await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None)).Should().BeNull();
        _lifecycle.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WhenAManualPauseExists_TheAutoPauseShouldKeepIt()
    {
        var manual = new AgentCredentialPause(AgentCredentials.Kiro, CredentialPauseReasons.Manual,
            CredentialPauseSources.Manual, Now.AddHours(-1), null, "maintenance", PausedBy: "adrian");
        await _pauses.PauseAsync(manual, CancellationToken.None);
        var item = await SeedRunningAsync();

        await Handler().HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        var stored = await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None);
        stored!.Source.Should().Be(CredentialPauseSources.Manual);
        stored.Detail.Should().Be("maintenance");
    }

    [Fact]
    public async Task WhenAuthFails_ShouldPauseWithTheAuthReason_UntilResumed()
    {
        var item = await SeedRunningAsync();

        await Handler().HandleAsync(item.Id, Job,
            AgentProviderFailure.Create(AgentProviderFailure.AuthFailed, null, "401 invalid api key"), CancellationToken.None);

        var stored = await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None);
        stored!.Reason.Should().Be(CredentialPauseReasons.AuthFailed);
        stored.Until.Should().BeNull();
    }

    [Fact]
    public async Task WhenTheJobControllerReportsSucceededLate_ShouldBeRejected()
    {
        var item = await SeedRunningAsync();
        await Handler().HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        var outcome = await StatusService(Handler()).TransitionAsync(
            item.Id, new WorkItemStatusRequest { Status = WorkItemStatus.Succeeded }, CancellationToken.None);

        outcome.Should().NotBe(StatusTransitionOutcome.Transitioned);
        (await AllAsync()).Single(w => w.Id == item.Id).Status.Should().Be(WorkItemStatus.Failed);
    }

    // ── HTTP path (WorkItemStatusTransitionService) ──────────────────────────────

    [Fact]
    public async Task HttpPath_WhenTheAgentReportsAProviderFailure_ShouldAnswerTransitioned_AndRequeue()
    {
        var item = await SeedRunningAsync();

        var outcome = await StatusService(Handler()).TransitionAsync(item.Id,
            new WorkItemStatusRequest { Status = WorkItemStatus.Failed, Result = FailedPayload(Quota()) },
            CancellationToken.None, agentCaller: Job);

        outcome.Should().Be(StatusTransitionOutcome.Transitioned);
        (await AllAsync()).Should().HaveCount(2);
        _lifecycle.Verify(l => l.FailRunAsync(It.IsAny<RunId>(), It.IsAny<string>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task HttpPath_WhenTheRaceIsLost_ShouldAnswerAlreadyAtTarget_AndNotFallThrough()
    {
        var item = await SeedRunningAsync();
        await Handler().HandleAsync(item.Id, Job, Quota(), CancellationToken.None);
        _lifecycle.Invocations.Clear();

        var outcome = await StatusService(Handler()).TransitionAsync(item.Id,
            new WorkItemStatusRequest { Status = WorkItemStatus.Failed, Result = FailedPayload(Quota()) },
            CancellationToken.None, agentCaller: Job);

        outcome.Should().Be(StatusTransitionOutcome.AlreadyAtTarget);
        _lifecycle.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task HttpPath_WhenTheOperatorKeyReportsAProviderFailure_ShouldBeAPlainFailed_WithoutPause()
    {
        var item = await SeedRunningAsync();
        var handler = new Mock<IProviderFailureHandler>(MockBehavior.Strict);

        await StatusService(handler.Object).TransitionAsync(item.Id,
            new WorkItemStatusRequest { Status = WorkItemStatus.Failed, Result = FailedPayload(Quota()) },
            CancellationToken.None, agentCaller: null);

        var items = await AllAsync();
        items.Should().ContainSingle();
        items[0].Status.Should().Be(WorkItemStatus.Failed);
        items[0].FailureReason.Should().NotBe(FailureReason.ProviderUnavailable);
        (await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None)).Should().BeNull();
    }

    [Fact]
    public async Task HttpPath_WhenThePayloadHasNoProviderFailure_ShouldFailAsToday()
    {
        var item = await SeedRunningAsync();
        var handler = new Mock<IProviderFailureHandler>(MockBehavior.Strict);
        // An agent built before spec 056: the field is absent from the JSON.
        const string oldPayload = """{"finalStep":"Failed","failureReason":"kiro-cli exited with code 1","completedAt":"2026-11-02T06:26:00Z"}""";

        await StatusService(handler.Object).TransitionAsync(item.Id,
            new WorkItemStatusRequest { Status = WorkItemStatus.Failed, Result = oldPayload },
            CancellationToken.None, agentCaller: Job);

        var items = await AllAsync();
        items.Should().ContainSingle();
        items[0].Status.Should().Be(WorkItemStatus.Failed);
    }

    // ── Spec 061 req 2.4 and S10 ─────────────────────────────────────────────────

    [Fact]
    public async Task ALightCallFailure_PausesTheLightModelsBackend_Spec061Req2_4()
    {
        var item = await SeedOpencodeRunningAsync();
        var events = new List<LogEvent>();

        var handled = await Handler(AgentRoutingTestSupport.Logger(events)).HandleAsync(
            item.Id, Job, Quota() with { Model = "inferx/deepseek-v4.1" }, CancellationToken.None);

        handled.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:inferx", CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().BeNull();
        var items = await AllAsync();
        var old = items.Single(w => w.Id == item.Id);
        old.ErrorMessage.Should().StartWith("Requeued: OpenCode · inferx paused — ");
        var requeued = items.Single(w => w.Id != item.Id);
        requeued.Credential.Should().Be("opencode:commandcode");
        requeued.HoldReason.Should().BeNull();
        events.Should().Contain(e => e.Level == LogEventLevel.Information
            && e.RenderMessage().Contains("Requeued work item", StringComparison.Ordinal)
            && e.RenderMessage().Contains("opencode:inferx", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("sonnet")]
    [InlineData("haiku")]
    public async Task AClaudeProfileMovedToTheApiKeyDuringTheRun_PausesTheCredentialTheRunUsed(string model)
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([AgentRoutingTestData.Profile("profile-claude", "claude",
                settings: new Dictionary<string, string> { [ProviderSettingKeys.AuthMode] = ClaudeCodeAuthModes.ApiKey })]);
        var route = new AgentRouteSnapshot(
            "profile-claude", "Claude", JobTemplateProviderType.Claude, "sonnet", "auto",
            AgentRouteSource.GlobalDefault, "haiku");
        var item = await SeedRunningAsync(configure: e =>
        {
            e.Credential = AgentCredentials.ClaudeSubscription;
            PinRoute(e, route, "profile-claude");
        });

        var handled = await Handler().HandleAsync(
            item.Id, Job, Quota() with { Model = model }, CancellationToken.None);

        handled.Should().BeTrue();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeSubscription, CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync(AgentCredentials.ClaudeApiKey, CancellationToken.None)).Should().BeNull();
        var items = await AllAsync();
        var old = items.Single(w => w.Id == item.Id);
        old.ErrorMessage.Should().StartWith("Requeued: Claude subscription paused — ");
        var requeued = items.Single(w => w.Id != item.Id);
        requeued.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        requeued.Credential.Should().Be(AgentCredentials.ClaudeSubscription);
    }

    [Fact]
    public async Task AFailureNamingAModelTheRouteDoesNotUse_PausesTheItemsCredential_Spec061Req2_4()
    {
        var item = await SeedOpencodeRunningAsync();

        var handled = await Handler().HandleAsync(
            item.Id, Job, Quota() with { Model = "madeup/some-model" }, CancellationToken.None);

        handled.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:madeup", CancellationToken.None)).Should().BeNull();
        (await _pauses.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().NotBeNull();
        var old = (await AllAsync()).Single(w => w.Id == item.Id);
        old.ErrorMessage.Should().StartWith("Requeued: OpenCode · commandcode paused — ");
    }

    [Fact]
    public async Task AFailureWhoseProfilesCannotBeRead_PausesTheItemsCredential_Spec061Req2_4()
    {
        var route = new AgentRouteSnapshot(
            "profile-oc", "OpenCode", "opencode", "commandcode/deepseek/deepseek-v4.1-flash", "auto",
            AgentRouteSource.GlobalDefault, "inferx/deepseek-v4.1");
        var item = await SeedRunningAsync(configure: e =>
        {
            e.Credential = "opencode:commandcode";
            PinRoute(e, route, "profile-oc");
        });
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("profile store down"));
        var events = new List<LogEvent>();

        var handled = await Handler(AgentRoutingTestSupport.Logger(events)).HandleAsync(
            item.Id, Job, Quota() with { Model = "inferx/deepseek-v4.1" }, CancellationToken.None);

        handled.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync("opencode:inferx", CancellationToken.None)).Should().BeNull();
        var old = (await AllAsync()).Single(w => w.Id == item.Id);
        old.ErrorMessage.Should().StartWith("Requeued: OpenCode · commandcode paused — ");
        events.Should().Contain(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("the failed call's credential cannot be derived", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureOnARouteWhoseProfileIsGone_PausesTheItemsCredential_Spec061Req2_4()
    {
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([AgentRoutingTestData.Profile("profile-oc", "opencode")]);
        var route = new AgentRouteSnapshot(
            "profile-gone", "OpenCode", "opencode", "commandcode/deepseek/deepseek-v4.1-flash", "auto",
            AgentRouteSource.GlobalDefault, "inferx/deepseek-v4.1");
        var item = await SeedRunningAsync(configure: e =>
        {
            e.Credential = "opencode:commandcode";
            PinRoute(e, route, "profile-gone");
        });
        var events = new List<LogEvent>();

        var handled = await Handler(AgentRoutingTestSupport.Logger(events)).HandleAsync(
            item.Id, Job, Quota() with { Model = "inferx/deepseek-v4.1" }, CancellationToken.None);

        handled.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync("opencode:inferx", CancellationToken.None)).Should().BeNull();
        var old = (await AllAsync()).Single(w => w.Id == item.Id);
        old.ErrorMessage.Should().StartWith("Requeued: OpenCode · commandcode paused — ");
        events.Should().NotContain(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("the failed call's credential cannot be derived", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureWithAModelButNoRouteInThePayload_PausesTheItemsCredential_Spec061Req2_4()
    {
        var item = await SeedRunningAsync(configure: e => e.Credential = "opencode:commandcode");

        var handled = await Handler().HandleAsync(
            item.Id, Job, Quota() with { Model = "inferx/deepseek-v4.1" }, CancellationToken.None);

        handled.Should().BeTrue();
        (await _pauses.LoadAsync("opencode:commandcode", CancellationToken.None)).Should().NotBeNull();
        (await _pauses.LoadAsync("opencode:inferx", CancellationToken.None)).Should().BeNull();
        _profiles.Verify(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Requeue_WithAnAvailableFallback_IsNotHeld_AndKeepsTheFallbackCredential_Spec061S10()
    {
        var item = await SeedRunningAsync(configure: e => e.FallbackCredential = AgentCredentials.ClaudeApiKey);

        var handled = await Handler().HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        var requeued = (await AllAsync()).Single(w => w.Id != item.Id);
        requeued.HoldReason.Should().BeNull();
        requeued.Credential.Should().Be(AgentCredentials.Kiro);
        requeued.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
        (await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public async Task Requeue_WithAPausedFallback_IsHeldWithTheTwoPauseText_Spec061S10()
    {
        await _pauses.PauseAsync(new AgentCredentialPause(
            AgentCredentials.ClaudeApiKey, CredentialPauseReasons.Manual, CredentialPauseSources.Manual, Now, null, "",
            PausedBy: "alice"), CancellationToken.None);
        var item = await SeedRunningAsync(configure: e => e.FallbackCredential = AgentCredentials.ClaudeApiKey);

        var handled = await Handler().HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        var requeued = (await AllAsync()).Single(w => w.Id != item.Id);
        requeued.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        requeued.HoldText.Should().StartWith("Kiro paused — quota used up");
        requeued.HoldText.Should().Contain("; fallback Claude API key paused — paused by alice");
    }

    [Fact]
    public async Task Requeue_OfAnItemThatRanOnItsFallback_IsNotHeld_WhileTheMainIsAvailable_Spec061S10()
    {
        var item = await SeedRunningAsync(configure: e =>
        {
            e.Credential = AgentCredentials.ClaudeApiKey;
            e.FallbackCredential = AgentCredentials.Kiro;
        });

        var handled = await Handler().HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        var requeued = (await AllAsync()).Single(w => w.Id != item.Id);
        requeued.HoldReason.Should().BeNull();
        requeued.Credential.Should().Be(AgentCredentials.ClaudeApiKey);
        requeued.FallbackCredential.Should().Be(AgentCredentials.Kiro);

        await _pauses.PauseAsync(new AgentCredentialPause(
            AgentCredentials.Kiro, CredentialPauseReasons.Manual, CredentialPauseSources.Manual, Now, null, "",
            PausedBy: "alice"), CancellationToken.None);
        var second = await SeedRunningAsync(configure: e =>
        {
            e.Credential = AgentCredentials.ClaudeApiKey;
            e.FallbackCredential = AgentCredentials.Kiro;
        });
        var secondHandled = await Handler().HandleAsync(second.Id, Job, Quota(), CancellationToken.None);

        secondHandled.Should().BeTrue();
        var secondRequeued = (await AllAsync())
            .Single(w => w.Id != item.Id && w.Id != second.Id && w.Id != requeued.Id);
        secondRequeued.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        secondRequeued.HoldText.Should().Contain("; fallback Kiro paused");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Requeue_WhenThePausesCannotBeRead_IsStillQueued_WithTheFailuresOwnPause_Spec061S10(bool asCancellation)
    {
        await using (var db = _db.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = CredentialPauseStore.KeyOf(AgentCredentials.Opencode),
                Value = JsonSerializer.Serialize(new AgentCredentialPause(
                    AgentCredentials.Opencode, CredentialPauseReasons.QuotaExhausted, CredentialPauseSources.Auto,
                    Now.AddHours(-5), Now.AddHours(-1), "old"), PipelineJsonOptions.Default),
            });
            await db.SaveChangesAsync();
        }
        Exception failure = asCancellation
            ? new TaskCanceledException("advisory lock timed out")
            : new TimeoutException("advisory lock timed out");
        var lockFails = Locks((_, _) => Task.FromException<IAsyncDisposable>(failure));
        var events = new List<LogEvent>();
        var handler = Handler(AgentRoutingTestSupport.Logger(events), PauseStore(lockFails));
        var item = await SeedRunningAsync();

        var handled = await handler.HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        var requeued = (await AllAsync()).Single(w => w.Id != item.Id);
        requeued.HoldReason.Should().Be(HoldReasons.CredentialPaused);
        requeued.HoldText.Should().StartWith("Kiro paused — quota used up");
        _lifecycle.Verify(l => l.RequeueRunAsync(It.IsAny<RunId>(), It.IsAny<string>(), It.IsAny<RequeueTarget>(),
            It.IsAny<CancellationToken>()), Times.Once);
        events.Should().Contain(e => e.Level == LogEventLevel.Error
            && e.RenderMessage().Contains("Pausing credential", StringComparison.Ordinal));
        events.Should().Contain(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("Active credential pauses cannot be read", StringComparison.Ordinal));
        lockFails.Verify(l => l.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // ── #5168: the caller's token ends at the swap ───────────────────────────────

    // The agent aborts an attempt and its retry loses the swap, so nothing after the swap may see the caller's token.
    [Fact]
    public async Task WhenTheCallerCancelsAfterTheItemFailed_TheWorkIsStillQueuedAgain_AndTheRunEnded()
    {
        var item = await SeedRunningAsync();
        using var caller = new CancellationTokenSource();
        var gate = new AgentRoutingTestSupport.SemaphoreLockProvider();
        // The pause's lock is the first thing taken after the item became Failed.
        var pauses = PauseStore(Locks(async (name, token) =>
        {
            await caller.CancelAsync();
            return await gate.AcquireAsync(name, token);
        }));

        var handled = await Handler(pauses: pauses).HandleAsync(item.Id, Job, Quota(), caller.Token);

        handled.Should().BeTrue();
        caller.IsCancellationRequested.Should().BeTrue();
        var items = await AllAsync();
        items.Should().HaveCount(2);
        items.Single(w => w.Id == item.Id).Status.Should().Be(WorkItemStatus.Failed);
        var requeued = items.Single(w => w.Id != item.Id);
        requeued.Status.Should().Be(WorkItemStatus.Pending);
        requeued.RetryCount.Should().Be(2);
        requeued.PriorityWeight.Should().Be(7);
        requeued.OriginalEnqueuedAt.Should().Be(Enqueued);
        (await _pauses.LoadAsync(AgentCredentials.Kiro, CancellationToken.None)).Should().NotBeNull();
        _lifecycle.Verify(l => l.RequeueRunAsync(new RunId(item.Id.ToString()), It.IsAny<string>(), It.IsAny<RequeueTarget>(),
            It.Is<CancellationToken>(t => !t.CanBeCanceled)), Times.Once);
    }

    [Fact]
    public async Task WhenCreatingTheNewItemFailsOnce_TheRetryQueuesItOnce_EvenForACallerThatLeft()
    {
        var item = await SeedRunningAsync();
        using var caller = new CancellationTokenSource();
        var attempts = 0;
        var storeLock = new ConnectionLock(Locks(async (_, _) =>
        {
            if (++attempts > 1)
                return Mock.Of<IAsyncDisposable>();
            await caller.CancelAsync();
            throw new TimeoutException("the connection lock timed out");
        }).Object, TimeProvider.System);
        var events = new List<LogEvent>();

        var handled = await Handler(AgentRoutingTestSupport.Logger(events), storeLock: storeLock)
            .HandleAsync(item.Id, Job, Quota(), caller.Token);

        handled.Should().BeTrue();
        attempts.Should().Be(2);
        (await AllAsync()).Should().ContainSingle(w => w.Id != item.Id && w.Status == WorkItemStatus.Pending);
        events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("(attempt 1 of 3)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(1, 1, LogEventLevel.Warning, "(attempt 1 of 3)")]
    [InlineData(3, 0, LogEventLevel.Error, "could not be queued again")]
    public async Task WhenCreatingTheNewItemIsCancelledByADependency_ItIsRetried_AndGivingUpEndsTheRun(
        int failures, int queued, LogEventLevel level, string logged)
    {
        var item = await SeedRunningAsync();
        var attempts = 0;
        var storeLock = new ConnectionLock(Locks((_, _) => ++attempts > failures
            ? Task.FromResult(Mock.Of<IAsyncDisposable>())
            : Task.FromException<IAsyncDisposable>(new TaskCanceledException("the connection check timed out"))).Object,
            TimeProvider.System);
        var events = new List<LogEvent>();

        var handled = await Handler(AgentRoutingTestSupport.Logger(events), storeLock: storeLock)
            .HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        handled.Should().BeTrue();
        attempts.Should().Be(Math.Min(failures + 1, 3));
        (await AllAsync()).Count(w => w.Id != item.Id).Should().Be(queued);
        events.Should().Contain(e => e.Level == level && e.RenderMessage().Contains(logged, StringComparison.Ordinal));
        _lifecycle.Verify(l => l.RequeueRunAsync(It.IsAny<RunId>(), It.IsAny<string>(), It.IsAny<RequeueTarget>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // The other side of the boundary: a caller that leaves before the swap changes nothing.
    [Fact]
    public async Task WhenTheCallerCancelsBeforeTheSwap_NothingChanges()
    {
        var item = await SeedOpencodeRunningAsync();
        using var caller = new CancellationTokenSource();
        // The profiles are read before the swap, for the credential of the failed call.
        _profiles.Setup(p => p.LoadAgentProfilesAsync(It.IsAny<CancellationToken>()))
            .Callback(() => caller.Cancel())
            .ReturnsAsync([AgentRoutingTestData.Profile("profile-oc", "opencode")]);

        var act = () => Handler().HandleAsync(
            item.Id, Job, Quota() with { Model = "inferx/deepseek-v4.1" }, caller.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        (await AllAsync()).Should().ContainSingle().Which.Status.Should().Be(WorkItemStatus.Running);
        (await _pauses.LoadAllAsync(CancellationToken.None)).Should().BeEmpty();
        _lifecycle.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WhenTheRunIsRequeued_WritesTheTerminalLogLineOnce()
    {
        var item = await SeedRunningAsync();
        var events = new List<LogEvent>();
        var handler = Handler(AgentRoutingTestSupport.Logger(events));

        var first = await handler.HandleAsync(item.Id, Job, Quota(), CancellationToken.None);
        var second = await handler.HandleAsync(item.Id, Job, Quota(), CancellationToken.None);

        first.Should().BeTrue();
        second.Should().BeFalse();
        var terminal = SingleTerminalLog(events);
        terminal.RenderMessage().Should().Be(
            $"WorkItem terminal: {item.Id} → Failed, duration=-1.0s, agent=\"{Job}\", reason=ProviderUnavailable, type=\"implementation\"");
    }

    [Fact]
    public async Task HttpPath_WhenTheRunTransitions_WritesTheTerminalLogLineWithTypeAndArguments()
    {
        var item = await SeedRunningAsync();
        await using (var db = _db.CreateDbContext())
        {
            db.PipelineRuns.Add(new PipelineRunEntity
            {
                RunId = Guid.NewGuid(),
                WorkItemId = item.Id,
                RunType = PipelineRunType.Consolidation,
                IssueIdentifier = item.IssueIdentifier,
                FinalStep = PipelineStep.Created,
                StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            });
            await db.SaveChangesAsync();
        }

        var events = new List<LogEvent>();
        var previousLogger = Serilog.Log.Logger;
        Serilog.Log.Logger = AgentRoutingTestSupport.Logger(events);
        try
        {
            var outcome = await StatusService(Handler()).TransitionAsync(
                item.Id,
                new WorkItemStatusRequest { Status = WorkItemStatus.Succeeded, AgentId = "agent-42" },
                CancellationToken.None,
                awaitTelemetry: true);

            outcome.Should().Be(StatusTransitionOutcome.Transitioned);
        }
        finally
        {
            Serilog.Log.Logger = previousLogger;
        }

        var terminal = SingleTerminalLog(events);
        terminal.RenderMessage().Should().Be(
            $"WorkItem terminal: {item.Id} → Succeeded, duration=-1.0s, agent=\"agent-42\", reason=\"none\", type=\"consolidation\"");
    }

    private const string ExpectedTerminalTemplate =
        "WorkItem terminal: {WorkItemId} → {Status}, duration={DurationSeconds:F1}s, agent={AgentId}, reason={FailureReason}, type={RunType}";

    private static LogEvent SingleTerminalLog(List<LogEvent> events)
    {
        var terminal = events.Should()
            .ContainSingle(e => e.MessageTemplate.Text == ExpectedTerminalTemplate)
            .Which;
        terminal.Level.Should().Be(LogEventLevel.Information);
        return terminal;
    }
}
