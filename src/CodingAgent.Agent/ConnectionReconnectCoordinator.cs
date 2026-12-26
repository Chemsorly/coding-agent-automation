using CodingAgent.Pipeline.Interfaces;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.Agent;

/// <summary>
/// Encapsulates the four connection-management mechanisms that were previously duplicated
/// between <see cref="AgentConnectionLifecycle"/> and <see cref="AgentConnectionManager"/>:
/// <list type="bullet">
///   <item>Registration gate (<see cref="WaitForRegistrationAsync"/>, <see cref="ResetRegistrationGate"/>,
///   <see cref="CompleteRegistrationGate"/>, <see cref="CancelRegistrationGate"/>)</item>
///   <item><see cref="SafeDisposeAsync"/> — suppressed disposal with logging</item>
///   <item><see cref="ReRegisterAsync"/> — re-registration attempts after an automatic reconnect</item>
///   <item><see cref="HandleTerminalClosedAsync"/> — reconnect loop with
///   <see cref="Interlocked.CompareExchange{T}"/> ownership transfer</item>
/// </list>
/// </summary>
/// <remarks>
/// <para>
/// This class is <see langword="internal"/> and not DI-registered. Each outer class
/// (<see cref="AgentConnectionLifecycle"/>, <see cref="AgentConnectionManager"/>) constructs
/// one instance in its own constructor.
/// </para>
/// <para>
/// Recoveries can overlap (a close or a second reconnect during the attempts, disposal). Each new one takes
/// a generation, which ends a re-registration that is still running, and only one terminal-close loop runs
/// at a time: two would register two connections, and the server would force-disconnect one of them.
/// </para>
/// <para>
/// The volatile <c>_hubManager</c> field lives here so the <c>Interlocked</c> operations
/// (CompareExchange in the reconnect loop, Exchange in DisposeAsync) have a stable ref target.
/// Outer classes access the current manager only through <see cref="CurrentManager"/>,
/// <see cref="IsConnected"/>, and <see cref="Connection"/>.
/// </para>
/// </remarks>
internal sealed class ConnectionReconnectCoordinator : IAsyncDisposable
{
    private const int AdditionalRegistrationAttempts = 3;

    private volatile IHubConnectionManager? _hubManager;
    private int _generation;
    private object? _terminalLoop; // identifies the running terminal-close loop; null when none runs
    private readonly string _agentId;
    private readonly IHubConnectionManagerFactory _factory;
    private readonly Serilog.ILogger _logger;
    private readonly IHostApplicationLifetime? _lifetime;
    private readonly Action<IHubConnectionManager> _wireHandlers;
    private readonly Action<IHubConnectionManager>? _unwireHandlers;
    private readonly Func<IHubConnectionManager, CancellationToken, Task> _registerAgent;
    private readonly Func<Task>? _afterSuccessfulReconnect;

    // Registration gate:
    // - Starts as completed (no blocking on first use before any reconnect occurs).
    // - Reset to a new incomplete TCS at the start of every recovery BEFORE any awaits, unless it is still incomplete.
    // - Completed after RegisterAgent succeeds.
    // - Cancelled in DisposeAsync so waiters are not left hanging at shutdown.
    // Declared volatile so the assignment is immediately visible on all threads.
    private volatile TaskCompletionSource _registrationGate = CreateCompletedGate();

    /// <summary>
    /// Initialises the coordinator.
    /// </summary>
    /// <param name="initialHubManager">
    ///   The hub manager created before the coordinator (owned by the outer class constructor).
    ///   Ownership transfers here; the coordinator disposes it via <see cref="DisposeAsync"/>.
    /// </param>
    /// <param name="agentId">Agent identifier for logging.</param>
    /// <param name="factory">Factory used to create replacement managers in the reconnect loop.</param>
    /// <param name="logger">Serilog logger.</param>
    /// <param name="lifetime">
    ///   Optional host lifetime for <see cref="IHostApplicationLifetime.StopApplication"/> on exhaustion
    ///   and <see cref="IHostApplicationLifetime.ApplicationStopping"/> for gate cancellation.
    ///   May be <see langword="null"/> in test contexts that run without a host.
    /// </param>
    /// <param name="callbacks">
    ///   The owner-specific delegates run during reconnection (see <see cref="ReconnectCallbacks"/>).
    /// </param>
    public ConnectionReconnectCoordinator(
        IHubConnectionManager initialHubManager,
        string agentId,
        IHubConnectionManagerFactory factory,
        Serilog.ILogger logger,
        IHostApplicationLifetime? lifetime,
        ReconnectCallbacks callbacks)
    {
        ArgumentNullException.ThrowIfNull(initialHubManager);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(callbacks);
        ArgumentNullException.ThrowIfNull(callbacks.WireHandlers);
        ArgumentNullException.ThrowIfNull(callbacks.RegisterAgent);

        _hubManager = initialHubManager;
        _agentId = agentId;
        _factory = factory;
        _logger = logger;
        _lifetime = lifetime;
        _wireHandlers = callbacks.WireHandlers;
        _unwireHandlers = callbacks.UnwireHandlers;
        _registerAgent = callbacks.RegisterAgent;
        _afterSuccessfulReconnect = callbacks.AfterSuccessfulReconnect;
    }

