using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;
using static CodingAgent.Agent.UnitTests.ReconnectTestSupport;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Tests for <see cref="AgentConnectionManager"/> public contract and event routing.
/// Uses <see cref="FakeHubConnectionManager"/> to trigger lifecycle events without a real
/// SignalR connection.
/// </summary>
public sealed class AgentConnectionManagerReconnectionTests
{
    private static readonly AgentRegistrationMessage DefaultRegistration = new()
    {
        AgentId = "agent-recon",
        Hostname = "test-host",
        Labels = [],
        ActiveJob = null
    };

    private static readonly AgentRegistrationMessage RegistrationWithActiveJob = DefaultRegistration with
    {
        ActiveJob = new ActiveJobState
        {
            RunId = "run-1",
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "issue-cfg-1",
            RepoProviderConfigId = "repo-cfg-1",
            AgentProviderConfigId = "agent-cfg-1",
            InitiatedBy = "tester",
            CurrentStep = PipelineStep.GeneratingCode,
            StartedAt = DateTimeOffset.UtcNow
        }
    };

    // ── Constructor guards ────────────────────────────────────────────────
    // (tested in AgentConnectionManagerTests.cs — not duplicated here)

    // ── DisposeAsync ──────────────────────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_DoesNotThrow()
    {
        var (manager, _) = CreateManager();
        var act = () => manager.DisposeAsync().AsTask();
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task DisposeAsync_DisposesUnderlyingHub()
    {
        var (manager, fakeHub) = CreateManager();
        await manager.DisposeAsync();
        fakeHub.DisposeCallCount.Should().Be(1, "hub manager must be disposed exactly once");
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_DoesNotThrow()
    {
        var (manager, _) = CreateManager();
        await manager.DisposeAsync();

        var act = () => manager.DisposeAsync().AsTask();
        await act.Should().NotThrowAsync("double dispose must not throw");
    }

    // ── SimulateReconnectedAsync — re-registration ───────────────────────

    [Fact]
    public async Task SimulateReconnected_WithRegistration_CallsRegisterAgentWithStoredMessage()
    {
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager(registration: DefaultRegistration);

        await oldHub.SimulateReconnectedAsync("new-conn");

        var call = oldConnection.Invocations.Should().ContainSingle().Subject;
        call.MethodName.Should().Be(HubMethodNames.RegisterAgent);
        call.Args[0].Should().BeSameAs(DefaultRegistration);
        factory.CreateCallCount.Should().Be(0);
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task SimulateReconnected_NoRegistration_DoesNotThrow()
    {
        var (manager, fakeHub) = CreateManager();
        // No UpdateRegistration — null registration path

        var act = async () =>
        {
            await fakeHub.SimulateReconnectedAsync("conn");
            await Task.Delay(50);
        };

        await act.Should().NotThrowAsync(
            "null registration on reconnect must be handled gracefully");
    }

    [Fact]
    public async Task SimulateReconnected_NoRegistration_SendsNothingAndStaysUnblocked()
    {
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager();

        await oldHub.SimulateReconnectedAsync("conn");

        oldConnection.Invocations.Should().BeEmpty();
        factory.CreateCallCount.Should().Be(0);
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task SimulateReconnected_NoRegistration_OpensAClosedGate()
    {
        var startRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (manager, oldHub, _, _) = CreateReconnectingManager(factoryFunc: () =>
            new FakeHubConnectionManager(new RecordingHubConnection()) { StartFunc = _ => startRelease.Task });
        var loop = manager.HandleTerminalClosedAsync(null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero);
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompleted.Should().BeFalse();

        await oldHub.SimulateReconnectedAsync("conn");

        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "without a registration message there is nothing to wait for");
        startRelease.SetResult();
        await loop.WaitAsync(HangTimeout);
        await manager.DisposeAsync();
    }

    // ── Re-registration failures ──────────────────────────────────────────
    // A HubException with an unlisted message is not retried by the SignalR pipeline,
    // so each attempt is exactly one hub call.

    [Fact]
    public async Task SimulateReconnected_RegistrationFailsOnce_LaterAttemptRegistersOnTheSameConnection()
    {
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager(registration: DefaultRegistration);
        oldConnection.InvokeExceptionQueue.Enqueue(new HubException("boom"));

        await oldHub.SimulateReconnectedAsync("conn");

        oldConnection.Invocations.Select(i => i.MethodName).Should()
            .Equal(HubMethodNames.RegisterAgent, HubMethodNames.RegisterAgent);
        factory.CreateCallCount.Should().Be(0);
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task SimulateReconnected_AllAttemptsFail_BuildsANewConnectionAndRegistersThere()
    {
        var startRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newConnection = new RecordingHubConnection();
        var stopCalls = 0;
        var lifetime = CreateLifetime(stopApplication: () => stopCalls++);
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager(
            factoryFunc: () => new FakeHubConnectionManager(newConnection) { StartFunc = _ => startRelease.Task },
            lifetime: lifetime,
            registration: RegistrationWithActiveJob);
        oldConnection.InvokeException = new HubException("boom");

        var reconnected = oldHub.SimulateReconnectedAsync("conn");
        await WaitUntilAsync(() => factory.CreateCallCount == 1);
        var waiter = manager.WaitForRegistrationAsync(CancellationToken.None);
        waiter.IsCompleted.Should().BeFalse("the agent is not registered yet");

        startRelease.SetResult();
        await reconnected.WaitAsync(HangTimeout);
        await waiter.WaitAsync(HangTimeout);

        oldConnection.Invocations.Should().HaveCount(4, "one attempt plus three more");
        factory.CreateCallCount.Should().Be(1);
        var registration = newConnection.Invocations.Should().ContainSingle().Subject;
        registration.MethodName.Should().Be(HubMethodNames.RegisterAgent);
        ((AgentRegistrationMessage)registration.Args[0]!).ActiveJob!.RunId.Should().Be("run-1");
        manager.Connection.Should().BeSameAs(newConnection);
        oldHub.DisposeCallCount.Should().Be(1);
        stopCalls.Should().Be(0);
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task SimulateReconnected_NewConnectionsFailToo_StopsApplication()
    {
        var stopCalls = 0;
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager(
            factoryFunc: () => new FakeHubConnectionManager { StartException = new InvalidOperationException("down") },
            lifetime: CreateLifetime(stopApplication: () => stopCalls++),
            registration: DefaultRegistration);
        oldConnection.InvokeException = new HubException("boom");

        await oldHub.SimulateReconnectedAsync("conn").WaitAsync(HangTimeout);

        factory.CreateCallCount.Should().Be(10);
        stopCalls.Should().Be(1);
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task SimulateReconnected_ConnectionDroppedAgain_KeepsItAndRegistersAfterTheNextReconnect()
    {
        var stopCalls = 0;
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager(
            lifetime: CreateLifetime(stopApplication: () => stopCalls++),
            registration: RegistrationWithActiveJob);
        var forceDisconnects = 0;
        manager.OnForceDisconnect += () => { forceDisconnects++; return Task.CompletedTask; };
        oldHub.IsConnected = false;
        oldConnection.InvokeException = new HubException("boom");

        await oldHub.SimulateReconnectedAsync("conn").WaitAsync(HangTimeout);

        oldConnection.Invocations.Should().HaveCount(4, "one attempt plus three more");
        factory.CreateCallCount.Should().Be(0, "the dropped connection reconnects by itself");
        stopCalls.Should().Be(0);
        var waiter = manager.WaitForRegistrationAsync(CancellationToken.None);
        waiter.IsCompleted.Should().BeFalse("the agent is not registered yet");
        await oldHub.SimulateForceDisconnectAsync();
        forceDisconnects.Should().Be(1, "the connection stays in use, with all its events");

        oldHub.IsConnected = true;
        oldConnection.InvokeException = null;
        await oldHub.SimulateReconnectedAsync("again").WaitAsync(HangTimeout);
        await waiter.WaitAsync(HangTimeout);

        oldConnection.Invocations.Should().HaveCount(5);
        await manager.DisposeAsync();
    }

    /// <summary>
    /// Registering the new connection makes the server send ForceDisconnect to the old one. That must not
    /// reach the agent, which would cancel the running job, and nothing else the old connection reports
    /// may start a second recovery. A cancel by the user must still arrive.
    /// </summary>
    [Fact]
    public async Task WhileTheNewConnectionIsBuilt_OldConnectionCancelsTheJobOnlyOnCancelJob()
    {
        var startRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager(
            factoryFunc: () => new FakeHubConnectionManager(new RecordingHubConnection())
            {
                StartFunc = _ => startRelease.Task
            },
            registration: RegistrationWithActiveJob);
        var forceDisconnects = 0;
        manager.OnForceDisconnect += () => { forceDisconnects++; return Task.CompletedTask; };
        var cancelledJobs = new List<string>();
        manager.OnCancelJobReceived += jobId => { cancelledJobs.Add(jobId); return Task.CompletedTask; };

        await oldHub.SimulateForceDisconnectAsync();
        forceDisconnects.Should().Be(1, "positive control: the connection is wired before the reconnect");

        oldConnection.InvokeException = new HubException("boom");
        var reconnected = oldHub.SimulateReconnectedAsync("conn");
        await WaitUntilAsync(() => factory.CreateCallCount == 1);
        var callsBefore = oldConnection.Invocations.Count;

        await oldHub.SimulateForceDisconnectAsync();
        forceDisconnects.Should().Be(1, "the replaced connection must not cancel the job");

        oldHub.SimulateClosedAsync().IsCompletedSuccessfully.Should().BeTrue("a recovery is already running");
        oldHub.SimulateReconnectedAsync("again").IsCompletedSuccessfully.Should().BeTrue("a recovery is already running");
        oldConnection.Invocations.Should().HaveCount(callsBefore);

        await oldHub.SimulateCancelJobAsync("job-1");
        cancelledJobs.Should().Equal("job-1");

        startRelease.SetResult();
        await reconnected.WaitAsync(HangTimeout);
        factory.CreateCallCount.Should().Be(1);
        await manager.DisposeAsync();
    }

    [Fact]
    public async Task SimulateReconnected_ShutdownBetweenAttempts_OpensGateWithoutNewConnection()
    {
        using var cts = new CancellationTokenSource();
        var stopCalls = 0;
        var (manager, oldHub, oldConnection, factory) = CreateReconnectingManager(
            lifetime: CreateLifetime(cts.Token, () => stopCalls++),
            registration: DefaultRegistration);
        oldConnection.InvokeException = new HubException("boom");
        manager.ExtendedRetryDelay = TimeSpan.FromMinutes(5);

        var reconnected = oldHub.SimulateReconnectedAsync("conn");
        reconnected.IsCompleted.Should().BeFalse("the handler waits before the next attempt");
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompleted.Should().BeFalse();

        await cts.CancelAsync();
        await reconnected.WaitAsync(HangTimeout);

        oldConnection.Invocations.Should().ContainSingle();
        factory.CreateCallCount.Should().Be(0);
        stopCalls.Should().Be(0);
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await manager.DisposeAsync();
    }

    // ── SimulateClosedAsync — reconnection loop fires ─────────────────────

    [Fact]
    public async Task SimulateClosed_TriggersReconnectionAttempt_ViaFactory()
    {
        var createdCount = 0;
        var factory = new FakeHubConnectionManagerFactory(() =>
        {
            createdCount++;
            return new FakeHubConnectionManager
            {
                StartException = new InvalidOperationException("cannot connect")
            };
        });

        var initialHub = new FakeHubConnectionManager();
        var manager = new AgentConnectionManager(
            initialHub, factory, new AgentId("agent-1"),
            Mock.Of<Serilog.ILogger>());

        // Fire terminal close — triggers the reconnection loop.
        // Use zero delay to avoid wall-clock sensitivity on loaded CI runners.
        _ = manager.HandleTerminalClosedAsync(
            new InvalidOperationException("server down"),
            maxAttempts: 10,
            delayOverride: _ => TimeSpan.Zero);

        // Wait for at least one reconnection attempt
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (createdCount == 0 && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(20);

        createdCount.Should().BeGreaterThan(0,
            "terminal close must trigger at least one reconnection attempt via factory");

        await manager.DisposeAsync();
    }

    [Fact]
    public async Task SimulateClosed_FactoryCreatesManagers_EachDisposedOnFailure()
    {
        var disposedManagers = new List<FakeHubConnectionManager>();
        var factory = new FakeHubConnectionManagerFactory(() =>
        {
            var m = new FakeHubConnectionManager
            {
                StartException = new InvalidOperationException("fail")
            };
            disposedManagers.Add(m);
            return m;
        });

        var initialHub = new FakeHubConnectionManager();
        var manager = new AgentConnectionManager(
            initialHub, factory, new AgentId("agent-1"),
            Mock.Of<Serilog.ILogger>());

        _ = fakeHub_SimulateClosed(initialHub);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(3);
        while (disposedManagers.Count == 0 && DateTimeOffset.UtcNow < deadline)
            await Task.Delay(50);

        // Give any in-flight DisposeAsync calls time to complete
        await Task.Delay(200);

        disposedManagers.Should().AllSatisfy(m =>
            m.DisposeCallCount.Should().Be(1,
                "each failed reconnection manager must be disposed"));

        await manager.DisposeAsync();
    }

    // ── IAgentConnectionManager interface compliance ──────────────────────
    // (tested in AgentConnectionManagerTests.cs — not duplicated here)

    // ── UnwireEventHandlers after successful reconnect ────────────────────

    /// <summary>
    /// Verifies that after a successful terminal-close reconnect, the initial (old) hub manager
    /// is unwired so its events no longer reach the AgentConnectionManager's subscribers.
    /// AgentConnectionManager wires its initial hub in the constructor, so the initial hub IS
    /// wired even without calling ConnectAndRegisterAsync first.
    /// </summary>
    [Fact]
    public async Task TerminalClose_AfterSuccessfulReconnect_OldHubNoLongerForwardsEvents()
    {
        var newHub = new FakeHubConnectionManager(new RecordingHubConnection());
        var factory = new FakeHubConnectionManagerFactory(() => newHub);

        var initialHub = new FakeHubConnectionManager();
        var manager = new AgentConnectionManager(
            initialHub, factory, new AgentId("agent-recon"),
            Mock.Of<Serilog.ILogger>());

        var cancelJobsReceived = new List<string>();
        manager.OnCancelJobReceived += jobId => { cancelJobsReceived.Add(jobId); return Task.CompletedTask; };

        // Confirm initial hub is wired (constructor wires it).
        // SimulateCancelJobAsync returns the Task from HandleCancelJobAsync, so awaiting it
        // already completes the full chain through to OnCancelJobReceived — no Task.Delay needed.
        await initialHub.SimulateCancelJobAsync("pre-reconnect");
        cancelJobsReceived.Should().Contain("pre-reconnect",
            "initial hub must be wired at construction and forward events before reconnect");
        cancelJobsReceived.Clear();

        // Successful terminal-close reconnect: newHub is created (RecordingHubConnection makes
        // RegisterAgent InvokeAsync succeed), initial hub is unwired and disposed
        await manager.HandleTerminalClosedAsync(null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero);

        // Negative: old hub must NOT forward events after being unwired
        await initialHub.SimulateCancelJobAsync("post-reconnect-old");
        cancelJobsReceived.Should().NotContain("post-reconnect-old",
            "after UnwireEventHandlers, the old hub must not forward events to the manager");

        // Positive: new (current) hub must still forward events
        await newHub.SimulateCancelJobAsync("post-reconnect-new");
        cancelJobsReceived.Should().Contain("post-reconnect-new",
            "the newly wired hub must still forward events to the manager");

        // TODO: Add assertion for OnClosed unwiring — SimulateClosedAsync on the old hub should
        // not trigger a new HandleTerminalClosedAsync cycle on the coordinator.
        // OnClosed is the specific anonymous lambda that was converted to _onClosedHandler;
        // a direct test would confirm that -=  on a named field removes the right delegate instance.

        await manager.DisposeAsync();
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static (AgentConnectionManager Manager, FakeHubConnectionManager OldHub,
        RecordingHubConnection OldConnection, FakeHubConnectionManagerFactory Factory)
        CreateReconnectingManager(
            Func<IHubConnectionManager>? factoryFunc = null,
            IHostApplicationLifetime? lifetime = null,
            AgentRegistrationMessage? registration = null)
    {
        var oldConnection = new RecordingHubConnection();
        var oldHub = new FakeHubConnectionManager(oldConnection) { IsConnected = true };
        var factory = new FakeHubConnectionManagerFactory(
            factoryFunc ?? (() => new FakeHubConnectionManager(new RecordingHubConnection())));
        var manager = new AgentConnectionManager(
            oldHub, factory, new AgentId("agent-recon"), Mock.Of<Serilog.ILogger>(), lifetime)
        {
            ExtendedRetryDelay = TimeSpan.FromMilliseconds(1),
            ReconnectDelayOverride = _ => TimeSpan.Zero
        };
        if (registration is not null)
            manager.UpdateRegistration(registration);
        return (manager, oldHub, oldConnection, factory);
    }

    private static (AgentConnectionManager Manager, FakeHubConnectionManager Hub) CreateManager()
    {
        var hub = new FakeHubConnectionManager();
        var factory = new FakeHubConnectionManagerFactory(() => new FakeHubConnectionManager());
        var manager = new AgentConnectionManager(
            hub, factory, new AgentId("agent-1"),
            Mock.Of<Serilog.ILogger>());
        return (manager, hub);
    }

    // Helper to fire the OnClosed event on a FakeHubConnectionManager
    // (events are only callable from within the type, so we use SimulateClosedAsync)
    private static Task fakeHub_SimulateClosed(FakeHubConnectionManager hub)
        => hub.SimulateClosedAsync(new InvalidOperationException("server down"));

    // ── B4: CAS swap prevents double-ownership on concurrent DisposeAsync ───

    /// <summary>
    /// B4 regression test: <see cref="AgentConnectionManager.HandleTerminalClosedAsync"/> must
    /// use <see cref="Interlocked.CompareExchange{T}"/> so a concurrent <see cref="AgentConnectionManager.DisposeAsync"/>
    /// cannot race with the reconnect loop and leave two managers sharing one slot.
    /// </summary>
    [Fact]
    public async Task TerminalClose_ConcurrentDispose_DoesNotLeakManagerReferences()
    {
        // Arrange: factory creates new managers that all fail StartAsync so reconnect loops infinitely
        var factory = new FakeHubConnectionManagerFactory(() =>
            new FakeHubConnectionManager { StartException = new InvalidOperationException("cannot connect") });
        var hub = new FakeHubConnectionManager();
        var manager = new AgentConnectionManager(hub, factory, new AgentId("agent-1"),
            Mock.Of<Serilog.ILogger>());

        // Act: fire terminal close and immediately dispose
        _ = fakeHub_SimulateClosed(hub);
        await Task.Delay(5); // let the loop start one attempt
        var disposeAct = async () => await manager.DisposeAsync();

        // Assert: DisposeAsync must complete without throwing (no ObjectDisposedException, no NRE)
        // — the CAS in the reconnect loop ensures the orphaned manager is disposed cleanly
        await disposeAct.Should().NotThrowAsync();
    }

    // ── B5: StopApplication called on reconnection exhaustion ─────────────

    /// <summary>
    /// B5 regression test: <see cref="AgentConnectionManager.HandleTerminalClosedAsync"/> must call
    /// <see cref="IHostApplicationLifetime.StopApplication"/> when all reconnect attempts are exhausted,
    /// matching the behaviour of <see cref="AgentConnectionLifecycle"/>.
    /// Without this, a work-item pod keeps running with a dead connection for up to 7200s.
    /// </summary>
    [Fact]
    public async Task TerminalClose_AllAttemptsExhausted_CallsStopApplication()
    {
        // Arrange: factory always fails → maxAttempts=1 to avoid real exponential delays
        var factory = new FakeHubConnectionManagerFactory(() =>
            new FakeHubConnectionManager { StartException = new InvalidOperationException("cannot connect") });
        var hub = new FakeHubConnectionManager();

        var stopCalled = false;
        var lifetimeMock = new Mock<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
        lifetimeMock.Setup(l => l.StopApplication()).Callback(() => stopCalled = true);

        var manager = new AgentConnectionManager(hub, factory, new AgentId("agent-1"),
            Mock.Of<Serilog.ILogger>(), lifetimeMock.Object);

        // Act: call HandleTerminalClosedAsync directly
        await manager.HandleTerminalClosedAsync(null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero);

        // Assert
        stopCalled.Should().BeTrue("StopApplication must be called after all reconnection attempts fail");

        await manager.DisposeAsync();
    }

    [Fact]
    public async Task TerminalClose_NullLifetime_ExhaustsWithoutThrowingOnStopApplication()
    {
        // When lifetime is not injected (test / non-K8s context), exhaustion must only log and not throw
        var factory = new FakeHubConnectionManagerFactory(() =>
            new FakeHubConnectionManager { StartException = new InvalidOperationException("cannot connect") });
        var hub = new FakeHubConnectionManager();
        var manager = new AgentConnectionManager(hub, factory, new AgentId("agent-1"),
            Mock.Of<Serilog.ILogger>()); // no lifetime

        var act = async () =>
        {
            _ = fakeHub_SimulateClosed(hub);
            await Task.Delay(200); // let loop run briefly
            await manager.DisposeAsync();
        };
        await act.Should().NotThrowAsync();
    }
}
