using AwesomeAssertions;
using Microsoft.Extensions.Hosting;
using Moq;
using static CodingAgent.Agent.UnitTests.ReconnectTestSupport;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="ConnectionReconnectCoordinator"/> in isolation.
/// Verifies:
/// - Registration gate lifecycle (initial state, reset, complete, cancel, blocking behaviour)
/// - SafeDisposeAsync (null manager, exception suppression)
/// - HandleTerminalClosedAsync (success, exhaustion, cancellation, already-disposed null guard, CAS race)
/// - ReRegisterAsync (attempts, tokens, hook, shutdown) and overlapping recoveries
/// - DisposeAsync (gate cancellation, exactly-once hub disposal)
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

    // ── ReRegisterAsync: the attempts ────────────────────────────────────────

    [Fact]
    public async Task ReRegisterAsync_NullHook_Throws()
    {
        var (coordinator, _) = CreateCoordinator();

        var act = () => coordinator.ReRegisterAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("onAllAttemptsFailed");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public async Task ReRegisterAsync_SucceedsWithinFourAttempts_OpensGateWithoutCallingTheHook(int failures)
    {
        var registeredOn = new List<IHubConnectionManager>();
        var (coordinator, initialHub) = CreateCoordinator(registerAgent: (manager, _) =>
        {
            registeredOn.Add(manager);
            return registeredOn.Count <= failures ? Task.FromException(Boom()) : Task.CompletedTask;
        });
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(1);
        var hook = new Hook();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        registeredOn.Should().HaveCount(failures + 1).And.OnlyContain(manager => manager == initialHub);
        hook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Fact]
    public async Task ReRegisterAsync_AllFourAttemptsFail_CallsTheHookOnceAndLeavesTheGateToIt()
    {
        var attempts = 0;
        var (coordinator, _) = CreateCoordinator(registerAgent: (_, _) =>
        {
            attempts++;
            return Task.FromException(Boom());
        });
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(1);
        var hook = new Hook();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        attempts.Should().Be(4);
        hook.Calls.Should().Be(1);
        IsGateOpen(coordinator).Should().BeFalse("the hook decides when the gate opens");
    }

    [Fact]
    public async Task ReRegisterAsync_AdditionalAttempts_WaitForTheExtendedRetryDelay()
    {
        var attempts = 0;
        using var cts = new CancellationTokenSource();
        var (coordinator, _) = CreateCoordinator(
            registerAgent: (_, _) => { attempts++; return Task.FromException(Boom()); },
            lifetime: CreateLifetime(cts.Token));
        coordinator.ExtendedRetryDelay = TimeSpan.FromMinutes(5);
        var hook = new Hook();

        var sequence = coordinator.ReRegisterAsync(hook.InvokeAsync);

        sequence.IsCompleted.Should().BeFalse();
        attempts.Should().Be(1);
        IsGateOpen(coordinator).Should().BeFalse();

        await cts.CancelAsync();
        await sequence.WaitAsync(HangTimeout);

        attempts.Should().Be(1);
        hook.Calls.Should().Be(0, "shutdown ends the sequence quietly");
        IsGateOpen(coordinator).Should().BeTrue("no caller may stay blocked at shutdown");
    }

    [Fact]
    public async Task ReRegisterAsync_FirstAttemptHasNoToken_LaterAttemptsUseApplicationStopping()
    {
        using var cts = new CancellationTokenSource();
        var tokens = new List<CancellationToken>();
        var (coordinator, _) = CreateCoordinator(
            registerAgent: (_, token) => { tokens.Add(token); return Task.FromException(Boom()); },
            lifetime: CreateLifetime(cts.Token));
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(1);

        await coordinator.ReRegisterAsync(new Hook().InvokeAsync).WaitAsync(HangTimeout);

        tokens.Should().Equal(CancellationToken.None, cts.Token, cts.Token, cts.Token);
    }

    [Fact]
    public async Task ReRegisterAsync_CancellationWithoutShutdown_IsAnOrdinaryFailedAttempt()
    {
        // A timed-out hub call surfaces as a cancellation while the application keeps running.
        using var cts = new CancellationTokenSource();
        var attempts = 0;
        var (coordinator, _) = CreateCoordinator(
            registerAgent: (_, _) => { attempts++; return Task.FromException(new TaskCanceledException("timeout")); },
            lifetime: CreateLifetime(cts.Token));
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(1);
        var hook = new Hook();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        attempts.Should().Be(4);
        hook.Calls.Should().Be(1);
    }

    [Fact]
    public async Task ReRegisterAsync_NoHubManager_OpensGateWithoutCallingTheHook()
    {
        var attempts = 0;
        var (coordinator, _) = CreateCoordinator(
            registerAgent: (_, _) => { attempts++; return Task.CompletedTask; });
        await coordinator.DisposeAsync();
        var hook = new Hook();

        await coordinator.ReRegisterAsync(hook.InvokeAsync).WaitAsync(HangTimeout);

        attempts.Should().Be(0);
        hook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeTrue();
    }

    // ── Registration gate: a second reset ────────────────────────────────────

    [Fact]
    public async Task ResetRegistrationGate_WhileClosed_KeepsEarlierWaitersOnTheGate()
    {
        var (coordinator, _) = CreateCoordinator();
        coordinator.ResetRegistrationGate();
        var waiter = coordinator.WaitForRegistrationAsync(CancellationToken.None);

        coordinator.ResetRegistrationGate();
        coordinator.CompleteRegistrationGate();

        // Well below the 30 s after which a stranded waiter gives up by itself.
        await waiter.WaitAsync(TimeSpan.FromSeconds(10));
    }

    // ── HandleTerminalClosedAsync: gate on the early exits ───────────────────

    [Fact]
    public async Task HandleTerminalClosedAsync_ShutdownDuringDelay_OpensGate()
    {
        using var cts = new CancellationTokenSource();
        var (coordinator, _) = CreateCoordinator();

        var loop = coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.FromMinutes(5), appStoppingToken: cts.Token);
        IsGateOpen(coordinator).Should().BeFalse();

        await cts.CancelAsync();
        await loop.WaitAsync(HangTimeout);

        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_AfterDispose_OpensGate()
    {
        var (coordinator, _) = CreateCoordinator();
        await coordinator.DisposeAsync();

        await RunLoopAsync(coordinator).WaitAsync(HangTimeout);

        IsGateOpen(coordinator).Should().BeTrue();
    }

    // ── Overlapping recoveries ───────────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(4)] // the last attempt: its failure must not reach the hook either
    public async Task ReRegisterAsync_SupersededByTerminalLoop_MakesNoFurtherAttemptAndCallsNoHook(int pendingAttempt)
    {
        // A close arrives while an attempt is running, for example because the server aborted the connection.
        var pending = NewSignal();
        var registeredOn = new List<IHubConnectionManager>();
        var newHub = new FakeHubConnectionManager();
        var (coordinator, initialHub) = CreateCoordinator(
            factoryFunc: () => newHub,
            registerAgent: (manager, _) =>
            {
                registeredOn.Add(manager);
                if (manager == newHub) return Task.CompletedTask;
                return registeredOn.Count == pendingAttempt ? pending.Task : Task.FromException(Boom());
            });
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(1);
        var hook = new Hook();

        var sequence = coordinator.ReRegisterAsync(hook.InvokeAsync);
        await WaitUntilAsync(() => registeredOn.Count == pendingAttempt);
        await RunLoopAsync(coordinator).WaitAsync(HangTimeout);
        pending.SetException(Boom());
        await sequence.WaitAsync(HangTimeout);

        registeredOn.Should().Equal([.. Enumerable.Repeat(initialHub, pendingAttempt), (IHubConnectionManager)newHub]);
        hook.Calls.Should().Be(0);
    }

    [Fact]
    public async Task ReRegisterAsync_SupersededByNewerCall_EndsWithoutTouchingTheGate()
    {
        var older = NewSignal();
        var newer = NewSignal();
        var attempts = 0;
        var (coordinator, _) = CreateCoordinator(
            registerAgent: (_, _) => ++attempts == 1 ? older.Task : newer.Task);
        coordinator.ExtendedRetryDelay = TimeSpan.FromMilliseconds(1);
        var olderHook = new Hook();

        var olderSequence = coordinator.ReRegisterAsync(olderHook.InvokeAsync);
        var newerSequence = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        older.SetException(Boom());
        await olderSequence.WaitAsync(HangTimeout);

        attempts.Should().Be(2, "the older sequence makes no further attempt");
        olderHook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeFalse("the newer sequence is still registering");

        newer.SetResult();
        await newerSequence.WaitAsync(HangTimeout);
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReRegisterAsync_SupersededAttemptEnds_LeavesTheGateToTheRunningLoop(bool cancelledByShutdown)
    {
        using var cts = new CancellationTokenSource();
        var firstAttempt = NewSignal();
        var loopStart = NewSignal();
        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () => new FakeHubConnectionManager { StartFunc = _ => loopStart.Task },
            registerAgent: (_, _) => firstAttempt.Task,
            lifetime: CreateLifetime(cts.Token));

        var sequence = coordinator.ReRegisterAsync(new Hook().InvokeAsync);
        var loop = RunLoopAsync(coordinator);
        if (cancelledByShutdown)
        {
            await cts.CancelAsync();
            firstAttempt.SetCanceled(cts.Token);
        }
        else
        {
            firstAttempt.SetResult();
        }
        await sequence.WaitAsync(HangTimeout);

        IsGateOpen(coordinator).Should().BeFalse("the loop has not registered its new connection yet");

        loopStart.SetException(Boom());
        await loop.WaitAsync(HangTimeout);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReRegisterAsync_DisposalDuringDelay_MakesNoFurtherAttemptAndCallsNoHook(bool managerDisposed)
    {
        // The owner of a job agent cancels the gate first and disposes the hub manager later.
        var attempts = 0;
        var (coordinator, _) = CreateCoordinator(
            registerAgent: (_, _) => { attempts++; return Task.FromException(Boom()); });
        coordinator.ExtendedRetryDelay = TimeSpan.FromSeconds(1);
        var hook = new Hook();

        var sequence = coordinator.ReRegisterAsync(hook.InvokeAsync);
        if (managerDisposed)
            await coordinator.DisposeAsync();
        else
            coordinator.CancelRegistrationGate(CancellationToken.None);
        await sequence.WaitAsync(HangTimeout);

        attempts.Should().Be(1);
        hook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeTrue("disposal cancelled the gate, so no caller is blocked");
    }

    [Fact]
    public async Task WhileTerminalLoopRuns_OtherRecoveriesReturnAtOnce()
    {
        var loopStart = NewSignal();
        var factoryCalls = 0;
        var registeredOn = new List<IHubConnectionManager>();
        var newHub = new FakeHubConnectionManager { StartFunc = _ => loopStart.Task };
        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () => { factoryCalls++; return newHub; },
            registerAgent: (manager, _) => { registeredOn.Add(manager); return Task.CompletedTask; });
        var hook = new Hook();

        var loop = RunLoopAsync(coordinator);

        RunLoopAsync(coordinator).IsCompletedSuccessfully.Should().BeTrue("one loop at a time");
        coordinator.ReRegisterAsync(hook.InvokeAsync).IsCompletedSuccessfully.Should().BeTrue();
        registeredOn.Should().BeEmpty("the loop registers its new connection itself");
        IsGateOpen(coordinator).Should().BeFalse();

        loopStart.SetResult();
        await loop.WaitAsync(HangTimeout);

        factoryCalls.Should().Be(1);
        registeredOn.Should().Equal(newHub);
        hook.Calls.Should().Be(0);
        IsGateOpen(coordinator).Should().BeTrue();
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_AfterExhaustedLoop_RunsAgain()
    {
        var factoryCalls = 0;
        var (coordinator, _) = CreateCoordinator(factoryFunc: () =>
        {
            factoryCalls++;
            return new FakeHubConnectionManager { StartException = Boom() };
        });

        await RunLoopAsync(coordinator).WaitAsync(HangTimeout);
        await RunLoopAsync(coordinator).WaitAsync(HangTimeout);

        factoryCalls.Should().Be(2);
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_AfterSuccessfulReconnectCallback_CanReRegister()
    {
        var attempts = 0;
        ConnectionReconnectCoordinator? coordinator = null;
        (coordinator, _) = CreateCoordinator(
            registerAgent: (_, _) => { attempts++; return Task.CompletedTask; },
            afterSuccessfulReconnect: () => coordinator!.ReRegisterAsync(new Hook().InvokeAsync));

        await RunLoopAsync(coordinator!).WaitAsync(HangTimeout);

        attempts.Should().Be(2, "one by the loop, one by the callback");
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_CallbackThrows_KeepsTheRegisteredConnection()
    {
        var factoryCalls = 0;
        var (coordinator, _) = CreateCoordinator(
            factoryFunc: () => { factoryCalls++; return new FakeHubConnectionManager(); },
            afterSuccessfulReconnect: () => Task.FromException(Boom()));

        await coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 3, delayOverride: _ => TimeSpan.Zero,
            appStoppingToken: CancellationToken.None).WaitAsync(HangTimeout);

        factoryCalls.Should().Be(1);
    }

    [Fact]
    public async Task HandleTerminalClosedAsync_WhileOldConnectionIsDisposed_NewRecoveriesRun()
    {
        var disposal = NewSignal();
        var secondStart = NewSignal();
        var factoryCalls = 0;
        var attempts = 0;
        var (coordinator, initialHub) = CreateCoordinator(
            factoryFunc: () => ++factoryCalls == 1
                ? new FakeHubConnectionManager()
                : new FakeHubConnectionManager { StartFunc = _ => secondStart.Task },
            registerAgent: (_, _) => { attempts++; return Task.CompletedTask; });
        initialHub.DisposeGate = disposal.Task;

        var first = RunLoopAsync(coordinator);
        first.IsCompleted.Should().BeFalse("the old connection is still being disposed");
        IsGateOpen(coordinator).Should().BeTrue();

        await coordinator.ReRegisterAsync(new Hook().InvokeAsync).WaitAsync(HangTimeout);
        attempts.Should().Be(2, "the new connection's events are handled again");

        var second = RunLoopAsync(coordinator);
        factoryCalls.Should().Be(2);

        // The first loop ending must not end the second loop's exclusive run.
        disposal.SetResult();
        await first.WaitAsync(HangTimeout);
        RunLoopAsync(coordinator).IsCompletedSuccessfully.Should().BeTrue();
        factoryCalls.Should().Be(2);

        secondStart.SetResult();
        await second.WaitAsync(HangTimeout);
    }

    // ── Helpers for the sections above ───────────────────────────────────────

    private static InvalidOperationException Boom() => new("boom");

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static bool IsGateOpen(ConnectionReconnectCoordinator coordinator)
        => coordinator.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully;

    private static Task RunLoopAsync(ConnectionReconnectCoordinator coordinator)
        => coordinator.HandleTerminalClosedAsync(
            null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero, appStoppingToken: CancellationToken.None);

    private sealed class Hook
    {
        public int Calls { get; private set; }

        public Task InvokeAsync()
        {
            Calls++;
            return Task.CompletedTask;
        }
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
}