    // ── Hub manager access ────────────────────────────────────────────────

    /// <summary>
    /// The current hub manager, or <see langword="null"/> after disposal.
    /// Volatile read — always reflects the latest value written by the reconnect loop or <see cref="DisposeAsync"/>.
    /// </summary>
    public IHubConnectionManager? CurrentManager => _hubManager;

    /// <summary>Whether the current hub connection is active.</summary>
    public bool IsConnected => _hubManager?.IsConnected ?? false;

    /// <summary>Pause before each additional attempt of <see cref="ReRegisterAsync"/>.</summary>
    internal TimeSpan ExtendedRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The underlying <see cref="HubConnection"/> for direct hub invocations.
    /// Throws <see cref="ObjectDisposedException"/> if the coordinator has been disposed.
    /// </summary>
    public HubConnection Connection => _hubManager?.Connection
        ?? throw new ObjectDisposedException(nameof(ConnectionReconnectCoordinator));

    // ── Registration gate ────────────────────────────────────────────────

    /// <summary>
    /// Waits until the agent's registration with the orchestrator is complete.
    /// Returns immediately if already registered.
    /// Blocks callers during the reconnect-race window (from reconnect until
    /// <c>RegisterAgent</c> succeeds) so hub invocations are not rejected.
    /// </summary>
    public async Task WaitForRegistrationAsync(CancellationToken ct)
    {
        var gate = _registrationGate;
        if (gate.Task.IsCompleted)
            return;

        await ReconnectionHelper.WaitWithTimeoutAsync(gate.Task, _agentId, _logger, ct);
    }

    /// <summary>
    /// Closes the registration gate. A gate that is still closed is kept, so that a second recovery does
    /// not strand the callers already waiting on it.
    /// Must be called BEFORE any <see langword="await"/> in a recovery so callers
    /// that arrive during the reconnect window are held.
    /// </summary>
    public void ResetRegistrationGate()
    {
        var gate = _registrationGate;
        if (!gate.Task.IsCompleted)
            return;

        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.CompareExchange(ref _registrationGate, closed, gate);
    }

    /// <summary>Completes the registration gate, unblocking all current waiters.</summary>
    public void CompleteRegistrationGate()
    {
        _registrationGate.TrySetResult();
    }

    /// <summary>
    /// Cancels the registration gate so waiters receive <see cref="OperationCanceledException"/>, and ends a
    /// running re-registration. Called on disposal.
    /// </summary>
    public void CancelRegistrationGate(CancellationToken appStopping)
    {
        Interlocked.Increment(ref _generation);
        _registrationGate.TrySetCanceled(appStopping);
    }

    // ── Re-registration after a reconnect ────────────────────────────────

