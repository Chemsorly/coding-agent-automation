using AwesomeAssertions;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Hosting;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="ConnectionReconnectCoordinator"/> in isolation.
/// Verifies:
/// - Registration gate lifecycle (initial state, reset, complete, cancel, blocking behaviour)
/// - SafeDisposeAsync (null manager, exception suppression)
/// - HandleTerminalClosedAsync (success, exhaustion, cancellation, already-disposed null guard, CAS race)
/// - DisposeAsync (gate cancellation, exactly-once hub disposal)
/// - ReRegisterAsync (attempts, shutdown, hook) and how overlapping recoveries supersede each other
/// </summary>
// TODO [WARNING]: Missing test — no test verifies that _registerAgent is called with the *newly created*
// manager during HandleTerminalClosedAsync. The existing success tests use a default registerAgent
// that accepts any manager. A regression passing the old manager or null to registerAgent would leave
// all coordinator tests green. Add a test that captures the actual manager passed to registerAgent and
// asserts it is BeSameAs(newHub).
// (ConnectionReconnectCoordinatorTests.cs:1 — TestQualityReviewer review)
//
// TODO [WARNING]: Missing test — HandleTerminalClosedAsync when _registerAgent throws is not covered.
// There is a test for StartAsync failure (MultipleAttempts_EachCreatesAndDisposesNewManager) but none
// that makes _registerAgent throw and asserts (a) the failed manager is disposed and (b) the loop
// retries up to maxAttempts. A bug in the newManager ownership-transfer guard for the registration
// failure case would not be caught by existing tests.
// (ConnectionReconnectCoordinatorTests.cs:1 — TestQualityReviewer review)
public sealed class ConnectionReconnectCoordinatorTests
{
    // ── Helpers ───────────────────────────────────────────────────────────

    private static (ConnectionReconnectCoordinator Coordinator, FakeHubConnectionManager InitialHub)
        CreateCoordinator(
            Func<IHubConnectionManager>? factoryFunc = null,
            Action<IHubConnectionManager>? wireHandlers = null,
            Func<IHubConnectionManager, CancellationToken, Task>? registerAgent = null,
            Func<Task>? afterSuccessfulReconnect = null,
            IHostApplicationLifetime? lifetime = null,
            string agentId = "test-agent")
    {
        var initialHub = new FakeHubConnectionManager();
        var factory = new FakeHubConnectionManagerFactory(factoryFunc ?? (() => new FakeHubConnectionManager()));
        var coordinator = new ConnectionReconnectCoordinator(
            initialHubManager: initialHub,
            agentId: agentId,
            factory: factory,
            logger: Mock.Of<Serilog.ILogger>(),
            lifetime: lifetime,
            callbacks: new ReconnectCallbacks(
                WireHandlers: wireHandlers ?? (_ => { }),
                RegisterAgent: registerAgent ?? ((_, _) => Task.CompletedTask),
                AfterSuccessfulReconnect: afterSuccessfulReconnect));
        return (coordinator, initialHub);
    }

    // ── Registration gate: initial state ────────────────────────────────────

