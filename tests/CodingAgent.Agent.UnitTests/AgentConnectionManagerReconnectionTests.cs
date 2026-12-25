using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Xunit;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Tests for <see cref="AgentConnectionManager"/> public contract and event routing.
/// Uses <see cref="FakeHubConnectionManager"/> to trigger lifecycle events without a real
/// SignalR connection.
/// </summary>
public sealed class AgentConnectionManagerReconnectionTests
{
    /// <summary>Only a hang detector: a stalled test host must not fail a test.</summary>
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    private static readonly AgentRegistrationMessage JobRegistration = new()
    {
        AgentId = "agent-recon",
        Hostname = "test-host",
        Labels = [],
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

    // ── SimulateReconnectedAsync ──────────────────────────────────────────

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

    // ── Re-registration after a reconnect ─────────────────────────────────

    [Fact]
    public void ExtendedRetryDelay_DefaultsToFiveSecondsWithRealReconnectBackoff()
    {
        var (manager, _) = CreateManager();

        manager.ExtendedRetryDelay.Should().Be(TimeSpan.FromSeconds(5));
        manager.ReconnectDelayOverride.Should().BeNull();
    }

    [Fact]
    public async Task Reconnected_RegistrationFailsOnce_ALaterAttemptRegisters()
    {
        var (manager, oldHub, connection, factory) = CreateUnregisteredManager(
            () => new FakeHubConnectionManager(new RecordingHubConnection()));
        connection.InvokeException = null;
        connection.InvokeExceptionQueue.Enqueue(new HubException("boom")); // not retried by the SignalR pipeline

        await oldHub.SimulateReconnectedAsync("new-conn").WaitAsync(HangTimeout);

        connection.Invocations.Should().HaveCount(2)
            .And.OnlyContain(i => i.MethodName == HubMethodNames.RegisterAgent);
        factory.CreateCallCount.Should().Be(0, "a later attempt on the same connection succeeded");
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
    }

    [Fact]
    public async Task Reconnected_AllAttemptsFail_BuildsANewConnectionAndRegistersThere()
    {
        var (newHub, newConnection, started, release) = CreateHeldHub();
        var stopCalls = 0;
        var (manager, oldHub, oldConnection, factory) = CreateUnregisteredManager(
            () => newHub, Lifetime(() => stopCalls++));

        var reconnect = oldHub.SimulateReconnectedAsync("new-conn");
        await started.Task.WaitAsync(HangTimeout);
        var waiter = manager.WaitForRegistrationAsync(CancellationToken.None);
        waiter.IsCompleted.Should().BeFalse("callers are held until the new connection is registered");

        release.SetResult();
        await reconnect.WaitAsync(HangTimeout);
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await waiter.WaitAsync(HangTimeout);

        oldConnection.Invocations.Should().HaveCount(4, "the immediate attempt and three additional ones");
        factory.CreateCallCount.Should().Be(1);
        var sent = newConnection.Invocations.Should().ContainSingle().Subject;
        sent.MethodName.Should().Be(HubMethodNames.RegisterAgent);
        sent.Args[0].Should().BeSameAs(JobRegistration);
        manager.Connection.Should().BeSameAs(newConnection);
        oldHub.DisposeCallCount.Should().Be(1);
        stopCalls.Should().Be(0, "the running job survives");
    }

    [Fact]
    public async Task Reconnected_NewConnectionFailsToo_StopsTheProcessOnce()
    {
        var stopCalls = 0;
        var (_, oldHub, _, factory) = CreateUnregisteredManager(
            () => new FakeHubConnectionManager { StartException = new InvalidOperationException("cannot connect") },
            Lifetime(() => stopCalls++));

        await oldHub.SimulateReconnectedAsync("new-conn").WaitAsync(HangTimeout);

        factory.CreateCallCount.Should().Be(10);
        stopCalls.Should().Be(1);
    }

    // Registering the new connection makes the server force-disconnect the old one, and HubConnectionManager
    // then stops it. Neither may cancel the job or start a second recovery; a user's cancel must still arrive.
    [Fact]
    public async Task Reconnected_WhileTheNewConnectionIsBuilt_TheOldOneCannotCancelTheJobOrStartARecovery()
    {
        var (newHub, _, started, release) = CreateHeldHub();
        var (manager, oldHub, oldConnection, factory) = CreateUnregisteredManager(() => newHub);
        var forceDisconnects = 0;
        var cancelledJobs = new List<string>();
        manager.OnForceDisconnect += () => { forceDisconnects++; return Task.CompletedTask; };
        manager.OnCancelJobReceived += jobId => { cancelledJobs.Add(jobId); return Task.CompletedTask; };
        await oldHub.SimulateForceDisconnectAsync();
        forceDisconnects.Should().Be(1, "positive control: the current connection forwards ForceDisconnect");

        var reconnect = oldHub.SimulateReconnectedAsync("new-conn");
        await started.Task.WaitAsync(HangTimeout);

        await oldHub.SimulateForceDisconnectAsync();
        forceDisconnects.Should().Be(1, "the connection being replaced must not cancel the job");
        oldHub.SimulateClosedAsync().IsCompletedSuccessfully.Should().BeTrue("no second reconnect may start");
        oldHub.SimulateReconnectedAsync("again").IsCompletedSuccessfully.Should().BeTrue();
        oldConnection.Invocations.Should().HaveCount(4, "the running reconnect registers the agent");
        await oldHub.SimulateCancelJobAsync("job-1");
        cancelledJobs.Should().Equal("job-1");

        release.SetResult();
        await reconnect.WaitAsync(HangTimeout);
        factory.CreateCallCount.Should().Be(1);
    }

    // SignalR restores a connection that dropped during the attempts, and the running job holds calls on it, so it
    // is not replaced: its own Reconnected event registers the agent.
    [Fact]
    public async Task Reconnected_ConnectionDropsDuringTheAttempts_IsLeftToReconnectByItself()
    {
        var stopCalls = 0;
        var logger = new Mock<Serilog.ILogger>();
        var (manager, oldHub, connection, factory) = CreateUnregisteredManager(
            () => new FakeHubConnectionManager(new RecordingHubConnection()), Lifetime(() => stopCalls++), logger.Object);
        var forceDisconnects = 0;
        manager.OnForceDisconnect += () => { forceDisconnects++; return Task.CompletedTask; };
        connection.InvokeException = new InvalidOperationException(
            "The 'InvokeCoreAsync' method cannot be called if the connection is not active");
        connection.OnInvoke = () => oldHub.IsConnected = false;

        await oldHub.SimulateReconnectedAsync("new-conn").WaitAsync(HangTimeout);

        connection.Invocations.Should().HaveCount(4);
        factory.CreateCallCount.Should().Be(0, "SignalR reconnects a dropped connection");
        oldHub.DisposeCallCount.Should().Be(0);
        stopCalls.Should().Be(0);
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "during an outage callers are not held");
        logger.Verify(l => l.Warning(It.Is<string>(m => m.Contains("leaving it to reconnect")), "agent-recon"), Times.Once);
        await oldHub.SimulateForceDisconnectAsync();
        forceDisconnects.Should().Be(1, "the connection is kept with all its handlers");

        connection.OnInvoke = null;
        connection.InvokeException = null;
        oldHub.IsConnected = true;
        await oldHub.SimulateReconnectedAsync("restored").WaitAsync(HangTimeout);

        connection.Invocations.Should().HaveCount(5);
        manager.Connection.Should().BeSameAs(connection);
        factory.CreateCallCount.Should().Be(0);
    }