    /// <summary>
    /// Registers the agent again on the current connection after an automatic SignalR reconnect: one attempt,
    /// then up to three more with <see cref="ExtendedRetryDelay"/> before each. The registration gate is closed
    /// until an attempt succeeds. Shutdown opens it and ends quietly.
    /// </summary>
    /// <remarks>
    /// Returns at once while a terminal-close loop runs, because that loop registers its new connection itself.
    /// A newer call, a terminal-close loop or disposal supersedes a running sequence, which then ends without
    /// touching the gate and without calling the hook.
    /// </remarks>
    /// <param name="onAllAttemptsFailed">
    ///   Called when the last attempt failed. The gate is still closed then: the hook opens it, starts a
    ///   recovery that does, or leaves it to one that is still to come.
    /// </param>
    public async Task ReRegisterAsync(Func<Task> onAllAttemptsFailed)
    {
        ArgumentNullException.ThrowIfNull(onAllAttemptsFailed);

        // Taken before the check, so that a loop that starts right after the check supersedes this sequence.
        var generation = Interlocked.Increment(ref _generation);
        if (Volatile.Read(ref _terminalLoop) is not null)
            return;

        // Before any await, so callers that arrive during the reconnect window are held.
        ResetRegistrationGate();

        var stopping = _lifetime?.ApplicationStopping ?? CancellationToken.None;
        for (var attempt = 0; attempt <= AdditionalRegistrationAttempts; attempt++)
        {
            if (await TryRegisterAsync(attempt, generation, stopping))
                return;
        }

        await onAllAttemptsFailed();
    }

    /// <summary>
    /// Runs one registration attempt; <paramref name="attempt"/> 0 is the first one, without a delay.
    /// Returns <see langword="true"/> when the sequence is over (registered, superseded, no connection, or
    /// shutdown) and <see langword="false"/> after a failed attempt.
    /// </summary>
    private async Task<bool> TryRegisterAsync(int attempt, int generation, CancellationToken stopping)
    {
        try
        {
            if (attempt > 0)
            {
                await Task.Delay(ExtendedRetryDelay, stopping);
                if (IsSuperseded(generation)) return true;
            }

            var manager = _hubManager;
            if (manager is not null)
            {
                // The first attempt has no token: a reconnect handler has none, and registration must proceed.
                await _registerAgent(manager, attempt == 0 ? CancellationToken.None : stopping);
                if (IsSuperseded(generation)) return true;
                LogReRegistered(attempt);
            }

            CompleteRegistrationGate();
            return true;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            _logger.Information("Extended re-registration cancelled during shutdown for agent {AgentId}", _agentId); // NOSONAR S6667 — expected shutdown cancellation; the message says so
            // NOTE [WARNING]: Consider TrySetCanceled() here instead of TrySetResult() to
            // accurately signal waiters that registration did not complete due to shutdown.
            // Using TrySetResult() suggests success to callers, which may then attempt hub
            // invocations on a shutting-down connection. (Correctness Review)
            // Release waiters on cancellation so they don't hang at shutdown
            if (!IsSuperseded(generation))
                CompleteRegistrationGate();
            return true;
        }
        catch (Exception ex)
        {
            LogAttemptFailed(attempt, ex);
            return IsSuperseded(generation);
        }
    }

    private void LogReRegistered(int attempt)
    {
        if (attempt == 0)
            _logger.Information("Agent {AgentId} re-registered after reconnection", _agentId);
        else
            _logger.Information("Agent {AgentId} re-registered on extended attempt {Attempt}", _agentId, attempt);
    }

    private void LogAttemptFailed(int attempt, Exception ex)
    {
        if (attempt == 0)
            _logger.Error(ex, "Failed to re-register agent {AgentId} after initial retry pipeline, starting extended recovery", _agentId);
        else
            _logger.Warning(ex, "Extended re-registration attempt {Attempt}/{Max} failed for agent {AgentId}", attempt, AdditionalRegistrationAttempts, _agentId);
    }

    private bool IsSuperseded(int generation) => Volatile.Read(ref _generation) != generation;

    // ── SafeDisposeAsync ─────────────────────────────────────────────────

    /// <summary>
    /// Disposes <paramref name="manager"/>, suppressing and logging any exception.
    /// No-ops when <paramref name="manager"/> is <see langword="null"/>.
    /// </summary>
    public async ValueTask SafeDisposeAsync(IHubConnectionManager? manager)
    {
        if (manager is null) return;
        try
        {
            await manager.DisposeAsync();
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Exception during HubConnectionManager disposal (suppressed)");
        }
    }

    // ── Terminal-close reconnect loop ────────────────────────────────────

