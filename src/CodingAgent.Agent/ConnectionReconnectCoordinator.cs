using CodingAgent.Pipeline.Interfaces;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;

namespace CodingAgent.Agent;

/// <summary>
/// Encapsulates the connection-management mechanisms shared by
/// <see cref="AgentConnectionLifecycle"/> and <see cref="AgentConnectionManager"/>:
/// <list type="bullet">
///   <item>Registration gate (<see cref="WaitForRegistrationAsync"/>, <see cref="ResetRegistrationGate"/>,
///   <see cref="CompleteRegistrationGate"/>, <see cref="CancelRegistrationGate"/>)</item>
///   <item><see cref="ReRegisterAsync"/> — re-registration after an automatic reconnect, with additional attempts</item>
///   <item><see cref="SafeDisposeAsync"/> — suppressed disposal with logging</item>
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
    // - Reset to a new incomplete TCS at the start of every re-registration and terminal-close reconnect,
    //   BEFORE any awaits.
    // - Completed after RegisterAgent succeeds, and when recovery ends without it.
    // - Cancelled in DisposeAsync so waiters are not left hanging at shutdown.
    // Declared volatile so the assignment is immediately visible on all threads.
    private volatile TaskCompletionSource _registrationGate = CreateCompletedGate();

    // Recoveries can overlap: a connection drops again while a re-registration waits, or closes for good
    // during it, or the owner is disposed. The newest one wins: a re-registration ends quietly once the
    // generation moved on. Only one terminal-close reconnect runs at a time, because the server
    // force-disconnects one of two connections registered for the same agent. It holds _activeReconnect.
    private int _recoveryGeneration;
    private object? _activeReconnect;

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

    /// <summary>Wait before each additional re-registration attempt. Settable so tests need not wait.</summary>
    internal TimeSpan ExtendedRetryDelay { get; set; } = TimeSpan.FromSeconds(5);

    // ── Hub manager access ────────────────────────────────────────────────

    /// <summary>
    /// The current hub manager, or <see langword="null"/> after disposal.
    /// Volatile read — always reflects the latest value written by the reconnect loop or <see cref="DisposeAsync"/>.
    /// </summary>
    public IHubConnectionManager? CurrentManager => _hubManager;

    /// <summary>Whether the current hub connection is active.</summary>
    public bool IsConnected => _hubManager?.IsConnected ?? false;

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
    /// Holds callers of <see cref="WaitForRegistrationAsync"/> until the gate is completed or cancelled.
    /// A gate that is still incomplete is kept, so that the next completion releases its waiters too.
    /// Must be called BEFORE any <see langword="await"/> in a recovery so callers that arrive
    /// during it are held.
    /// </summary>
    public void ResetRegistrationGate()
    {
        var gate = _registrationGate;
        if (!gate.Task.IsCompleted)
            return;

        Interlocked.CompareExchange(
            ref _registrationGate, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously), gate);
    }

    /// <summary>Completes the registration gate, unblocking all current waiters.</summary>
    public void CompleteRegistrationGate()
    {
        _registrationGate.TrySetResult();
    }

    /// <summary>
    /// Cancels the registration gate so waiters are released, and ends a running re-registration.
    /// Called on disposal.
    /// </summary>
    public void CancelRegistrationGate(CancellationToken appStopping)
    {
        Interlocked.Increment(ref _recoveryGeneration);
        _registrationGate.TrySetCanceled(appStopping);
    }

    // ── Re-registration after an automatic reconnect ─────────────────────

    /// <summary>
    /// Registers the agent again on the current connection, holding callers of
    /// <see cref="WaitForRegistrationAsync"/> meanwhile. A failed attempt is followed by up to three more,
    /// each after <see cref="ExtendedRetryDelay"/>.
    /// </summary>
    /// <remarks>
    /// The gate is opened on success, on shutdown and when there is no hub manager. When every attempt failed,
    /// <paramref name="onAllAttemptsFailed"/> decides what happens to the gate. While a terminal-close reconnect
    /// runs, the call does nothing, because that reconnect registers the agent. A newer recovery or disposal
    /// ends this one without touching the gate.
    /// </remarks>
    /// <param name="onAllAttemptsFailed">The owner's reaction when the agent could not be registered.</param>
    public async Task ReRegisterAsync(Func<Task> onAllAttemptsFailed)
    {
        ArgumentNullException.ThrowIfNull(onAllAttemptsFailed);

        // Take the generation before looking for a running reconnect: one that starts in between
        // then either supersedes this call or is seen by it.
        var generation = Interlocked.Increment(ref _recoveryGeneration);
        if (Volatile.Read(ref _activeReconnect) is not null)
            return;

        ResetRegistrationGate();
        var appStoppingToken = _lifetime?.ApplicationStopping ?? CancellationToken.None;

        for (var attempt = 0; attempt <= AdditionalRegistrationAttempts; attempt++)
        {
            if (await TryReRegisterAsync(attempt, generation, appStoppingToken))
                return;
        }

        await onAllAttemptsFailed();
    }

    /// <summary>
    /// Runs one attempt; attempt 0 is the immediate one. Returns <see langword="true"/> when the
    /// re-registration is over (registered, shutting down, no hub manager, or superseded) and
    /// <see langword="false"/> to retry.
    /// </summary>
    private async Task<bool> TryReRegisterAsync(int attempt, int generation, CancellationToken appStoppingToken)
    {
        try
        {
            if (attempt > 0)
                await Task.Delay(ExtendedRetryDelay, appStoppingToken);
            if (IsSuperseded(generation))
                return true;

            var manager = _hubManager;
            if (manager is not null)
            {
                // The immediate attempt has no token, so a reconnect during shutdown still registers the agent.
                await _registerAgent(manager, attempt == 0 ? CancellationToken.None : appStoppingToken);
                if (IsSuperseded(generation))
                    return true;
                _logger.Information(
                    "Agent {AgentId} re-registered after reconnection (additional attempt {Attempt})", _agentId, attempt);
            }

            CompleteRegistrationGate();
            return true;
        }
        catch (OperationCanceledException ex) when (appStoppingToken.IsCancellationRequested)
        {
            _logger.Information(ex, "Re-registration cancelled during shutdown for agent {AgentId}", _agentId);
            CompleteRegistrationGate();
            return true;
        }
        catch (Exception ex)
        {
            if (IsSuperseded(generation))
                return true;
            LogFailedRegistration(ex, attempt);
            return false;
        }
    }

    private void LogFailedRegistration(Exception ex, int attempt)
    {
        if (attempt == 0)
            _logger.Error(ex, "Failed to re-register agent {AgentId} after reconnection, starting extended recovery", _agentId);
        else
            _logger.Warning(ex, "Extended re-registration attempt {Attempt}/{Max} failed for agent {AgentId}",
                attempt, AdditionalRegistrationAttempts, _agentId);
    }

    private bool IsSuperseded(int generation) => generation != Volatile.Read(ref _recoveryGeneration);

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
    /// Builds a new connection, registers the agent on it and swaps it in. Runs after a terminal SignalR
    /// close, and for a job agent whose live connection cannot re-register. Uses
    /// <see cref="Interlocked.CompareExchange{T}"/> to atomically transfer ownership of the new manager.
    /// Calls <see cref="IHostApplicationLifetime.StopApplication"/> on exhaustion.
    /// Does nothing while another such reconnect runs.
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
        var reconnect = new object();
        if (Interlocked.CompareExchange(ref _activeReconnect, reconnect, null) is not null)
            return;

        try
        {
            // Supersede a re-registration that is still running: this reconnect registers the agent.
            Interlocked.Increment(ref _recoveryGeneration);

            // Reset the registration gate BEFORE any awaits so callers that land during
            // the recovery window are held until re-registration succeeds.
            ResetRegistrationGate();

            _logger.Warning(error, "Attempting a fresh SignalR connection for agent {AgentId}", _agentId);

            for (var attempt = 1; attempt <= maxAttempts; attempt++)
            {
                // Calculate the jittered delay once so the logged value is the one that is awaited.
                var delay = delayOverride?.Invoke(attempt) ?? ReconnectionHelper.CalculateReconnectionDelay(attempt);
                _logger.Information("Reconnection attempt {Attempt}/{Max} after {Delay:F1}s",
                    attempt, maxAttempts, delay.TotalSeconds);

                if (await TryReconnectAttemptAsync(attempt, delay, reconnect,
                        () => HandleTerminalClosedAsync(null, maxAttempts, delayOverride, appStoppingToken),
                        appStoppingToken))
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
            ReleaseReconnect(reconnect);
        }
    }

    /// <summary>Lets the next reconnect start. Does nothing when <paramref name="reconnect"/> no longer holds the slot.</summary>
    private void ReleaseReconnect(object reconnect) =>
        Interlocked.CompareExchange(ref _activeReconnect, null, reconnect);

    /// <summary>
    /// Runs one reconnection attempt with the already-computed <paramref name="delay"/>.
    /// Returns <see langword="true"/> when the loop should stop (success, already disposed, or
    /// cancellation) and <see langword="false"/> to retry. <paramref name="recoverAgain"/> runs when the new
    /// connection closed before this reconnect released its slot.
    /// </summary>
    private async Task<bool> TryReconnectAttemptAsync(
        int attempt, TimeSpan delay, object reconnect, Func<Task> recoverAgain, CancellationToken appStoppingToken)
    {
        IHubConnectionManager? newManager = null;
        try
        {
            await Task.Delay(delay, appStoppingToken);

            var oldManager = _hubManager;
            if (oldManager is null)
            {
                // Already disposed. This reconnect may have reset the gate after disposal cancelled it.
                CompleteRegistrationGate();
                return true;
            }

            newManager = _factory.Create();
            // A close that arrives while this reconnect holds the slot starts no recovery of its own, so it is
            // noted here. Subscribed before the owner's handlers, so the note exists when they run.
            var closed = false;
            newManager.OnClosed += _ =>
            {
                closed = true;
                return Task.CompletedTask;
            };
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

            // Unwire event handlers from old manager before disposing to prevent
            // stale closures from forwarding events and to release GC references.
            _unwireHandlers?.Invoke(oldManager);

            _logger.Information("Agent {AgentId} reconnected and re-registered on a new connection", _agentId);
            // Unblock waiters now that re-registration succeeded
            CompleteRegistrationGate();
            // The new manager is owned now, so its own events must be able to start the next recovery
            // while the old one is being disposed.
            ReleaseReconnect(reconnect);
            // Read right after the release: a later close starts its recovery through the owner's handlers.
            var closeWasDropped = closed;

            // Dispose old manager after successful swap.
            await SafeDisposeAsync(oldManager);

            if (_afterSuccessfulReconnect is not null)
                await _afterSuccessfulReconnect();

            if (closeWasDropped)
                await recoverAgain();

            return true;
        }
        catch (OperationCanceledException) when (appStoppingToken.IsCancellationRequested)
        {
            if (newManager is not null) _unwireHandlers?.Invoke(newManager);
            await SafeDisposeAsync(newManager);
            // Callers must not stay blocked while the process shuts down.
            CompleteRegistrationGate();
            return true;
        }
        catch (Exception ex)
        {
            if (newManager is not null) _unwireHandlers?.Invoke(newManager);
            await SafeDisposeAsync(newManager);
            _logger.Warning(ex, "Reconnection attempt {Attempt} failed", attempt);
            return false;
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