    // The running pipeline was handed the connection before the swap. Its hub calls must follow the swap.
    [Fact]
    public async Task Reconnected_ConnectionIsReplaced_TheRunningPipelineCallsTheNewOne()
    {
        var newConnection = new RecordingHubConnection();
        var (manager, oldHub, oldConnection, _) = CreateUnregisteredManager(
            () => new FakeHubConnectionManager(newConnection));
        using var issueOps = new OrchestratorProxy(new HubConnectionSource(() => manager.Connection), "job-1");

        await oldHub.SimulateReconnectedAsync("new-conn").WaitAsync(HangTimeout);
        await issueOps.SwapLabelAsync("owner/repo#1", "agent:done", CancellationToken.None);

        newConnection.Invocations.Select(i => i.MethodName).Should().Equal(
            HubMethodNames.RegisterAgent, HubMethodNames.RequestLabelChange);
        oldConnection.Invocations.Should().OnlyContain(i => i.MethodName == HubMethodNames.RegisterAgent);
    }

    [Fact]
    public async Task Reconnected_ShutdownDuringDelay_KeepsTheConnectionAndOpensGate()
    {
        using var shutdown = new CancellationTokenSource();
        var stopCalls = 0;
        var (manager, oldHub, connection, factory) = CreateUnregisteredManager(
            () => new FakeHubConnectionManager(), Lifetime(() => stopCalls++, shutdown.Token));
        manager.ExtendedRetryDelay = TimeSpan.FromMinutes(10);

        var reconnect = oldHub.SimulateReconnectedAsync("new-conn");
        await connection.WaitForInvocationsAsync(HubMethodNames.RegisterAgent, 1).WaitAsync(HangTimeout);
        var waiter = manager.WaitForRegistrationAsync(CancellationToken.None);
        reconnect.IsCompleted.Should().BeFalse();
        waiter.IsCompleted.Should().BeFalse();

        await shutdown.CancelAsync();

        await reconnect.WaitAsync(HangTimeout);
        // Asserted on the gate itself: a waiter also ends on the gate's own timeout.
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue();
        await waiter.WaitAsync(HangTimeout);
        connection.Invocations.Should().ContainSingle();
        factory.CreateCallCount.Should().Be(0);
        stopCalls.Should().Be(0);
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

    private static (AgentConnectionManager Manager, FakeHubConnectionManager Hub) CreateManager()
    {
        var hub = new FakeHubConnectionManager();
        var factory = new FakeHubConnectionManagerFactory(() => new FakeHubConnectionManager());
        var manager = new AgentConnectionManager(
            hub, factory, new AgentId("agent-1"),
            Mock.Of<Serilog.ILogger>());
        return (manager, hub);
    }

    /// <summary>A job agent on a live connection that rejects every registration, with the delays cut short.</summary>
    private static (AgentConnectionManager Manager, FakeHubConnectionManager OldHub,
        RecordingHubConnection OldConnection, FakeHubConnectionManagerFactory Factory)
        CreateUnregisteredManager(
            Func<IHubConnectionManager> factoryFunc,
            Microsoft.Extensions.Hosting.IHostApplicationLifetime? lifetime = null,
            Serilog.ILogger? logger = null)
    {
        var connection = new RecordingHubConnection { InvokeException = new HubException("boom") };
        var hub = new FakeHubConnectionManager(connection) { IsConnected = true };
        var factory = new FakeHubConnectionManagerFactory(factoryFunc);
        var manager = new AgentConnectionManager(
            hub, factory, new AgentId("agent-recon"), logger ?? Mock.Of<Serilog.ILogger>(), lifetime)
        {
            ExtendedRetryDelay = TimeSpan.FromMilliseconds(1),
            ReconnectDelayOverride = _ => TimeSpan.Zero
        };
        manager.UpdateRegistration(JobRegistration);
        return (manager, hub, connection, factory);
    }

    /// <summary>A replacement hub whose start waits for the test.</summary>
    private static (FakeHubConnectionManager Hub, RecordingHubConnection Connection,
        TaskCompletionSource Started, TaskCompletionSource Release) CreateHeldHub()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connection = new RecordingHubConnection();
        var hub = new FakeHubConnectionManager(connection)
        {
            StartFunc = _ => { started.TrySetResult(); return release.Task; }
        };
        return (hub, connection, started, release);
    }

    private static Microsoft.Extensions.Hosting.IHostApplicationLifetime Lifetime(
        Action stopApplication, CancellationToken appStopping = default)
    {
        var lifetimeMock = new Mock<Microsoft.Extensions.Hosting.IHostApplicationLifetime>();
        lifetimeMock.Setup(l => l.ApplicationStopping).Returns(appStopping);
        lifetimeMock.Setup(l => l.StopApplication()).Callback(stopApplication);
        return lifetimeMock.Object;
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