    /// <summary>
    /// Replaces the hub connection with a new one and registers the agent on it, after a terminal SignalR close
    /// or when registering on the current connection keeps failing.
    /// Uses <see cref="Interlocked.CompareExchange{T}"/> to atomically transfer ownership
    /// of the new manager. Calls <see cref="IHostApplicationLifetime.StopApplication"/> on exhaustion.
    /// Returns at once while another call runs. The registration gate is open when the loop ends.
    /// </summary>
    /// <param name="error">The exception that triggered the close, if any.</param>
    /// <param name="maxAttempts">Maximum reconnection attempts before giving up.</param>
    /// <param name="delayOverride">
    ///   Test seam: overrides <see cref="ReconnectionHelper.CalculateReconnectionDelay"/> per attempt.
    ///   Pass <see langword="null"/> in production.
    /// </param>
    /// <param name="appStoppingToken">
    ///   Used for <c>Task.Delay</c> and cancellation detection.
    ///   Outer class passes <c>_hostApplicationLifetime.ApplicationStopping</c> (lifecycle) or
    ///   <c>_lifetime?.ApplicationStopping ?? CancellationToken.None</c> (manager).
    /// </param>
    public async Task HandleTerminalClosedAsync(
        Exception? error,
        int maxAttempts,
        Func<int, TimeSpan>? delayOverride,
        CancellationToken appStoppingToken)
    {
        var loop = new object();
        if (Interlocked.CompareExchange(ref _terminalLoop, loop, null) is not null)
            return;

        try
        {
            // Ends a re-registration that is still running: this loop registers the new connection.
            Interlocked.Increment(ref _generation);

            // Reset the registration gate BEFORE any awaits so callers that land during
            // the recovery window are held until re-registration succeeds.
            ResetRegistrationGate();

            _logger.Warning(error, "Replacing the SignalR connection, attempting fresh reconnection");

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                // Calculate the jittered delay once so the logged value is the one that is awaited.
                var delay = delayOverride?.Invoke(attempt) ?? ReconnectionHelper.CalculateReconnectionDelay(attempt);
                _logger.Information("Reconnection attempt {Attempt}/{Max} after {Delay:F1}s",
                    attempt, maxAttempts, delay.TotalSeconds);

                if (await TryReconnectAttemptAsync(attempt, delay, loop, appStoppingToken))
                    return;
            }

            _logger.Error("All {MaxAttempts} reconnection attempts exhausted, shutting down agent", maxAttempts);
            // NOTE [WARNING]: Consider TrySetCanceled() here instead of TrySetResult() so that callers
            // unblocked by the gate know the connection is terminal rather than "registered". Using
            // TrySetResult() allows callers to proceed into hub invocations on a dead connection,
            // generating noisy errors before shutdown completes. (Correctness Review)
            // Complete the gate so callers don't hang forever when giving up
            CompleteRegistrationGate();
            _lifetime?.StopApplication();
        }
        finally
        {
            EndTerminalLoop(loop);
        }
    }

    /// <summary>Lets the next loop run, unless <paramref name="loop"/> has already ended.</summary>
    private void EndTerminalLoop(object loop) => Interlocked.CompareExchange(ref _terminalLoop, null, loop);

    /// <summary>
    /// Runs one reconnection attempt with the already-computed <paramref name="delay"/>.
    /// Returns <see langword="true"/> when the loop should stop (success, already disposed, or
    /// cancellation) and <see langword="false"/> to retry.
    /// </summary>
    private async Task<bool> TryReconnectAttemptAsync(int attempt, TimeSpan delay, object loop, CancellationToken appStoppingToken)
    {
        IHubConnectionManager? newManager = null;
        var transferred = false;
        try
        {
            await Task.Delay(delay, appStoppingToken);

            var oldManager = _hubManager;
            if (oldManager is null)
            {
                // Already disposed. This loop closed the gate again after the disposal had cancelled it.
                CompleteRegistrationGate();
                return true;
            }

            newManager = _factory.Create();
            _wireHandlers(newManager);
            await newManager.StartAsync(appStoppingToken);

            // Register BEFORE transferring ownership — if registration fails,
            // newManager is still non-null and the catch block disposes it correctly.
            await _registerAgent(newManager, appStoppingToken);

            // CAS: atomically transfer ownership.
            // If DisposeAsync ran concurrently and exchanged _hubManager to null,
            // oldManager will no longer match — the CAS fails and we dispose the orphan.
            if (!TryTransferOwnership(newManager, oldManager))
            {
                // Concurrent DisposeAsync won the CAS. Unwire newManager before disposing so its
                // OnClosed delegate cannot trigger a spurious HandleTerminalClosedAsync.
                _unwireHandlers?.Invoke(newManager);
                await SafeDisposeAsync(newManager);
                newManager = null;
                // Gate was already cancelled by DisposeAsync — leave it as-is
                return true;
            }
            newManager = null; // Ownership transferred — skip disposal in catch
            transferred = true;

            // Unwire event handlers from old manager before disposing to prevent
            // stale closures from forwarding events and to release GC references.
            _unwireHandlers?.Invoke(oldManager);

            _logger.Information("Agent {AgentId} reconnected and re-registered on a new connection", _agentId);
            // Unblock waiters now that re-registration succeeded
            CompleteRegistrationGate();
            // The new connection is in place: handle its events again.
            EndTerminalLoop(loop);

            // Dispose old manager after successful swap.
            await SafeDisposeAsync(oldManager);

            if (_afterSuccessfulReconnect is not null)
                await _afterSuccessfulReconnect();

            return true;
        }
        catch (OperationCanceledException) when (appStoppingToken.IsCancellationRequested)
        {
            if (newManager is not null) _unwireHandlers?.Invoke(newManager);
            await SafeDisposeAsync(newManager);
            // No registration follows during shutdown, so release the waiters.
            CompleteRegistrationGate();
            return true;
        }
        catch (Exception ex)
        {
            if (newManager is not null) _unwireHandlers?.Invoke(newManager);
            await SafeDisposeAsync(newManager);
            _logger.Warning(ex, "Reconnection attempt {Attempt} failed", attempt);
            // After the swap the new connection is registered: another attempt would only replace it.
            return transferred;
        }
    }

    /// <summary>Atomically transfers ownership of the hub manager if it still matches.</summary>
    private bool TryTransferOwnership(IHubConnectionManager newManager, IHubConnectionManager oldManager)
    {
#pragma warning disable 0420 // volatile field passed by ref to Interlocked — safe by design
        return Interlocked.CompareExchange(ref _hubManager, newManager, oldManager) == oldManager;
#pragma warning restore 0420
    }

    // ── IAsyncDisposable ─────────────────────────────────────────────────

    /// <summary>
    /// Cancels the registration gate (so waiters are not left hanging) and atomically
    /// disposes the underlying <see cref="IHubConnectionManager"/> exactly once via
    /// <see cref="Interlocked.Exchange{T}"/>.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        CancelRegistrationGate(_lifetime?.ApplicationStopping ?? CancellationToken.None);