    [Fact]
    public void WaitForRegistrationAsync_InitialState_ReturnsImmediately()
    {
        var (coordinator, _) = CreateCoordinator();

        coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "gate starts completed — should return immediately without waiting");
    }

    // ── Registration gate: reset blocks, complete unblocks ────────────────────

    [Fact]
    public async Task WaitForRegistrationAsync_AfterReset_BlocksUntilComplete()
    {
        var (coordinator, _) = CreateCoordinator();

        coordinator.ResetRegistrationGate(); // gate is now incomplete

        var waitTask = coordinator.WaitForRegistrationAsync(CancellationToken.None);
        var completedEarly = await Task.WhenAny(waitTask, Task.Delay(150));
        completedEarly.Should().NotBe(waitTask,
            "gate is incomplete after ResetRegistrationGate — WaitForRegistrationAsync must block");

        coordinator.CompleteRegistrationGate();

        await waitTask; // must unblock
    }

    [Fact]
    public void WaitForRegistrationAsync_AfterCompleteGate_ReturnsImmediately()
    {
        var (coordinator, _) = CreateCoordinator();

        coordinator.ResetRegistrationGate();
        coordinator.CompleteRegistrationGate();

        coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "gate is completed — should return immediately");
    }

    // ── Registration gate: cancel ────────────────────────────────────────────

    [Fact]
    public void WaitForRegistrationAsync_AfterCancelGate_DoesNotHang()
    {
        var (coordinator, _) = CreateCoordinator();

        coordinator.ResetRegistrationGate();
        coordinator.CancelRegistrationGate(CancellationToken.None);

        // A cancelled gate counts as completed, so the wait returns synchronously. Asserting that
        // instead of timing the call keeps a stalled test host from failing the test.
        coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompleted.Should().BeTrue(
            "cancelled gate should not hang");
    }

    // ── SafeDisposeAsync ─────────────────────────────────────────────────────

    [Fact]
    public async Task SafeDisposeAsync_NullManager_DoesNotThrow()
    {
        var (coordinator, _) = CreateCoordinator();

        var act = async () => await coordinator.SafeDisposeAsync(null);
        await act.Should().NotThrowAsync("null manager is a no-op");
    }

    [Fact]
    public async Task SafeDisposeAsync_ManagerDisposeThrows_ExceptionSuppressed()
    {
        var (coordinator, _) = CreateCoordinator();

        var throwingHub = new FakeHubConnectionManager();
        throwingHub.DisposeException = new InvalidOperationException("dispose boom");

        var act = async () => await coordinator.SafeDisposeAsync(throwingHub);
        await act.Should().NotThrowAsync("SafeDisposeAsync must suppress disposal exceptions");
    }

    // ── HandleTerminalClosedAsync: success ───────────────────────────────────

    [Fact]
    public async Task HandleTerminalClosedAsync_SuccessfulReconnect_GateCompleted()
    {
        var (coordinator, _) = CreateCoordinator();

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None);

        // Gate should be completed (reconnect succeeded)
        coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "gate must be complete after successful reconnect");
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_SuccessfulReconnect_InvokesAfterReconnectCallback()
    {
        var callbackFired = false;
        var (coordinator, _) = CreateCoordinator(afterSuccessfulReconnect: () =>
        {
            callbackFired = true;
            return Task.CompletedTask;
        });

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None);

        callbackFired.Should().BeTrue("afterSuccessfulReconnect must be invoked on successful reconnect");
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_SuccessfulReconnect_WiresHandlersOnNewManager()
    {
        IHubConnectionManager? wiredManager = null;
        var newHub = new FakeHubConnectionManager();

        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () => newHub,
            wireHandlers: mgr => wiredManager = mgr);

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None);

        wiredManager.Should().BeSameAs(newHub, "wireHandlers must be called on the newly created manager");
    }

    // ── HandleTerminalClosedAsync: exhaustion ───────────────────────────────

    [Fact]
    public async Task HandleTerminalClosedAsync_AllAttemptsExhausted_CallsStopApplication()
    {
        var stopCalled = false;
        var lifetimeMock = new Mock<IHostApplicationLifetime>();
        lifetimeMock.Setup(l => l.StopApplication()).Callback(() => stopCalled = true);

        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () => new FakeHubConnectionManager { StartException = new InvalidOperationException("fail") },
            lifetime: lifetimeMock.Object);

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None);

        stopCalled.Should().BeTrue("StopApplication must be called after all reconnection attempts fail");
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_AllAttemptsExhausted_GateCompleted()
    {
        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () => new FakeHubConnectionManager { StartException = new InvalidOperationException("fail") });

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None);

        // Gate must be completed so callers don't hang
        coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "gate must be released even after exhaustion");
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_MultipleAttempts_EachCreatesAndDisposesNewManager()
    {
        var createdManagers = new List<FakeHubConnectionManager>();
        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () =>
            {
                var m = new FakeHubConnectionManager { StartException = new InvalidOperationException("fail") };
                createdManagers.Add(m);
                return m;
            });

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 3, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None);

        createdManagers.Should().HaveCount(3, "one manager created per attempt");
        createdManagers.Should().AllSatisfy(m =>
            m.DisposeCallCount.Should().Be(1, "each failed manager must be disposed exactly once"));
    }

    // ── HandleTerminalClosedAsync: cancellation ──────────────────────────────

    [Fact]
    public async Task HandleTerminalClosedAsync_CancellationExitsEarly()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel(); // pre-cancelled

        var stopCalled = false;
        var lifetimeMock = new Mock<IHostApplicationLifetime>();
        lifetimeMock.Setup(l => l.StopApplication()).Callback(() => stopCalled = true);

        var (coordinator, _) = CreateCoordinator(lifetime: lifetimeMock.Object);

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 10, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: cts.Token);

        stopCalled.Should().BeFalse("cancellation before attempts — StopApplication must not be called");
    }

    // ── HandleTerminalClosedAsync: null guard (already disposed) ─────────────

    [Fact]
    public async Task HandleTerminalClosedAsync_AlreadyDisposed_ExitsImmediately()
    {
        var factoryCalls = 0;
        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () => { factoryCalls++; return new FakeHubConnectionManager(); });

        await coordinator.DisposeAsync();

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 5, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None);

        factoryCalls.Should().Be(0, "disposed coordinator (_hubManager == null) must not create new managers");
    }

    // ── HandleTerminalClosedAsync: CAS prevents double-ownership ─────────────

    [Fact]
    public async Task HandleTerminalClosedAsync_ConcurrentDispose_CASPreventsDoubleOwnership()
    {
        // Use a blocker so the reconnect loop reaches the CAS point and then we dispose concurrently.
        // startBlocker holds StartAsync suspended until we signal it.
        // startEntered is signalled by StartFunc the moment it is entered, so DisposeAsync only runs
        // after the background task has provably reached the blocking point — no timing heuristics.
        var startBlocker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var blockingHub = new FakeHubConnectionManager
        {
            StartFunc = _ =>
            {
                startEntered.TrySetResult(true); // signal: we are now inside StartAsync
                return startBlocker.Task.ContinueWith(_ => { });
            }
        };

        var (coordinator, _) = CreateCoordinator(factoryFunc: () => blockingHub);

        // Start terminal-close recovery on a background thread
        var terminalCloseTask = Task.Run(() =>
            coordinator.HandleTerminalClosedAsync(null, maxAttempts: 1,
                delayOverride: _ => TimeSpan.Zero,
                appStoppingToken: CancellationToken.None));

        // Wait until StartFunc has actually been entered before calling DisposeAsync,
        // guaranteeing the CAS race condition is exercised deterministically.
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // Dispose concurrently — sets _hubManager to null, invalidating the CAS
        await coordinator.DisposeAsync();

        // Unblock the reconnect StartAsync — CAS should fail; orphan manager should be disposed
        startBlocker.SetResult(true);

        // Wait for terminal close to complete — must not throw
        var act = async () => await terminalCloseTask;
        await act.Should().NotThrowAsync("CAS failure path must not throw");

        // The blockingHub (orphaned newManager) must have been disposed by SafeDisposeAsync
        blockingHub.DisposeCallCount.Should().Be(1,
            "orphaned manager after CAS failure must be disposed exactly once");
    }

    // ── DisposeAsync ─────────────────────────────────────────────────────────

    [Fact]
    public async Task DisposeAsync_CancelsRegistrationGate()
    {
        var (coordinator, _) = CreateCoordinator();

        coordinator.ResetRegistrationGate(); // gate is now incomplete

        await coordinator.DisposeAsync();

        // WaitForRegistrationAsync should not hang after dispose: the cancelled gate counts as completed
        coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompleted.Should().BeTrue(
            "DisposeAsync must cancel the gate");
    }

    [Fact]
    public async Task DisposeAsync_DisposesInitialHub()
    {
        var (coordinator, initialHub) = CreateCoordinator();

        await coordinator.DisposeAsync();

        initialHub.DisposeCallCount.Should().Be(1, "initial hub must be disposed exactly once");
    }

    [Fact]
    public async Task DisposeAsync_CalledTwice_DisposesHubOnce()
    {
        var (coordinator, initialHub) = CreateCoordinator();

        await coordinator.DisposeAsync();
        await coordinator.DisposeAsync();

        initialHub.DisposeCallCount.Should().Be(1,
            "Interlocked.Exchange guarantees exactly-once disposal even on double DisposeAsync");
    }

    [Fact]
    public async Task DisposeAsync_DoesNotThrow()
    {
        var (coordinator, _) = CreateCoordinator();
        var act = async () => await coordinator.DisposeAsync();
        await act.Should().NotThrowAsync();
    }

    // ── CurrentManager / IsConnected / Connection ───────────────────────────

    [Fact]
    public void CurrentManager_BeforeDispose_ReturnsInitialHub()
    {
        var (coordinator, initialHub) = CreateCoordinator();
        coordinator.CurrentManager.Should().BeSameAs(initialHub);
    }

    [Fact]
    public async Task CurrentManager_AfterDispose_ReturnsNull()
    {
        var (coordinator, _) = CreateCoordinator();
        await coordinator.DisposeAsync();
        coordinator.CurrentManager.Should().BeNull();
    }

    [Fact]
    public async Task Connection_AfterDispose_ThrowsObjectDisposedException()
    {
        var (coordinator, _) = CreateCoordinator();
        await coordinator.DisposeAsync();

        var act = () => _ = coordinator.Connection;
        act.Should().Throw<ObjectDisposedException>();
    }

    // ── Registration gate: repeated reset ────────────────────────────────────

    [Fact]
    public async Task ResetRegistrationGate_WhileIncomplete_KeepsEarlierWaiters()
    {
        var (coordinator, _) = CreateCoordinator();
        coordinator.ResetRegistrationGate();
        var waiter = coordinator.WaitForRegistrationAsync(CancellationToken.None);

        coordinator.ResetRegistrationGate();
        coordinator.CompleteRegistrationGate();

        // Far below the gate's own 30 s timeout, which would release a stranded waiter.
        await waiter.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ── ReRegisterAsync ──────────────────────────────────────────────────────

    [Fact]
    public async Task ReRegisterAsync_NullHook_Throws()
    {
        var (coordinator, _) = CreateCoordinator();

        var act = () => coordinator.ReRegisterAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("onAllAttemptsFailed");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task ReRegisterAsync_SucceedsWithinFourAttempts_OpensGateWithoutCallingTheHook(int failures)
    {
        var script = new RegisterScript((call, _) => call <= failures ? Fail() : Task.CompletedTask);
        var (coordinator, initialHub) = CreateReRegisteringCoordinator(script);
        var hook = new Hook();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        script.Calls.Should().HaveCount(failures + 1)
            .And.OnlyContain(c => ReferenceEquals(c.Manager, initialHub));
        hook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Fact]
    public async Task ReRegisterAsync_FourFailures_CallsTheHookAndLeavesTheGateToIt()
    {
        var script = new RegisterScript((_, _) => Fail());
        var (coordinator, _) = CreateReRegisteringCoordinator(script);
        var hook = new Hook();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        script.Calls.Should().HaveCount(4);
        hook.Calls.Should().Be(1);
        IsGateOpen(coordinator).Should().BeFalse("the hook decides what happens to waiting callers");
    }

    [Fact]
    public async Task ReRegisterAsync_OnlyTheAdditionalAttemptsEndWithTheHost()
    {
        using var shutdown = new CancellationTokenSource();
        var script = new RegisterScript((_, _) => Fail());
        var (coordinator, _) = CreateReRegisteringCoordinator(script, shutdown.Token);

        await coordinator.ReRegisterAsync(new Hook().InvokeAsync).WaitAsync(HangTimeout);

        script.Calls.Select(c => c.Token).Should().Equal(
            CancellationToken.None, shutdown.Token, shutdown.Token, shutdown.Token);
    }

    [Fact]
    public async Task ReRegisterAsync_AttemptCancelledWhileTheHostRuns_CountsAsAFailedAttempt()
    {
        using var shutdown = new CancellationTokenSource();
        var script = new RegisterScript((_, _) => Task.FromException(new TaskCanceledException()));
        var (coordinator, _) = CreateReRegisteringCoordinator(script, shutdown.Token);
        var hook = new Hook();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        script.Calls.Should().HaveCount(4);
        hook.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ReRegisterAsync_NoHubManager_OpensGateWithoutRegistering()
    {
        var script = new RegisterScript((_, _) => Task.CompletedTask);
        var (coordinator, _) = CreateReRegisteringCoordinator(script);
        var hook = new Hook();
        await coordinator.DisposeAsync();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        script.Calls.Should().BeEmpty();
        hook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Fact]
    public async Task ReRegisterAsync_ShutdownDuringDelay_OpensGateWithoutCallingTheHook()
    {
        using var shutdown = new CancellationTokenSource();
        var script = new RegisterScript((_, _) => Fail());
        var (coordinator, _) = CreateReRegisteringCoordinator(script, shutdown.Token);
        coordinator.ExtendedRetryDelay = TimeSpan.FromMinutes(10);
        var hook = new Hook();

        var sequence = coordinator.ReRegisterAsync(hook.InvokeAsync);
        var waiter = coordinator.WaitForRegistrationAsync(CancellationToken.None);
        sequence.IsCompleted.Should().BeFalse();
        waiter.IsCompleted.Should().BeFalse();

        await shutdown.CancelAsync();

        await sequence.WaitAsync(HangTimeout);
        // Asserted on the gate itself: a waiter also ends on the gate's own timeout.
        IsGateOpen(coordinator).Should().BeTrue();
        await waiter.WaitAsync(HangTimeout);
        script.Calls.Should().ContainSingle();
        hook.Calls.Should().Be(0);
    }

    // ── Overlapping recoveries ───────────────────────────────────────────────

    [Fact]
    public async Task ReRegisterAsync_DisposalStartsDuringDelay_RegistersNoMore()
    {
        // The owner cancels the gate first and disposes the hub manager only after it has deregistered.
        var script = new RegisterScript((_, _) => Fail());
        var (coordinator, _) = CreateReRegisteringCoordinator(script);
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(500);
        var hook = new Hook();

        var sequence = coordinator.ReRegisterAsync(hook.InvokeAsync);
        coordinator.CancelRegistrationGate(CancellationToken.None);
        await sequence.WaitAsync(HangTimeout);

        script.Calls.Should().ContainSingle();
        hook.Calls.Should().Be(0);
    }

    [Fact]
    public async Task ReRegisterAsync_NewerCallDuringDelay_TheOlderOneRegistersNoMore()
    {
        var script = new RegisterScript((call, _) => call == 1 ? Fail() : Task.CompletedTask);
        var (coordinator, _) = CreateReRegisteringCoordinator(script);
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(500);

        var older = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        var newer = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        await Task.WhenAll(older, newer).WaitAsync(HangTimeout);

        script.Calls.Should().HaveCount(2, "one attempt each");
    }

    [Fact]
    public async Task ReRegisterAsync_OlderAttemptSucceedsLate_LeavesTheGateToTheNewerCall()
    {
        var first = NewSignal();
        var second = NewSignal();
        var script = new RegisterScript((call, _) => call == 1 ? first.Task : second.Task);
        var (coordinator, _) = CreateReRegisteringCoordinator(script);

        var older = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        var newer = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        first.SetResult();
        await older.WaitAsync(HangTimeout);

        IsGateOpen(coordinator).Should().BeFalse("the newer registration is still running");
        second.SetResult();
        await newer.WaitAsync(HangTimeout);
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Fact]
    public async Task ReRegisterAsync_OlderLastAttemptFailsLate_DoesNotCallItsHook()
    {
        var lastAttemptReached = NewSignal();
        var last = NewSignal();
        var newerAttempt = NewSignal();
        var script = new RegisterScript((call, _) =>
        {
            if (call < 4) return Fail();
            if (call > 4) return newerAttempt.Task;
            lastAttemptReached.SetResult();
            return last.Task;
        });
        var (coordinator, _) = CreateReRegisteringCoordinator(script);
        var olderHook = new Hook();

        var older = coordinator.ReRegisterAsync(olderHook.InvokeAsync);
        await lastAttemptReached.Task.WaitAsync(HangTimeout);
        var newer = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        last.SetException(new HubException("boom"));
        await older.WaitAsync(HangTimeout);

        olderHook.Calls.Should().Be(0);
        newerAttempt.SetResult();
        await newer.WaitAsync(HangTimeout);
    }

    [Fact]
    public async Task ReRegisterAsync_ConnectionReplacedDuringAnAttempt_StopsRetrying()
    {
        // A server abort closes the connection while the re-registration is still trying.
        var first = NewSignal();
        var script = new RegisterScript((call, _) => call == 1 ? first.Task : Task.CompletedTask);
        var factoryCalls = 0;
        var (coordinator, _) = CreateReRegisteringCoordinator(
            script, factoryFunc: () => { factoryCalls++; return new FakeHubConnectionManager(); });
        var hook = new Hook();

        var sequence = coordinator.ReRegisterAsync(hook.InvokeAsync);
        await ReconnectAsync(coordinator);
        first.SetException(new HubException("boom"));
        await sequence.WaitAsync(HangTimeout);

        script.Calls.Should().HaveCount(2, "the failed attempt and the new connection's registration");
        hook.Calls.Should().Be(0);
        factoryCalls.Should().Be(1);
    }

    [Fact]
    public async Task WhileAReconnectRuns_NeitherASecondOneNorAReRegistrationStarts()
    {
        var release = NewSignal();
        var script = new RegisterScript((_, _) => Task.CompletedTask);
        var factoryCalls = 0;
        var (coordinator, _) = CreateReRegisteringCoordinator(script, factoryFunc: () =>
        {
            factoryCalls++;
            return new FakeHubConnectionManager { StartFunc = _ => release.Task };
        });
        var hook = new Hook();

        var first = ReconnectAsync(coordinator);
        ReconnectAsync(coordinator).IsCompletedSuccessfully.Should().BeTrue();
        coordinator.ReRegisterAsync(hook.InvokeAsync).IsCompletedSuccessfully.Should().BeTrue();

        factoryCalls.Should().Be(1);
        script.Calls.Should().BeEmpty();
        hook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeFalse();

        release.SetResult();
        await first.WaitAsync(HangTimeout);
        script.Calls.Should().ContainSingle();
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Fact]
    public async Task AfterAnExhaustedReconnect_TheNextOneRuns()
    {
        var factoryCalls = 0;
        var (coordinator, _) = CreateCoordinator(factoryFunc: () =>
        {
            factoryCalls++;
            return new FakeHubConnectionManager { StartException = new InvalidOperationException("fail") };
        });

        await ReconnectAsync(coordinator);
        await ReconnectAsync(coordinator);

        factoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task WhileTheOldManagerIsDisposed_TheGateIsOpenAndTheNewOneCanRecover()
    {
        var newHub = new FakeHubConnectionManager();
        var script = new RegisterScript((_, _) => Task.CompletedTask);
        var (coordinator, initialHub) = CreateReRegisteringCoordinator(script, factoryFunc: () => newHub);
        var gateOpenDuringDisposal = false;
        var reRegistration = Task.CompletedTask;
        initialHub.OnDisposing = () =>
        {
            gateOpenDuringDisposal = IsGateOpen(coordinator);
            reRegistration = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        };

        await ReconnectAsync(coordinator);
        await reRegistration.WaitAsync(HangTimeout);

        gateOpenDuringDisposal.Should().BeTrue();
        script.Calls.Should().HaveCount(2, "the new connection's registration and the one after its reconnect")
            .And.OnlyContain(c => ReferenceEquals(c.Manager, newHub));
    }

    [Fact]
    public async Task AFinishedReconnect_DoesNotReleaseTheOneStartedAfterIt()
    {
        var release = NewSignal();
        var factoryCalls = 0;
        var (coordinator, initialHub) = CreateCoordinator(factoryFunc: () => ++factoryCalls == 1
            ? new FakeHubConnectionManager()
            : new FakeHubConnectionManager { StartFunc = _ => release.Task });
        var second = Task.CompletedTask;
        initialHub.OnDisposing = () => second = ReconnectAsync(coordinator);

        await ReconnectAsync(coordinator);
        ReconnectAsync(coordinator).IsCompletedSuccessfully.Should().BeTrue("the second reconnect still runs");

        factoryCalls.Should().Be(2);
        release.SetResult();
        await second.WaitAsync(HangTimeout);
    }

    // The new manager's close arrives while its own reconnect still holds the slot, so the recovery that the
    // close starts is dropped. The reconnect has to start it again.
    [Fact]
    public async Task ANewManagerThatClosesBeforeTheSlotIsReleased_IsReplacedInTurn()
    {
        var closing = new FakeHubConnectionManager();
        var healthy = new FakeHubConnectionManager();
        var managers = new Queue<FakeHubConnectionManager>([closing, healthy]);
        var (coordinator, _) = CreateCoordinator(
            factoryFunc: managers.Dequeue,
            wireHandlers: manager => manager.OnClosed += _ => Task.CompletedTask,
            registerAgent: (manager, _) => ReferenceEquals(manager, closing)
                ? closing.SimulateClosedAsync()
                : Task.CompletedTask);

        await ReconnectAsync(coordinator).WaitAsync(HangTimeout);

        coordinator.CurrentManager.Should().BeSameAs(healthy);
        closing.DisposeCallCount.Should().Be(1);
        managers.Should().BeEmpty();
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HandleTerminalClosedAsync_ShutdownOrDisposal_OpensTheGate(bool shutdown)
    {
        var (coordinator, _) = CreateCoordinator();
        if (!shutdown)
            await coordinator.DisposeAsync();

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: new CancellationToken(canceled: shutdown));

        IsGateOpen(coordinator).Should().BeTrue("no caller may stay blocked");
    }

    // ── Helpers: re-registration ─────────────────────────────────────────────

    /// <summary>Only a hang detector: a stalled test host must not fail a test.</summary>
    private static readonly TimeSpan HangTimeout = TimeSpan.FromSeconds(30);

    private static Task Fail() => Task.FromException(new HubException("boom"));

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool IsGateOpen(ConnectionReconnectCoordinator coordinator)
        => coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully;

    private static Task ReconnectAsync(ConnectionReconnectCoordinator coordinator)
        => coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero, appStoppingToken: CancellationToken.None);

    private static (ConnectionReconnectCoordinator Coordinator, FakeHubConnectionManager InitialHub)
        CreateReRegisteringCoordinator(
            RegisterScript script,
            CancellationToken appStopping = default,
            Func<IHubConnectionManager>? factoryFunc = null)
    {
        var lifetimeMock = new Mock<IHostApplicationLifetime>();
        lifetimeMock.Setup(l => l.ApplicationStopping).Returns(appStopping);
        var created = CreateCoordinator(
            factoryFunc: factoryFunc, registerAgent: script.RegisterAsync, lifetime: lifetimeMock.Object);
        created.Coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(1);
        return created;
    }

    /// <summary>A register callback whose n-th call (counted from 1) does what the test says.</summary>
    private sealed class RegisterScript(Func<int, CancellationToken, Task> attempt)
    {
        public List<(IHubConnectionManager Manager, CancellationToken Token)> Calls { get; } = [];

        public Task RegisterAsync(IHubConnectionManager manager, CancellationToken token)
        {
            Calls.Add((manager, token));
            return attempt(Calls.Count, token);
        }
    }

    private sealed class Hook
    {
        public int Calls { get; private set; }

        public Task InvokeAsync()
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
