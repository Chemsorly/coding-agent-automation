using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Tests for the registration gate in <see cref="AgentConnectionManager"/>.
/// Verifies that:
/// - The gate resets (becomes incomplete) at the start of reconnect/terminal-close.
/// - InvokeAsync waits for registration before proceeding.
/// - RegisterAgent is exempt from the gate (does not await itself — no deadlock).
/// - WaitForRegistrationAsync returns immediately after ConnectAndRegisterAsync succeeds.
/// - Dispose cancels waiters (no hang at shutdown).
/// </summary>
public class AgentConnectionManagerGateTests
{
    private static readonly AgentRegistrationMessage TestRegistration = new()
    {
        AgentId = "gate-agent",
        Hostname = "test-host",
        Labels = [],
        ActiveJob = null
    };

    // ── Gate starts as completed (no blocking before reconnect) ──────────

    [Fact]
    public void WaitForRegistrationAsync_InitialState_ReturnsImmediately()
    {
        // Gate starts completed — no waiting needed before the first reconnect
        var (manager, _) = CreateManager();

        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "gate starts completed — should return immediately");
    }

    [Fact]
    public async Task WaitForRegistrationAsync_AfterGateCompleted_ReturnsImmediately()
    {
        // After reconnect, the gate resets and re-completes. WaitForRegistrationAsync
        // should return quickly after the gate is re-completed.
        var (manager, fakeHub) = CreateManager(connection: new RecordingHubConnection());
        manager.UpdateRegistration(TestRegistration);

        // Trigger HandleReconnectedAsync — resets gate, registers, then TrySetResult
        await fakeHub.SimulateReconnectedAsync("new-conn");

        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "gate is complete after HandleReconnectedAsync — should return immediately");
    }

    // ── Gate is released even when every registration fails ──────────────

    [Fact]
    public async Task WaitForRegistrationAsync_AfterHandleReconnected_ReturnsPromptly()
    {
        var (manager, fakeHub) = CreateManager();
        manager.UpdateRegistration(TestRegistration);
        fakeHub.IsConnected = true; // a connection that is up but cannot register is replaced

        // Trigger HandleReconnectedAsync (registration will fail — InvokeAsync throws on unstarted conn).
        // The attempts and then the reconnect loop run out, which releases the gate so waiters are not stuck.
        await fakeHub.SimulateReconnectedAsync("new-conn");

        // WaitForRegistrationAsync should return at once (gate completed with result/cancelled)
        manager.WaitForRegistrationAsync(CancellationToken.None).IsCompletedSuccessfully.Should().BeTrue(
            "gate should be released after HandleReconnectedAsync regardless of registration outcome");
    }

    // ── Dispose cancels waiters ─────────────────────────────────────────────

    [Fact]
    public async Task WaitForRegistrationAsync_AfterDispose_ReturnsWithoutHanging()
    {
        var (manager, _) = CreateManager();

        // Dispose first — cancels the gate
        await manager.DisposeAsync();

        // WaitForRegistrationAsync should not hang: the cancelled gate counts as completed
        var waitTask = manager.WaitForRegistrationAsync(CancellationToken.None);
        waitTask.IsCompleted.Should().BeTrue("should not hang indefinitely after dispose");

        // OperationCanceledException is acceptable (gate was cancelled) or it may return
        // immediately if the TCS was already set.
        var act = async () => await waitTask;
        await act.Should().NotThrowAsync<ObjectDisposedException>(
            "dispose should not cause ObjectDisposedException on WaitForRegistrationAsync");
    }

    // ── IAgentConnectionManager contract ────────────────────────────────────

    /// <summary>
    /// Verifies the gate actually blocks callers when incomplete (i.e. during a reconnect window)
    /// and unblocks them once the gate is completed.
    /// This replaces the previously tautological test that fast-pathed because the gate starts completed.
    /// </summary>
    [Fact]
    public async Task WaitForRegistrationAsync_WhileGateIsOpen_BlocksUntilGateCompletes()
    {
        // Use a TCS to block StartAsync in the new hub manager created by HandleTerminalClosedAsync.
        // This keeps HandleTerminalClosedAsync alive (and therefore the gate incomplete) long enough
        // to start a concurrent WaitForRegistrationAsync and assert it has not yet returned.
        var startBlocker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Signal fires when StartAsync is actually invoked — avoids a fixed-delay race.
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blockingHub = new FakeHubConnectionManager
        {
            StartFunc = _ =>
            {
                startEntered.TrySetResult(); // notify the test that StartAsync has begun
                return startBlocker.Task.ContinueWith(_ => { }); // blocks until we release it
            }
        };

        var (manager, _) = CreateManager(factoryFunc: () => blockingHub);
        manager.UpdateRegistration(TestRegistration);

        // Start terminal-close recovery on a background thread (it resets the gate synchronously,
        // then blocks inside StartAsync waiting for startBlocker).
        var terminalCloseTask = Task.Run(() =>
            manager.HandleTerminalClosedAsync(null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero));

        // Wait until StartAsync is actually executing (gate is reset and we are inside the blocking call).
        // This replaces the previous fixed Task.Delay(200) which was flaky on loaded CI runners.
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        // WaitForRegistrationAsync should be blocking — gate is still open.
        var waitTask = manager.WaitForRegistrationAsync(CancellationToken.None);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var timeoutTask = Task.Delay(-1, cts.Token);
        var completedEarly = await Task.WhenAny(waitTask, timeoutTask);
        completedEarly.Should().NotBe(waitTask,
            "WaitForRegistrationAsync must block while the registration gate is incomplete");

        // Release the StartAsync blocker — HandleTerminalClosedAsync will complete (gate gets TrySetResult).
        startBlocker.SetResult(true);

        // Now WaitForRegistrationAsync must unblock. The release runs through several thread-pool hops,
        // so the 30s bound is only a hang detector: a stalled test host must not fail the test.
        await waitTask.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        // Await the background task so it doesn't leak into subsequent tests.
        await terminalCloseTask.ContinueWith(_ => { });
    }

    // ── InvokeAsync waits for registration before proceeding ─────────────────

    /// <summary>
    /// Verifies that <see cref="AgentConnectionManager.InvokeAsync"/> waits for the registration
    /// gate before forwarding the action to the hub. A regression removing
    /// <c>await WaitForRegistrationAsync(ct)</c> from InvokeAsync would leave other gate tests green
    /// but allow hub calls to proceed during reconnection, which would be rejected by the orchestrator.
    /// </summary>
    [Fact]
    public async Task InvokeAsync_WhileGateIsOpen_BlocksUntilGateCompletes()
    {
        var startBlocker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        // Signal fires when StartAsync is actually invoked — avoids a fixed-delay race.
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var blockingHub = new FakeHubConnectionManager
        {
            StartFunc = _ =>
            {
                startEntered.TrySetResult(); // notify the test that StartAsync has begun
                return startBlocker.Task.ContinueWith(_ => { }); // blocks until we release it
            }
        };

        var (manager, _) = CreateManager(factoryFunc: () => blockingHub);
        manager.UpdateRegistration(TestRegistration);

        // Start terminal-close recovery — resets the gate synchronously, then blocks in StartAsync
        var terminalCloseTask = Task.Run(() =>
            manager.HandleTerminalClosedAsync(null, maxAttempts: 1, delayOverride: _ => TimeSpan.Zero));

        // Wait until StartAsync is actually executing (gate is reset and we are inside the blocking call).
        // This replaces the previous fixed Task.Delay(200) which was flaky on loaded CI runners.
        await startEntered.Task.WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None);

        // InvokeAsync should block — gate is still open
        var actionCalled = false;
        var invokeTask = manager.InvokeAsync(
            (conn, ct) => { actionCalled = true; return Task.CompletedTask; },
            CancellationToken.None);

        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var timeoutTask = Task.Delay(-1, cts.Token);
        var completedEarly = await Task.WhenAny(invokeTask, timeoutTask);
        completedEarly.Should().NotBe(invokeTask,
            "InvokeAsync must block while the registration gate is incomplete");
        actionCalled.Should().BeFalse("the action must not be called while the gate is open");

        // Release the StartAsync blocker — reconnect completes, gate gets TrySetResult
        startBlocker.SetResult(true);

        // InvokeAsync should now unblock (action may throw since FakeHub isn't started — that's fine).
        // The 30s bound is only a hang detector, as in the test above.
        await invokeTask.ContinueWith(_ => { }).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None); // swallow action failure

        await terminalCloseTask.ContinueWith(_ => { });
    }

    // ── ConnectAndRegisterAsync does not self-deadlock ───────────────────────

    /// <summary>
    /// Verifies that <see cref="AgentConnectionManager.ConnectAndRegisterAsync"/> does not deadlock
    /// by awaiting the registration gate it is about to complete. The gate starts completed, so
    /// <c>InvokeAsync</c>/<c>WaitForRegistrationAsync</c> must not block the call path.
    /// </summary>
    [Fact]
    public void ConnectAndRegisterAsync_CompletesWithoutDeadlock()
    {
        var (manager, _) = CreateManager();

        // FakeHub.StartAsync succeeds; the RegisterAgent InvokeAsync on an unstarted HubConnection
        // will throw — that is expected in tests (no real server). The key assertion is it completes
        // rather than hanging forever. Every step completes synchronously against the fake hub, so a
        // call that awaited the gate it is about to complete would still be pending on return.
        var connectTask = manager.ConnectAndRegisterAsync(TestRegistration, CancellationToken.None);

        connectTask.IsCompleted.Should().BeTrue(
            "ConnectAndRegisterAsync must not deadlock (must not await the gate it completes)");
        _ = connectTask.Exception; // observe the expected connect/register failure
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static (AgentConnectionManager Manager, FakeHubConnectionManager FakeHub) CreateManager(
        Func<IHubConnectionManager>? factoryFunc = null,
        HubConnection? connection = null)
    {
        var fakeHub = connection is null ? new FakeHubConnectionManager() : new FakeHubConnectionManager(connection);
        var factory = new FakeHubConnectionManagerFactory(factoryFunc ?? (() => new FakeHubConnectionManager()));

        var manager = new AgentConnectionManager(
            fakeHub,
            factory,
            new AgentId("gate-agent"),
            Mock.Of<Serilog.ILogger>())
        {
            // Registration on the fakes' unstarted connection always fails, so a reconnect runs all
            // attempts and then the reconnect loop: no real waits for either.
            ExtendedRetryDelay = TimeSpan.FromMilliseconds(1),
            ReconnectDelayOverride = _ => TimeSpan.Zero
        };

        return (manager, fakeHub);
    }
}