#pragma warning disable 0420 // volatile field passed by ref to Interlocked — safe by design
        var manager = Interlocked.Exchange(ref _hubManager, null);
#pragma warning restore 0420
        if (manager is null) return;
        _unwireHandlers?.Invoke(manager);
        await SafeDisposeAsync(manager);
    }

    // ── Private helpers ──────────────────────────────────────────────────

    private static TaskCompletionSource CreateCompletedGate()
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        tcs.SetResult();
        return tcs;
    }
}

/// <summary>
/// The owner-specific delegates a <see cref="ConnectionReconnectCoordinator"/> runs while reconnecting.
/// </summary>
/// <param name="WireHandlers">
///   Delegate called on every new <see cref="IHubConnectionManager"/> created during reconnection.
///   Each outer class supplies its own <c>WireEventHandlers</c> method since the event sets differ.
/// </param>
/// <param name="RegisterAgent">
///   Delegate that performs the <c>RegisterAgent</c> hub invocation on a given manager.
///   Accepts a <see cref="CancellationToken"/> and may apply Polly resilience internally.
/// </param>
/// <param name="AfterSuccessfulReconnect">
///   Optional callback invoked after a successful reconnect and re-registration.
///   <see cref="AgentConnectionLifecycle"/> passes <see langword="null"/> (chat pods no longer need a drain step);
///   <see cref="AgentConnectionManager"/> passes <see langword="null"/>.
/// </param>
/// <param name="UnwireHandlers">
///   Optional delegate called on the old <see cref="IHubConnectionManager"/> immediately before
///   <see cref="ConnectionReconnectCoordinator.SafeDisposeAsync"/> disposes it. Removes all event
///   subscriptions added by <see cref="WireHandlers"/> so that disposed managers do not retain
///   delegate closures that reference the outer lifecycle object.
/// </param>
internal sealed record ReconnectCallbacks(
    Action<IHubConnectionManager> WireHandlers,
    Func<IHubConnectionManager, CancellationToken, Task> RegisterAgent,
    Func<Task>? AfterSuccessfulReconnect = null,
    Action<IHubConnectionManager>? UnwireHandlers = null);
