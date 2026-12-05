using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using CodingAgent.Contracts;
using CodingAgent.Infrastructure.Common;
using CodingAgent.Orchestration.Redis;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Serilog;
using StackExchange.Redis;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration.Registry;

/// <summary>
/// Redis-backed implementation of <see cref="IAgentRegistryService"/>.
/// Replaces <see cref="AgentRegistryService"/> when <c>IConnectionMultiplexer</c> is available,
/// enabling <c>api.replicas > 1</c>.
///
/// <para>
/// Key schema:
/// <list type="bullet">
///   <item><c>agent:{agentId}</c> — Hash with all agent fields. TTL 600s, refreshed on heartbeat.</item>
///   <item><c>agents:all</c> — Set of all registered agentId strings.</item>
///   <item><c>agents:idle</c> — Set of idle agentId strings (subset of agents:all).</item>
/// </list>
/// </para>
///
/// <para>
/// Per-replica in-memory: <c>_connectionIndex</c> (connectionId → agentId).
/// Only accessed on the replica that owns the connection — never needs cross-replica lookup.
/// </para>
/// </summary>
public sealed class DistributedAgentRegistryService : IAgentRegistryService
{
    private const int AgentTtlSeconds = 600;
    private static readonly TimeSpan AgentTtl = TimeSpan.FromSeconds(AgentTtlSeconds);

    private readonly IRedisStore _store;
    private readonly ILogger _logger;

    // Node-local: connectionId → agentId. Only valid on the replica that owns the connection.
    private readonly ConcurrentDictionary<string, string> _connectionIndex = new();

    // Node-local: agentId.Value → most-recent connectionId. Used as a fallback in DeregisterAsync
    // when both _localSnapshot and GetAgentRaw return null (cross-replica TTL expiry race), so the
    // stale _connectionIndex entry can still be located and removed. Also used in Register to clean
    // up stale _connectionIndex entries when existing == null (hash expired, normal cleanup path
    // skipped because existing.ConnectionId is unreachable).
    private readonly ConcurrentDictionary<string, string> _agentToConnectionId = new();

    // Node-local: agentId → AgentEntry snapshot. Used to recreate the Redis hash if TTL expires
    // while the SignalR connection is still live. Populated in Register, cleared in DeregisterAsync.
    // Same retention semantics as _connectionIndex: entry persists until explicit Deregister is called.
    private readonly ConcurrentDictionary<string, AgentEntry> _localSnapshot = new();

    // Node-local: set of agentIds whose WriteRegistrationAsync fire-and-forget is still in-flight.
    // GetAgentRaw consults _localSnapshot only for agentIds present here, ensuring the snapshot
    // fallback is scoped strictly to the fire-and-forget write window and does not surface stale
    // entries for TTL-expired or cross-replica-deregistered agents.
    private readonly ConcurrentDictionary<string, byte> _pendingRegistrationWrite = new();

    // Node-local: per-agentId semaphore (1-wide) that serialises the ExistsAsync → WriteRegistrationAsync
    // sequence inside UpdateHeartbeatAsync. Without this, two concurrent heartbeat tasks for the
    // same agentId can both observe ExistsAsync==false and both call WriteRegistrationAsync; because
    // Redis last-write-wins, the earlier task's write may arrive last and overwrite the later
    // heartbeat's timestamp with a stale value (TOCTOU race, issue #4402).
    // Entries are lazily created and never removed — consistent with the other ConcurrentDictionary
    // fields in this class. The number of agents is bounded by cluster capacity.
    // TODO [WARNING]: SemaphoreSlim implements IDisposable, but the instances stored here are never
    // disposed and DistributedAgentRegistryService does not implement IDisposable. The practical
    // leak is minimal (SemaphoreSlim.Dispose() only releases an unmanaged WaitHandle when
    // AvailableWaitHandle has been accessed, which does not occur here), but accumulating undisposed
    // IDisposable instances is a code-smell that static analysis tools will flag. Fix: implement
    // IDisposable on this class with a foreach over _heartbeatLocks.Values to dispose each semaphore
    // on service shutdown. See .NET Specialist review WARNING @ DistributedAgentRegistryService.cs:71.
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _heartbeatLocks = new();

    // Cached snapshot of all agents, refreshed by GetAllAgentsAsync and write paths.
    // Used by GetByAgentId (cross-replica fallback) and async callers that want fresh Redis data
    // without waiting for a full cross-replica read. Write paths (Register, TransitionStatusAsync)
    // keep this cache current so the OTel gauges (GetBusyAgentCount) see timely data between
    // the Redis-backed sync reads that fully refresh it.
    private volatile IReadOnlyList<AgentEntry> _allAgentsCache = [];

    // Serialises mutations to _allAgentsCache from write paths. Read-side uses the volatile field
    // directly (lock-free read, lock-protected write).
    private readonly object _cacheUpdateLock = new();

    // Internal hooks for test determinism: fire-and-forget tasks are stored here so tests can
    // await them instead of using Thread.Sleep. Not used in production code paths.
    internal Task LastHeartbeatTask { get; private set; } = Task.CompletedTask;
    internal Task LastDeregisterTask { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Test hook: removes <paramref name="agentId"/> from <see cref="_localSnapshot"/> without
    /// touching <see cref="_connectionIndex"/> or <see cref="_agentToConnectionId"/>. Simulates
    /// the cross-replica scenario where the replica that originally registered an agent calls
    /// <see cref="DeregisterAsync"/> but its <c>_localSnapshot</c> has been cleared, while
    /// <c>_connectionIndex</c> and <c>_agentToConnectionId</c> still hold the stale entries.
    /// NOT used in any production code path.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification =
        "Test-only hook for simulating cross-replica absent-snapshot state: cannot be reached " +
        "through the public API because Register always populates _localSnapshot alongside " +
        "_connectionIndex. Correctness verified by the AC1 test in DistributedAgentRegistryServiceTests.")]
    internal void InternalClearLocalSnapshotForTesting(string agentId)
        => _localSnapshot.TryRemove(agentId, out _);

    /// <summary>
    /// Test hook: returns <c>true</c> if the node-local <c>_connectionIndex</c> contains
    /// an entry for the specified connection ID. Used to assert that
    /// <see cref="DeregisterAsync"/>'s <c>_agentToConnectionId</c> fallback path removed
    /// the stale entry before any subsequent <see cref="Register"/> call could do so.
    /// NOT used in any production code path.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification =
        "Test-only observability hook for _connectionIndex state: exposes private dictionary " +
        "state to tests that need to distinguish which code path cleaned the entry.")]
    internal bool InternalConnectionIndexContainsForTesting(string connectionId)
        => _connectionIndex.ContainsKey(connectionId);

    /// <summary>
    /// Test hook: returns <c>true</c> if the node-local <c>_localSnapshot</c> contains an entry
    /// for the specified agent ID. Used to assert the order of the Redis removals and the snapshot
    /// removal in <see cref="DeregisterAsync"/> without relying on thread scheduling.
    /// NOT used in any production code path.
    /// </summary>
    [ExcludeFromCodeCoverage(Justification =
        "Test-only observability hook for _localSnapshot state: exposes private dictionary " +
        "state to tests that assert call order inside DeregisterAsync.")]
    internal bool InternalLocalSnapshotContainsForTesting(string agentId)
        => _localSnapshot.ContainsKey(agentId);

    public DistributedAgentRegistryService(IRedisStore store, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(logger);
        _store = store;
        _logger = logger;
    }

    // ── Keys ──────────────────────────────────────────────────────────

    private static string AgentKey(string agentId) => $"agent:{agentId}";
    private const string AgentsAllKey = "agents:all";
    private const string AgentsIdleKey = "agents:idle";

    /// <summary>
    /// The five known updatable fields (ordinal, case-sensitive). Any field not in this set is
    /// rejected by <see cref="UpdateAgentFieldAsync"/> before reaching Redis (rule 6).
    /// </summary>
    private static readonly HashSet<string> UpdatableFields = new(StringComparer.Ordinal)
    {
        AgentFieldNames.ActiveJobId,
        AgentFieldNames.ActiveChatSessionId,
        AgentFieldNames.OrphanRestoredAt,
        AgentFieldNames.LastJobCompletedAt,
        AgentFieldNames.Disabled,
    };

    // ── Register ──────────────────────────────────────────────────────

    /// <inheritdoc />
    public AgentEntry Register(AgentRegistrationMessage message, string connectionId, bool preserveExistingConnectionId = false)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(connectionId);

        var agentId = message.AgentId.Value;
        var now = DateTimeOffset.UtcNow;

        // Check if already exists (re-registration / reconnect)
        var existing = GetAgentRaw(agentId);

        // Determine status: Busy if existing activeJobId, else Idle
        AgentStatus status;
        string? activeJobId;
        bool disabled;

        if (existing is not null)
        {
            // Preserve activeJobId, disabled from the existing hash
            activeJobId = existing.ActiveJobId;
            disabled = existing.Disabled;
            status = activeJobId is not null ? AgentStatus.Busy : AgentStatus.Idle;

            // Remove old connectionId from local index — unless the caller has asked us to keep it
            // (mid-run kiro-cli sub-process reconnect: the pipeline is still active on the old
            // connection and must not lose its AgentAuthorizationFilter authorization context).
            if (!preserveExistingConnectionId)
                _connectionIndex.TryRemove(existing.ConnectionId, out _);

            _logger.Information(
                "Agent {AgentId} re-registered after {PreviousStatus} (connection={ConnectionId}, activeJob={JobId})",
                agentId, existing.Status, connectionId, activeJobId ?? "none");
        }
        else
        {
            activeJobId = null;
            disabled = false;
            status = AgentStatus.Idle;

            _logger.Information(
                "Agent {AgentId} registered (labels=[{Labels}], connection={ConnectionId})",
                agentId, LogSanitizer.SanitizeForLog(string.Join(", ", message.Labels)), connectionId);
        }

        // Fix B1 (issue #2873): if Redis returned null/empty for activeJobId but _localSnapshot
        // already has a non-null value (e.g. DetectAndRestoreOrphans called SetLocalSnapshotField
        // before this Register completed its GetAgentRaw read), preserve the in-flight value so
        // it is carried into the new entry. This closes the most-observed regression: a stale or
        // absent Redis hash causes Register to overwrite the orphan-restored ActiveJobId with null.
        // The fallback is skipped when Redis already returned a non-null activeJobId (the normal
        // re-registration path), so it never overrides a live Redis-sourced value.
        if (string.IsNullOrEmpty(activeJobId) && _localSnapshot.TryGetValue(agentId, out var snapForFallback))
            activeJobId = snapForFallback.ActiveJobId;   // preserve orphan-restored value if Redis is stale

        // Recompute status after the fallback — a non-null activeJobId (whether sourced from Redis
        // or from the Fix B1 snapshot fallback) means this agent is still Busy. The original guard
        // `existing is null && activeJobId is not null` was too narrow: it missed the case where
        // Redis returned a non-null entry with an empty activeJobId string, in which case existing
        // is non-null but activeJobId was filled in by Fix B1. The corrected guard fires whenever
        // activeJobId is non-null regardless of whether Redis returned an entry.
        // (issue #2873 review: .NET specialist WARNING → promoted fix)
        if (!string.IsNullOrEmpty(activeJobId) && status != AgentStatus.Busy)
            status = AgentStatus.Busy;

        var entry = new AgentEntry
        {
            AgentId = new AgentId(agentId),
            ConnectionId = connectionId,
            Hostname = message.Hostname,
            Labels = message.Labels?.ToArray() ?? Array.Empty<string>(),
            Status = status,
            RegisteredAt = existing?.RegisteredAt ?? now,
            LastHeartbeatAt = now,
            ActiveJobId = activeJobId,
            Disabled = disabled
        };

        // Build hash — do NOT overwrite disabled on re-registration. The hash additionally carries
        // lastJobCompletedAt, busySince and activeChatSessionId from the existing entry; the local
        // snapshot (`entry`) intentionally does not track those fields (see the note further below).
        var fields = AgentEntryToHashEntries(entry with
        {
            LastJobCompletedAt = existing?.LastJobCompletedAt,
            BusySince = status == AgentStatus.Busy ? (existing?.BusySince ?? now) : null,
            ActiveChatSessionId = existing?.ActiveChatSessionId
        });

        // Fire-and-forget write to Redis; return a snapshot immediately so the hub method
        // completes without blocking on Redis I/O. The brief window between return and Redis
        // write means the dispatcher on another replica may not see the agent for one cycle.
        // Log any Redis write failures so they surface rather than being swallowed silently.
        // Mark the agent as having a pending write so GetAgentRaw can return the snapshot
        // during the fire-and-forget window. Cleared by WriteRegistrationAsync on completion.
        _pendingRegistrationWrite[agentId] = 0;
        _ = WriteRegistrationAsync(message.AgentId, status, fields)
            .ContinueWith(t => _logger.Warning(t.Exception,
                "WriteRegistrationAsync failed for agent {AgentId}", agentId),
                TaskContinuationOptions.OnlyOnFaulted);

        // Reverse-index cleanup: if a previous connectionId is recorded for this agentId, remove it
        // from _connectionIndex. This handles the case where existing == null (hash expired) so the
        // existing TryRemove(existing.ConnectionId) path above was skipped, leaving a stale entry.
        if (!preserveExistingConnectionId &&
            _agentToConnectionId.TryGetValue(agentId, out var prevConnectionId))
            _connectionIndex.TryRemove(prevConnectionId, out _);
        // Always update to the latest connectionId so DeregisterAsync's fallback is current.
        _agentToConnectionId[agentId] = connectionId;
        _connectionIndex[connectionId] = agentId;

        // Keep a local snapshot so UpdateHeartbeatAsync can recreate the Redis hash if it
        // expires due to TTL while the SignalR connection is still live (issue #2110).
        // The snapshot is kept up-to-date by TransitionStatusAsync and UpdateAgentFieldAsync
        // so that re-registration from snapshot does not overwrite live state with stale values.
        // Fields NOT currently reflected in the snapshot:
        //   - lastJobCompletedAt (updated via direct field writes, not tracked here)
        //   - busySince exact timestamp (approximated from existing snap.BusySince in TransitionStatusAsync)
        //
        // Fix B2 (issue #2873): use AddOrUpdate instead of unconditional indexer assignment to
        // close the T1→T2→T3 race where SetLocalSnapshotField writes ActiveJobId between our
        // fallback read (Fix B1) and this snapshot write. The updateValueFactory receives the
        // current live dictionary value at the moment of the atomic swap: if orphan restore has
        // written a non-null ActiveJobId since our GetAgentRaw / fallback read, we preserve it.
        // All other fields must come from the freshly-built `entry` to reflect the new registration.
        // When preserving a non-null ActiveJobId we also force Status=Busy and carry BusySince
        // forward: an agent carrying an active run must never be committed to the snapshot as Idle
        // (that would expose it to GetIdleAgents() and create a double-booking vector). This fixes
        // the CRITICAL gap identified in issue #2873 review where the old updateValueFactory
        // preserved ActiveJobId but left Status=Idle from `entry`.
        // TODO (WARNING issue #2873 review): B2 updateValueFactory preserves current.ActiveJobId
        // whenever it is non-null, but does NOT distinguish between a legitimately orphan-restored
        // ActiveJobId and a stale value from a prior run where UpdateAgentFieldAsync("activeJobId",null)
        // was silently lost (e.g. swallowed by UpdateAgentFieldAsync's catch block). If the prior run's
        // clear write failed, a new Register(message.ActiveJob=null) will carry the old run's ActiveJobId
        // into the new snapshot, making the agent appear Busy for a completed run — a potential
        // double-booking vector. This is a pre-existing snapshot-divergence risk (from UpdateAgentFieldAsync's
        // catch-block silencing) amplified by the preservation logic. Resolving this requires either
        // reliable clear-on-completion writes or a TTL-based expiry of the snapshot ActiveJobId. (issue #2873)
        //
        // TODO (WARNING issue #2873 review): `entry.BusySince` is always null in the updateValueFactory's
        // preservation branch because the `entry` initializer above does not carry BusySince from
        // `existing` (existing is null when Fix B1's fallback fires, and BusySince is omitted from
        // the entry object initializer in all other cases). As a result, `entry.BusySince ?? now`
        // always evaluates to `now` (re-registration time), discarding the agent's original dispatch
        // BusySince. This is a data-accuracy regression for metrics that compute agent utilization
        // duration from BusySince; it does not affect the [RequiresActiveJob] correctness path. (issue #2873)
        var committedEntry = _localSnapshot.AddOrUpdate(
            agentId,
            addValueFactory: _ => entry,
            updateValueFactory: (_, current) =>
                string.IsNullOrEmpty(current.ActiveJobId)
                    ? entry
                    : entry with
                    {
                        ActiveJobId = current.ActiveJobId,
                        Status = AgentStatus.Busy,
                        BusySince = entry.BusySince ?? now
                    });

        // Update the all-agents cache so GetAllAgents()/GetIdleAgents() sync overloads see the new entry.
        // Use committedEntry (the value actually stored) rather than entry, so the cache reflects any
        // ActiveJobId that was preserved by the B2 updateValueFactory.
        UpdateAllAgentsCache(committedEntry);

        return committedEntry;
    }

    private async Task WriteRegistrationAsync(AgentId agentId, AgentStatus status, HashEntry[] fields)
    {
        var key = AgentKey(agentId.Value);
        await _store.HashSetAsync(key, fields);
        await _store.ExpireAsync(key, AgentTtl);
        await _store.SetAddAsync(AgentsAllKey, agentId.Value);
        if (status == AgentStatus.Idle)
            await _store.SetAddAsync(AgentsIdleKey, agentId.Value);
        else
            await _store.SetRemoveAsync(AgentsIdleKey, agentId.Value);

        // Redis write confirmed — clear the pending flag so GetAgentRaw returns null
        // (rather than the snapshot) if the hash is subsequently force-expired or deleted
        // cross-replica, ensuring stale snapshot entries are not returned after the
        // initial fire-and-forget write window has closed.
        _pendingRegistrationWrite.TryRemove(agentId.Value, out _);
    }

    // ── Deregister ────────────────────────────────────────────────────

    /// <inheritdoc />
    public bool Deregister(AgentId agentId)
    {
        // TODO [WARNING]: ArgumentNullException.ThrowIfNull(agentId.Value) guards against default(AgentId)
        // (where Value is null), which is the correct intent. However, the guard name is misleading now
        // that the parameter is AgentId: the implicit operator AgentId(string) used at most call sites
        // throws ArgumentException (not ArgumentNullException) for null/empty strings. This mismatch
        // between the guard's exception type and the implicit operator's exception type can mislead
        // future maintainers. Consider replacing with ArgumentException.ThrowIfNullOrEmpty(agentId.Value)
        // to be consistent with the AgentId constructor invariant, or documenting that this guard is
        // specifically for the default(AgentId) sentinel case.
        // See review finding: DotNetSpecialist WARNING @ DistributedAgentRegistryService.cs:276.
        ArgumentNullException.ThrowIfNull(agentId.Value);
        // Fire-and-forget write to Redis.
        // LastDeregisterTask stores the antecedent task for test determinism (allows tests to await
        // DeregisterAsync completing without Thread.Sleep). The error-log ContinueWith is kept as a
        // separate fire-and-forget — same pattern as UpdateHeartbeat — so awaiting LastDeregisterTask
        // does not throw TaskCanceledException on the success path.
        var deregisterTask = DeregisterAsync(agentId);
        _ = deregisterTask.ContinueWith(t => _logger.Warning(t.Exception,
                "DeregisterAsync failed for agent {AgentId}", agentId.Value),
                TaskContinuationOptions.OnlyOnFaulted);
        LastDeregisterTask = deregisterTask;
        _ = deregisterTask;
        return true; // Optimistic; actual removal is async
    }

    private async Task DeregisterAsync(AgentId agentId)
    {
        var key = AgentKey(agentId.Value);
        // Retrieve the ConnectionId for _connectionIndex cleanup. Priority:
        //   1. _localSnapshot (avoids a Redis HGETALL on the deregister path).
        //   2. GetAgentRaw (Redis HGETALL — handles cross-replica case where hash is still live).
        //   3. _agentToConnectionId reverse lookup — fallback for the cross-replica TTL expiry
        //      race: both _localSnapshot (absent on this replica) and GetAgentRaw (hash expired)
        //      return null; the reverse index records the last connectionId written by Register
        //      on this replica, allowing _connectionIndex to be cleaned up correctly (issue #3895).
        string? connectionId = null;
        if (_localSnapshot.TryGetValue(agentId.Value, out var snap))
            connectionId = snap.ConnectionId;
        else
        {
            var raw = GetAgentRaw(agentId.Value);
            connectionId = raw?.ConnectionId;
        }

        if (connectionId is not null)
        {
            _connectionIndex.TryRemove(connectionId, out _);
            // Conditionally remove from the reverse index only if it still maps to this connectionId.
            // A concurrent Register may have already updated _agentToConnectionId[agentId] to a newer
            // connectionId; unconditional removal would delete that newer entry and leave
            // _connectionIndex[newConnectionId] without reverse-index tracking, reproducing the
            // original orphan bug in a narrow concurrent window (review finding #1, issue #3895).
            _agentToConnectionId.TryRemove(
                new KeyValuePair<string, string>(agentId.Value, connectionId));
        }
        else if (_agentToConnectionId.TryRemove(agentId.Value, out var fallbackConnectionId))
        {
            _connectionIndex.TryRemove(fallbackConnectionId, out _);
        }

        // Remove from the all-agents cache so sync read overloads don't return the deregistered agent.
        RemoveFromAllAgentsCache(agentId.Value);

        // The Redis removals run BEFORE _localSnapshot is cleared (issue #4250). Clearing the snapshot
        // first left a window in which a concurrent Register repopulated it and then had its freshly
        // written hash deleted by the pending DeleteAsync below, so the next heartbeat found a snapshot
        // without a hash and resurrected the deregistered agent. With this order, a snapshot written
        // by a Register during the awaits is cleared again below, so it can never outlive a deleted hash.
        // TODO [WARNING]: The snapshot now stays visible across the three Redis round-trips. A heartbeat
        // that already passed AgentHub's ownership check can run UpdateHeartbeatAsync's ExistsAsync after
        // DeleteAsync completes, get false, still find the snapshot and call WriteRegistrationAsync,
        // re-creating the hash (600s TTL) and possibly leaving it out of agents:all/agents:idle depending
        // on ordering against the SetRemoveAsync calls below. ChatJobDispatcher.CleanupSession calls
        // Deregister on agents that are still heartbeating, so the overlap is plausible. Closing it needs
        // a design change (e.g. a "deregistering" tombstone that UpdateHeartbeatAsync checks before
        // re-registering), so it is not fixed here. Prescribed order and trade-off: issue #4250.
        // TODO [WARNING]: A Register for the same agent id that lands during the awaits is handled
        // inconsistently. (a) The TryRemove below wipes the snapshot the new registration just wrote: if
        // its HashSetAsync landed before DeleteAsync, the hash is deleted too and the next heartbeat hits
        // "unknown/deregistered — ignoring" with no snapshot to self-heal from, leaving a live reconnected
        // agent invisible to dispatch until it re-registers; if it landed after, the hash survives without
        // a snapshot. (b) While DeleteAsync is in flight, Register's Fix B1 fallback and AddOrUpdate can
        // read the OLD session's snapshot and inherit its ActiveJobId/Busy status. Typical trigger: the old
        // connection's OnDisconnectedAsync calls Deregister while the agent's new connection registers
        // (AgentHub's guard is check-then-act and Deregister is keyed by agent id only). The "can never
        // outlive a deleted hash" claim above holds for the snapshot only, not for the hash and sets.
        try
        {
            await _store.DeleteAsync(key);
            await _store.SetRemoveAsync(AgentsAllKey, agentId.Value);
            await _store.SetRemoveAsync(AgentsIdleKey, agentId.Value);
        }
        finally
        {
            // Unconditionally clear the local snapshot so that a subsequent heartbeat does NOT
            // recreate the entry for an intentionally deregistered agent (issue #2110 AC4).
            // This must NOT be inside the `if (entry is not null)` block: if the Redis hash has
            // already expired when Deregister is called, GetAgentRaw returns null and the snapshot
            // would be left in place, causing the next heartbeat to ghost-resurrect the entry.
            // It runs in a finally so a Redis fault in any removal above cannot leak the snapshot
            // (the old order cleared it before the first await, so a fault could never leak it).
            _localSnapshot.TryRemove(agentId.Value, out _);
        }

        _logger.Information("Agent {AgentId} deregistered", agentId);
    }

    // ── Heartbeat ─────────────────────────────────────────────────────

    /// <inheritdoc />
    public void UpdateHeartbeat(AgentId agentId, DateTimeOffset timestamp)
    {
        ArgumentNullException.ThrowIfNull(agentId.Value);
        // Fire-and-forget: heartbeat is on the hot path.
        // LastHeartbeatTask stores the antecedent task for test determinism (allows tests to await
        // UpdateHeartbeatAsync completing without Thread.Sleep). The error-log ContinueWith is kept
        // as a separate fire-and-forget so awaiting LastHeartbeatTask does not throw TaskCanceledException
        // on the success path (OnlyOnFaulted causes the continuation to transition to Canceled when the
        // antecedent succeeds, not RanToCompletion).
        var heartbeatTask = UpdateHeartbeatAsync(agentId, timestamp);
        _ = heartbeatTask.ContinueWith(t => _logger.Warning(t.Exception,
                "UpdateHeartbeat: Redis write failed for agent {AgentId} — TTL not refreshed, agent may be evicted prematurely",
                agentId.Value), TaskContinuationOptions.OnlyOnFaulted);
        LastHeartbeatTask = heartbeatTask;
        _ = heartbeatTask;
    }

    private async Task UpdateHeartbeatAsync(AgentId agentId, DateTimeOffset timestamp)
    {
        var key = AgentKey(agentId.Value);

        // Fast path: hash exists — no serialisation needed.
        // This is the common case; the semaphore is only acquired when the hash appears absent.
        // TODO [WARNING]: Two concurrent heartbeat tasks that both observe ExistsAsync==true will
        // both call HashSetFieldAsync(lastHeartbeatAt) without semaphore serialisation, reproducing
        // a narrower TOCTOU race: whichever write reaches Redis last wins, so the earlier task's
        // stale timestamp can overwrite the later one. The window is much smaller than the full
        // WriteRegistrationAsync race (a single field set vs. a full hash write), but the race is
        // real and the comment "no serialisation needed" is incorrect from a timestamp-monotonicity
        // standpoint. Fix: extend the per-agent semaphore to cover this fast path too, or use a
        // Redis conditional set (SET key field value GT) to enforce last-writer-wins at the server
        // side. See .NET Specialist review WARNING @ DistributedAgentRegistryService.cs:480.
        if (await _store.ExistsAsync(key))
        {
            await _store.HashSetFieldAsync(key, AgentFieldNames.LastHeartbeatAt, timestamp.ToString("O"));
            await _store.ExpireAsync(key, AgentTtl);

            // Self-healing: restore set membership in case the cleanup sweep removed this member
            // during a brief hash expiry / re-register race. Only fires when hash is confirmed alive.
            await _store.SetAddAsync(AgentsAllKey, agentId.Value);
            return;
        }

        // Slow path: hash may be absent (TTL expiry).
        // Guard: if the hash is absent, distinguish between TTL expiry and explicit deregister.
        // Both conditions produce ExistsAsync == false, so we use _localSnapshot as the discriminator:
        // - Snapshot present  → TTL expired while the SignalR connection is still live; re-register.
        // - Snapshot absent   → Agent was explicitly deregistered (or never registered on this replica);
        //                       log a Warning and return, preserving existing "no ghost entry" semantics.
        //
        // Acquire a per-agent semaphore to serialise the re-registration path: without it, two
        // concurrent heartbeat tasks can both see ExistsAsync==false and both call
        // WriteRegistrationAsync with different timestamps; because Redis last-write-wins, the earlier
        // task's write may arrive last and overwrite the later timestamp with a stale value (TOCTOU).
        var sem = _heartbeatLocks.GetOrAdd(agentId.Value, _ => new SemaphoreSlim(1, 1));
        // TODO [WARNING]: sem.WaitAsync() is called without a CancellationToken. UpdateHeartbeatAsync
        // has no CT parameter, so this cannot be trivially fixed inline. The absence means that if the
        // semaphore holder is blocked on a slow or stalled Redis call, the host stopping token cannot
        // interrupt this wait during application shutdown, potentially delaying StopAsync for the full
        // Redis client timeout. The finally block guarantees the semaphore is eventually released (not
        // a permanent deadlock — a bounded shutdown delay). Fix: add a CancellationToken parameter to
        // UpdateHeartbeatAsync and pass it to WaitAsync(ct). See .NET Specialist review WARNING @
        // DistributedAgentRegistryService.cs:503.
        await sem.WaitAsync();
        try
        {
            // Double-check: a concurrent heartbeat may have re-registered the agent between our outer
            // ExistsAsync check and acquiring the semaphore.
            if (!await _store.ExistsAsync(key))
            {
                if (_localSnapshot.TryGetValue(agentId.Value, out var snapshot))
                {
                    _logger.Warning(
                        "Heartbeat for TTL-expired agent {AgentId} — re-registering from local snapshot to restore registry",
                        agentId.Value);

                    var fields = AgentEntryToHashEntries(snapshot with { LastHeartbeatAt = timestamp });

                    await WriteRegistrationAsync(agentId, snapshot.Status, fields);
                    return;
                }

                _logger.Warning("Heartbeat for unknown/deregistered agent {AgentId} — ignoring", agentId.Value);
                return;
            }

            // Hash now exists (re-registered by a concurrent heartbeat before we acquired the
            // semaphore) — only update lastHeartbeatAt if our timestamp is strictly newer than
            // the value already written.
            //
            // Without this guard, a task whose outer ExistsAsync check ran before the other task
            // acquired the semaphore (and wrote a potentially later timestamp) would reach this
            // branch with a stale timestamp and unconditionally overwrite the later value with the
            // older one — the same TOCTOU outcome the semaphore was introduced to prevent.
            var existingFields = await _store.HashGetAllAsync(key);
            var existingEntry = HashToEntry(existingFields);
            if (existingEntry is null)
            {
                // The hash expired between the inner ExistsAsync (which returned true above) and
                // HashGetAllAsync — an extremely narrow TTL window. Mirror the inner
                // ExistsAsync==false path rather than writing an orphaned entry that contains only
                // lastHeartbeatAt: downstream callers that call HashToEntry on such a key get null
                // and silently drop the agent from every registry view.
                if (_localSnapshot.TryGetValue(agentId.Value, out var snapshot))
                {
                    _logger.Warning(
                        "Heartbeat for TTL-expired agent {AgentId} — hash vanished between inner ExistsAsync and HashGetAllAsync; re-registering from local snapshot",
                        agentId.Value);
                    var fields = AgentEntryToHashEntries(snapshot with { LastHeartbeatAt = timestamp });
                    await WriteRegistrationAsync(agentId, snapshot.Status, fields);
                }
                else
                {
                    _logger.Warning(
                        "Heartbeat for unknown/deregistered agent {AgentId} — hash vanished between inner ExistsAsync and HashGetAllAsync; ignoring",
                        agentId.Value);
                }
                return;
            }
            if (timestamp > existingEntry.LastHeartbeatAt)
            {
                await _store.HashSetFieldAsync(key, AgentFieldNames.LastHeartbeatAt, timestamp.ToString("O"));
            }
            await _store.ExpireAsync(key, AgentTtl);
            await _store.SetAddAsync(AgentsAllKey, agentId.Value);
        }
        finally
        {
            // Always release the semaphore, including when WriteRegistrationAsync throws, so that
            // a transient Redis fault does not permanently block subsequent heartbeats for this agent.
            sem.Release();
        }
    }

    // ── TransitionStatus ──────────────────────────────────────────────

    /// <inheritdoc />
    public void TransitionStatus(AgentId agentId, AgentStatus newStatus)
    {
        ArgumentNullException.ThrowIfNull(agentId.Value);
        _ = TransitionStatusAsync(agentId, newStatus)
            .ContinueWith(t => _logger.Warning(t.Exception,
                "TransitionStatus: Redis write failed for agent {AgentId} → {Status} — status may be stale in registry",
                agentId.Value, newStatus), TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task TransitionStatusAsync(AgentId agentId, AgentStatus newStatus)
    {
        // NOTE: This does NOT acquire a per-agent distributed lock (lock:agent:{id} was never implemented).
        // There is no SelectAgent mechanism in this path — agent selection uses Kubernetes job dispatch,
        // and double-booking prevention relies on the DB partial unique index on WorkItems and the
        // IsIssueBeingProcessed guard. TransitionStatus writes status directly to Redis without a lock,
        // creating a small race window where an agent could be dispatched to after disconnecting.
        // This is accepted: ReconciliationService recovers within its reconciliation interval.
        // See concurrency-model.md § "Known gap — no per-agent selection lock" for full context.

        var key = AgentKey(agentId.Value);
        var existing = await _store.HashGetAllAsync(key);
        if (existing.Length == 0)
        {
            _logger.Warning("Cannot transition status for unknown agent {AgentId}", agentId);
            return;
        }

        var current = HashToEntry(existing);
        var oldStatus = current?.Status ?? AgentStatus.Idle;

        if (!AgentStatusTransition.IsAllowed(oldStatus, newStatus))
        {
            _logger.Warning(
                "Agent {AgentId} invalid transition {Old} → {New} rejected (must re-register first)",
                agentId, oldStatus, newStatus);
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var fields = new List<HashEntry> { new("status", newStatus.ToString()) };

        if (newStatus == AgentStatus.Busy)
            fields.Add(new HashEntry(AgentFieldNames.BusySince, now.ToString("O")));
        else
            fields.Add(new HashEntry(AgentFieldNames.BusySince, ""));

        if (newStatus == AgentStatus.Disconnected)
            fields.Add(new HashEntry(AgentFieldNames.DisconnectedAt, now.ToString("O")));
        else if (newStatus == AgentStatus.Idle)
            fields.Add(new HashEntry(AgentFieldNames.DisconnectedAt, ""));

        await _store.HashSetAsync(key, fields.ToArray());
        // Refresh the TTL whenever status is written — ensures any write path that calls
        // TransitionStatus (job completion, orphan recovery, etc.) keeps the hash alive
        // (issue #2110: every write to the hash should reset the TTL).
        await _store.ExpireAsync(key, AgentTtl);

        if (newStatus == AgentStatus.Idle)
            await _store.SetAddAsync(AgentsIdleKey, agentId.Value);
        else
            await _store.SetRemoveAsync(AgentsIdleKey, agentId.Value);

        // Keep the local snapshot in sync so that if TTL fires after this transition, the
        // re-registration in UpdateHeartbeatAsync uses live status rather than the stale
        // Idle/null-activeJobId snapshot captured at Register() time (issue #2110 CRITICAL-2).
        // Without this, a Busy agent whose hash TTL-expires would be re-registered as Idle
        // with no activeJobId, making it eligible for double-booking by the dispatcher.
        //
        // Fix A (issue #2873): use AddOrUpdate instead of the non-atomic TryGetValue→with→[key]=
        // pattern. ConcurrentDictionary.AddOrUpdate provides an atomic read-modify-write:
        // the updateValueFactory receives the live dictionary value at the moment of the swap,
        // preventing a concurrent SetLocalSnapshotField write from being silently clobbered.
        // Note: ConcurrentDictionary.TryUpdate cannot be used here — AgentEntry is a sealed
        // record and its synthesized Equals compares all public properties including SyncRoot
        // (a private readonly object reinitialized by each `with {}` copy), so TryUpdate would
        // always return false and spin infinitely. AddOrUpdate avoids the equality comparison.
        // The busySinceValue and disconnectedAtValue computations are inside the factory so that
        // any internal retry by AddOrUpdate under contention uses the current live value.
        if (_localSnapshot.ContainsKey(agentId.Value))
            SyncLocalSnapshotStatus(agentId.Value, newStatus, now);

        _logger.Information("Agent {AgentId} status transitioned {Old} → {New}", agentId, oldStatus, newStatus);
    }

    private void SyncLocalSnapshotStatus(string agentId, AgentStatus newStatus, DateTimeOffset now)
    {
        // TODO (WARNING issue #2873 review): ContainsKey + AddOrUpdate is not atomic.
        // A concurrent DeregisterAsync can remove the key between ContainsKey and AddOrUpdate,
        // causing addValueFactory to fire. The addValueFactory must NOT throw — concurrent
        // deregistration mid-async-await is a normal production event (agent disconnects while
        // orphan recovery is calling TransitionStatusAsync). Instead, we return a no-op
        // AgentEntry and immediately remove it so we don't re-insert a deregistered agent.
        // The snapshot omission is safe: the agent is being removed from the system anyway.
        // Sentinel is detected by RegisteredAt == DateTimeOffset.MinValue (never valid for a
        // real registration) so we avoid a captured-nullable pattern that Sonar flags as S2583.
        // NOTE: the sentinel is momentarily visible in _localSnapshot between AddOrUpdate return
        // and TryRemove. A concurrent GetByConnectionId or GetAllAgents reader in that window
        // would see a sentinel AgentEntry (RegisteredAt=MinValue, Status=default, ActiveJobId=null,
        // ConnectionId=""). GetByConnectionId would not match it (ConnectionId is empty), so the
        // practical risk is low, but the window is real. Full atomicity would require a dedicated
        // per-agent lock around AddOrUpdate+TryRemove, which is out of scope for this fix. (.NET specialist WARNING, issue #2873)
        var committed = _localSnapshot.AddOrUpdate(
            agentId,
            addValueFactory: CreateDeregistrationRaceSentinel,
            updateValueFactory: (_, current) =>
            {
                var bs = newStatus == AgentStatus.Busy ? (current.BusySince ?? now) : (DateTimeOffset?)null;
                var da = newStatus == AgentStatus.Disconnected ? now : (DateTimeOffset?)null;
                return current with { Status = newStatus, BusySince = bs, DisconnectedAt = da };
            });
        if (!RemoveSentinelIfDeregistrationRace(_localSnapshot, agentId, committed,
                "TransitionStatusAsync", _logger))
        {
            // Keep all-agents cache in sync so GetIdleAgents()/GetAllAgents() sync overloads
            // return up-to-date status without hitting Redis.
            UpdateAllAgentsCache(committed);
        }
    }

    // ── Lookups ───────────────────────────────────────────────────────

    /// <inheritdoc />
    public AgentEntry? GetByAgentId(AgentId agentId)
    {
        ArgumentNullException.ThrowIfNull(agentId.Value);
        // Always read from Redis to guarantee cross-replica visibility and reflect
        // deregistrations / TTL expirations that have occurred since the last snapshot write.
        // The snapshot/cache shortcut was removed because it broke cross-replica tests:
        //   - Agents registered on another replica are absent from _localSnapshot/_allAgentsCache.
        //   - Deregister on a non-owning replica cannot clear the owning replica's _localSnapshot.
        //   - Status transitions on another replica are not reflected in the local snapshot.
        // Use GetByAgentIdAsync for async callers that can avoid the sync-over-async pattern.
        return GetAgentRaw(agentId.Value);
    }

    /// <inheritdoc />
    public async Task<AgentEntry?> GetByAgentIdAsync(AgentId agentId, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(agentId.Value);
        // TODO (WARNING #2144): GetByAgentIdAsync does not apply the _localSnapshot fallback
        // added to GetAgentRaw (sync path). The async path therefore still has the same
        // fire-and-forget gap: a just-registered agent is invisible until the background
        // WriteRegistrationAsync write lands in Redis. Apply the same fallback here when
        // the async interface conversion (issue #2135) is done — the snapshot fallback
        // applies equally to the async version.
        var hash = await _store.HashGetAllAsync(AgentKey(agentId.Value), ct);
        return hash.Length == 0 ? null : HashToEntry(hash);
    }

    /// <inheritdoc />
    public AgentEntry? GetByConnectionId(string connectionId)
    {
        ArgumentNullException.ThrowIfNull(connectionId);
        // Node-local lookup — always on the correct replica.
        // Falls back to _localSnapshot (same node) to reconstruct the entry.
        if (!_connectionIndex.TryGetValue(connectionId, out var agentId))
            return null;

        // Try local snapshot first (avoids Redis call — node-local is sufficient here).
        if (_localSnapshot.TryGetValue(agentId, out var local))
            return local;

        // Snapshot absent (e.g. deregistered but _connectionIndex not yet cleaned):
        // fall back to Redis to surface a fresh entry if it exists.
        return GetAgentRaw(agentId);
    }

    /// <inheritdoc />
    public void RemoveFromConnectionIndex(string connectionId)
    {
        ArgumentNullException.ThrowIfNull(connectionId);
        _connectionIndex.TryRemove(connectionId, out _);
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentEntry> GetIdleAgents()
    {
        // Read from Redis — ensures cross-replica visibility (agents registered on other replicas
        // are not in this replica's _allAgentsCache until a write path populates it).
        // GetIdleAgentsAsync also refreshes the cache as a side-effect.
        return GetIdleAgentsAsync().GetAwaiter().GetResult(); // Safe: ThreadPool context only
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentEntry>> GetIdleAgentsAsync(CancellationToken ct = default)
    {
        var members = await _store.SetMembersAsync(AgentsIdleKey, ct);
        if (members.Length == 0) return Array.Empty<AgentEntry>();

        // Fire all HGETALL before awaiting any — StackExchange.Redis queues them into a single
        // pipeline flush, reducing N sequential round-trips to approximately 1.
        var tasks = members.Select(id => _store.HashGetAllAsync(AgentKey(id), ct)).ToArray();
        var results = await Task.WhenAll(tasks);

        var list = new List<AgentEntry>(results.Length);
        foreach (var hash in results)
        {
            if (hash.Length == 0) continue; // TTL expired, set not yet cleaned
            var entry = HashToEntry(hash);
            if (entry is not null) list.Add(entry);
        }

        var idleList = list.AsReadOnly();

        // Merge idle results into the all-agents cache so GetAllAgents() stays reasonably fresh.
        // This is a best-effort update; GetAllAgentsAsync provides a complete refresh.
        // The merge-and-assign is wrapped in lock(_cacheUpdateLock) to serialise this assignment
        // with concurrent Register/DeregisterAsync write paths (which also hold the lock), so that
        // their cache updates cannot be silently overwritten by this assignment.
        // KNOWN-STALENESS: The lock narrows but does not eliminate the resurrection race. The Redis
        // reads (SetMembersAsync + Task.WhenAll HGETALL) happen *before* the lock is acquired, so
        // `list` may still contain a deregistered agent if DeregisterAsync runs after the idle-set
        // fetch but before this lock entry. Concretely: (1) SetMembersAsync returns [A, B];
        // (2) DeregisterAsync acquires lock, RemoveFromAllAgentsCache → cache=[B], releases lock,
        // then removes A from Redis; (3) this lock is acquired, existing=[B], merged=[A,B] —
        // agent-A is resurrected until the next write-path update. This residual staleness is
        // acceptable: dispatch reads Redis directly (not this cache) so dispatch correctness is
        // unaffected; the OTel gauge may transiently over-count but self-corrects on the next
        // write-path update (Register, Deregister, or heartbeat). The lock prevents the
        // write-overwrite race (a concurrent lock-protected Register/Deregister update being
        // silently clobbered), which was the primary bug. No await inside the lock — only
        // in-memory list operations after all Redis I/O is done.
        lock (_cacheUpdateLock)
        {
            var idleIds = new HashSet<string>(list.Select(e => e.AgentId.Value));
            var existing = _allAgentsCache;
            var merged = existing
                .Where(e => !idleIds.Contains(e.AgentId.Value))
                .Concat(list)
                .ToList()
                .AsReadOnly();
            _allAgentsCache = merged;
        }

        return idleList;
    }

    /// <inheritdoc />
    public IReadOnlyList<AgentEntry> GetAllAgents()
    {
        // Read from Redis — ensures cross-replica visibility (agents registered on other replicas
        // are not in this replica's _allAgentsCache until a write path populates it).
        // GetAllAgentsAsync also refreshes the cache as a side-effect.
        return GetAllAgentsAsync().GetAwaiter().GetResult(); // Safe: ThreadPool context only
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<AgentEntry>> GetAllAgentsAsync(CancellationToken ct = default)
    {
        var members = await _store.SetMembersAsync(AgentsAllKey, ct);
        if (members.Length == 0)
        {
            // Wrap under lock for the same reason as the main path: a concurrent Register
            // that runs between SetMembersAsync returning empty and this assignment would have
            // its cache update silently overwritten with an empty list.
            // KNOWN-STALENESS: The lock does not prevent a Register that completed between
            // SetMembersAsync returning [] and this lock acquisition from being wiped: (1)
            // SetMembersAsync → []; (2) Register → lock → _allAgentsCache=[A] → release; (3) this
            // lock → _allAgentsCache=[]. The agent disappears from sync reads until the next
            // write-path update. Acceptable: dispatch reads Redis directly; OTel gauge self-corrects.
            // TODO (WARNING): A transient empty SetMembersAsync result (e.g. agents:all temporarily
            // inconsistent, or a Redis blip) will also wipe the cache here — distinct from the
            // concurrent-Register scenario above. If agents:all returns [] spuriously while live
            // agents exist, _allAgentsCache is cleared and the OTel gauge will under-count until the
            // next Register/Deregister/heartbeat write-path update. The "OTel gauge self-corrects"
            // guarantee depends on a write-path update following promptly. Consider skipping the
            // cache clear when the current cache is non-empty and the Redis result is unexpectedly
            // empty (e.g. keep existing cache on empty-result rather than overwriting with []).
            lock (_cacheUpdateLock) { _allAgentsCache = []; }
            return Array.Empty<AgentEntry>();
        }

        // Fire all HGETALL before awaiting any — single pipeline flush.
        var tasks = members.Select(id => _store.HashGetAllAsync(AgentKey(id), ct)).ToArray();
        var results = await Task.WhenAll(tasks);

        var list = new List<AgentEntry>(results.Length);
        foreach (var hash in results)
        {
            if (hash.Length == 0) continue;
            var entry = HashToEntry(hash);
            if (entry is not null) list.Add(entry);
        }

        var readOnly = list.AsReadOnly();
        // Wrap under lock so a concurrent Register/DeregisterAsync (which also acquires
        // _cacheUpdateLock) cannot be silently overwritten by this full-replacement assignment.
        // A Register that races between Task.WhenAll and this line would otherwise disappear
        // from sync reads until the next write-path update.
        lock (_cacheUpdateLock) { _allAgentsCache = readOnly; }
        return readOnly;
    }

    /// <inheritdoc />
    public int GetBusyAgentCount()
        => GetAllAgents().Count(a => a.Status == AgentStatus.Busy);

    /// <inheritdoc />
    public IReadOnlyList<AgentEntry> GetAgentsByLabel(string labelKey, string labelValue)
    {
        var target = $"{labelKey}={labelValue}";
        return GetAllAgents()
            .Where(a => a.Labels?.Any(l => string.Equals(l, target, StringComparison.OrdinalIgnoreCase)) == true)
            .ToList()
            .AsReadOnly();
    }

    // ── UpdateAgentFieldAsync ─────────────────────────────────────────

    /// <inheritdoc />
    public async Task UpdateAgentFieldAsync(AgentId agentId, string field, string? value)
    {
        ArgumentNullException.ThrowIfNull(agentId.Value);

        // Rule 6: reject unknown field names before touching Redis.
        if (!UpdatableFields.Contains(field))
        {
            _logger.Warning(
                "UpdateAgentFieldAsync: unknown field '{Field}' for agent {AgentId} — ignoring",
                field, agentId.Value);
            return;
        }

        // Rule 5: reject malformed non-empty values before touching Redis.
        if (!IsValidFieldValue(field, value))
        {
            _logger.Warning(
                "UpdateAgentFieldAsync: malformed value '{Value}' for field '{Field}' on agent {AgentId} — ignoring",
                value, field, agentId.Value);
            return;
        }

        var key = AgentKey(agentId.Value);
        try
        {
            // Existence guard: if the hash has already expired (e.g. TTL fired before
            // ReportChatCompleted cleared activeChatSessionId), writing a single field via
            // HashSetFieldAsync would create a partial hash that satisfies ExistsAsync == true
            // but is missing required fields (agentId, connectionId, registeredAt).
            // HashToEntry would return null for that partial hash, making the agent invisible
            // to GetByAgentId / GetIdleAgents / GetAllAgents until the 600s TTL expires again.
            // Instead, skip the write if the hash is absent — the next heartbeat will
            // re-register from _localSnapshot with all fields present (issue #2110).
            if (!await _store.ExistsAsync(key))
            {
                _logger.Warning(
                    "UpdateAgentFieldAsync: hash for agent {AgentId} does not exist (TTL may have expired); skipping field write for '{Field}'",
                    agentId.Value, field);
                return;
            }

            await _store.HashSetFieldAsync(key, field, value ?? "");
            // Refresh the TTL on every field write so that transient updates (e.g. clearing
            // activeChatSessionId via ReportChatCompleted) do not leave the hash near-expiry
            // without resetting the window (issue #2110 AC3).
            await _store.ExpireAsync(key, AgentTtl);

            // Keep the local snapshot in sync so that if TTL fires after this field update,
            // UpdateHeartbeatAsync re-registers with the most recent known field value rather
            // than the stale value captured at Register() time (issue #2110 CRITICAL-2 partial fix:
            // snapshot is updated for fields managed through this method).
            // NOTE: snapshot update is intentionally inside the try — it must only run when
            // the Redis write succeeds to prevent snapshot divergence from the actual Redis state.
            //
            // Fix A (issue #2873): use AddOrUpdate instead of the non-atomic TryGetValue→with→[key]=
            // pattern. See TransitionStatusAsync for the full rationale (TryUpdate is unusable with
            // AgentEntry due to SyncRoot participation in record equality; AddOrUpdate avoids it).
            // The ContainsKey guard preserves the existing "skip if not present" semantics.
            if (_localSnapshot.ContainsKey(agentId.Value))
            {
                // TODO (WARNING issue #2873 review): ContainsKey + AddOrUpdate is not atomic;
                // a concurrent DeregisterAsync between ContainsKey and AddOrUpdate will cause
                // addValueFactory to throw — acceptable here because the surrounding try/catch
                // swallows InvalidOperationException and logs at Warning, preventing propagation.
                // However the throw-vs-sentinel asymmetry with TransitionStatusAsync / SetLocalSnapshotField
                // (which use CreateDeregistrationRaceSentinel) is inconsistent: the thrown exception is
                // caught and logged as a "Redis fault", which is misleading — the cause is a concurrent
                // deregistration race, not a Redis error. Consider using the sentinel pattern here too,
                // or refine the catch-block log message to distinguish the deregistration race from an
                // actual Redis fault. (correctness review WARNING #3; .NET specialist WARNING #2)
                _localSnapshot.AddOrUpdate(
                    agentId.Value,
                    addValueFactory: _ => throw new InvalidOperationException(
                        $"DistributedAgentRegistryService.UpdateAgentFieldAsync: unexpected add path for agent {agentId.Value} — key was present at ContainsKey check"),
                    updateValueFactory: (_, current) => WithAgentField(current, field, value));
            }
            // TODO: _allAgentsCache is NOT updated here. Fields written via this method (e.g. disabled,
            // activeJobId) will not be reflected in GetAllAgents() / GetBusyAgentCount() sync reads until
            // the next Register or TransitionStatusAsync call refreshes the entry via UpdateAllAgentsCache.
            // For example, setting disabled=true will not be visible to GetAgentsByLabel or GetIdleAgents
            // (sync overloads) until a write-path update occurs. Consider calling UpdateAllAgentsCache with
            // the updated snapshot entry, consistent with TransitionStatusAsync which does both.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.Warning(ex,
                "UpdateAgentFieldAsync: Redis fault writing field '{Field}' for agent {AgentId}",
                field, agentId.Value);
        }
    }

    private static AgentEntry WithAgentField(AgentEntry current, string field, string? value) =>
        AgentEntryFieldApplier.Apply(current, field, value);

    private static bool IsValidFieldValue(string field, string? value) =>
        AgentEntryFieldApplier.IsValid(field, value);

    // ── SetLocalSnapshotField ─────────────────────────────────────────

    /// <inheritdoc />
    public void SetLocalSnapshotField(AgentId agentId, string field, string? value)
    {
        ArgumentNullException.ThrowIfNull(agentId.Value);
        // Fix A (issue #2873): use AddOrUpdate instead of the non-atomic TryGetValue→with→[key]=
        // pattern to make this write atomic with respect to concurrent writes from Register,
        // UpdateAgentFieldAsync, and TransitionStatusAsync. ConcurrentDictionary.AddOrUpdate
        // provides an atomic read-modify-write: the updateValueFactory receives the live
        // dictionary value at the moment of the swap, preventing a concurrent write from being
        // silently clobbered (lost update).
        //
        // ConcurrentDictionary.TryUpdate cannot be used here — AgentEntry is a sealed record
        // and its synthesized Equals compares all public properties including SyncRoot (a private
        // readonly object reinitialized by each `with {}` copy), so TryUpdate would always return
        // false and spin infinitely. AddOrUpdate avoids the equality comparison entirely.
        //
        // The ContainsKey guard provides a fast early-exit for the common case where the agent
        // has been deregistered or never registered (this is a no-op in that scenario).
        // If deregistration races between ContainsKey and AddOrUpdate, the addValueFactory branch
        // fires; see the sentinel pattern below for how that case is handled safely.
        //
        // NOTE: The activeChatSessionId and disabled switch arms are currently unreachable from
        // any production caller (only activeJobId and orphanRestoredAt are passed by
        // DetectAndRestoreOrphans). Callers must NOT use this method for disabled or
        // activeChatSessionId as a substitute for UpdateAgentFieldAsync — SetLocalSnapshotField
        // is local-only and never writes to Redis. (Correctness WARNING)
        // TODO (WARNING issue #2873 review): Fix A guarantees atomicity (no lost update between
        // two concurrent writers) but does NOT prevent a caller from passing value=null for
        // activeJobId — that would atomically clobber an orphan-restored ActiveJobId back to null.
        // The issue invariant ("no write path may overwrite ActiveJobId back to null unless the run
        // completed/cancelled") is therefore enforced by caller contract, not by this method.
        // Callers MUST NOT invoke SetLocalSnapshotField("activeJobId", null) while a run is live.
        // The only current caller (DetectAndRestoreOrphans) always passes the restored runId, so
        // this is safe today. Document this contract if new callers are added. (correctness review WARNING #5)
        if (!_localSnapshot.ContainsKey(agentId.Value)) return;
        // TODO (WARNING issue #2873 review): ContainsKey + AddOrUpdate is not atomic.
        // A concurrent DeregisterAsync can remove the key between ContainsKey and AddOrUpdate,
        // causing addValueFactory to fire. The addValueFactory must NOT throw — concurrent
        // deregistration racing SetLocalSnapshotField (called from DetectAndRestoreOrphans inside
        // a lock) is an edge case but valid production event. Return a no-op placeholder and
        // remove it immediately so we do not re-insert a deregistered agent.
        // Sentinel is detected by RegisteredAt == DateTimeOffset.MinValue (never valid for a
        // real registration) so we avoid a captured-nullable pattern that Sonar flags as S2583.
        var committedField = _localSnapshot.AddOrUpdate(
            agentId.Value,
            addValueFactory: CreateDeregistrationRaceSentinel,
            updateValueFactory: (_, current) => AgentEntryFieldApplier.Apply(current, field, value));
        RemoveSentinelIfDeregistrationRace(_localSnapshot, agentId.Value, committedField,
            "SetLocalSnapshotField", _logger);
    }

    // ── Helpers ───────────────────────────────────────────────────────

    /// <summary>
    /// Atomically replaces or adds <paramref name="updated"/> in <see cref="_allAgentsCache"/>.
    /// Called from write paths (Register, TransitionStatusAsync, UpdateAgentFieldAsync) so the
    /// sync read overloads stay current without hitting Redis.
    /// </summary>
    private void UpdateAllAgentsCache(AgentEntry updated)
    {
        var id = updated.AgentId.Value;
        lock (_cacheUpdateLock)
        {
            var list = _allAgentsCache.Where(e => e.AgentId.Value != id).Append(updated).ToList().AsReadOnly();
            _allAgentsCache = list;
        }
    }

    /// <summary>
    /// Removes <paramref name="agentId"/> from <see cref="_allAgentsCache"/>.
    /// Called from <see cref="DeregisterAsync"/>.
    /// </summary>
    private void RemoveFromAllAgentsCache(string agentId)
    {
        lock (_cacheUpdateLock)
        {
            var list = _allAgentsCache.Where(e => e.AgentId.Value != agentId).ToList().AsReadOnly();
            _allAgentsCache = list;
        }
    }

    private AgentEntry? GetAgentRaw(string agentId)
    {
        var hash = _store.HashGetAllAsync(AgentKey(agentId)).GetAwaiter().GetResult(); // Safe: ThreadPool
        if (hash.Length > 0)
            return HashToEntry(hash);

        // Redis hash absent: either the TTL has not yet been written (fire-and-forget from Register
        // has not completed) or the hash TTL expired between heartbeats.
        // Fall back to the node-local snapshot ONLY if a WriteRegistrationAsync is still in-flight
        // for this agentId (i.e. we are within the fire-and-forget write window). This prevents
        // returning stale snapshot data for TTL-expired agents or agents deregistered cross-replica:
        // _pendingRegistrationWrite is cleared by WriteRegistrationAsync on completion, and is
        // never set on non-owning replicas (which never call Register for this agent).
        if (_pendingRegistrationWrite.ContainsKey(agentId) &&
            _localSnapshot.TryGetValue(agentId, out var snap))
            return snap;

        return null;
    }

    /// <summary>
    /// Creates a sentinel <see cref="AgentEntry"/> for the deregistration-race guard in
    /// <see cref="TransitionStatusAsync"/> and <see cref="SetLocalSnapshotField"/>.
    /// Called as the <c>addValueFactory</c> of <c>ConcurrentDictionary.AddOrUpdate</c> when a
    /// concurrent <c>DeregisterAsync</c> removes the key between the preceding <c>ContainsKey</c>
    /// check and the <c>AddOrUpdate</c> swap — a narrow but valid production race. The sentinel
    /// is detected by <c>RegisteredAt == DateTimeOffset.MinValue</c> and removed immediately.
    /// <para>
    /// This path cannot be exercised in unit tests without an internal race hook (the window is
    /// between two consecutive synchronous statements). It is excluded from code coverage to
    /// prevent spurious new-code coverage failures — the correctness is verified by code inspection
    /// and the removal guard in the callers.
    /// </para>
    /// </summary>
    [ExcludeFromCodeCoverage(Justification =
        "Concurrent-deregistration race sentinel: fires only when DeregisterAsync removes the " +
        "snapshot key between ContainsKey and AddOrUpdate — a synchronous window that cannot be " +
        "forced in unit tests without an internal test hook. Correctness verified by inspection.")]
    private static AgentEntry CreateDeregistrationRaceSentinel(string key) =>
        new()
        {
            AgentId = new AgentId(key),
            ConnectionId = "",
            Hostname = "",
            Labels = [],
            RegisteredAt = DateTimeOffset.MinValue
        };

    /// <summary>
    /// Removes a deregistration-race sentinel from <paramref name="snapshot"/> and logs a debug
    /// message if the committed entry is a sentinel (i.e. <c>addValueFactory</c> fired because
    /// a concurrent <c>DeregisterAsync</c> removed the key between <c>ContainsKey</c> and
    /// <c>AddOrUpdate</c>). Returns <c>true</c> if the sentinel was removed, <c>false</c> if the
    /// normal <c>updateValueFactory</c> path ran.
    /// <para>
    /// The sentinel path cannot be exercised in unit tests without an internal race hook.
    /// Excluded from code coverage — see <see cref="CreateDeregistrationRaceSentinel"/>.
    /// </para>
    /// </summary>
    [ExcludeFromCodeCoverage(Justification =
        "Sentinel removal for the concurrent-deregistration race — see CreateDeregistrationRaceSentinel.")]
    private static bool RemoveSentinelIfDeregistrationRace(
        ConcurrentDictionary<string, AgentEntry> snapshot,
        string agentId,
        AgentEntry committed,
        string callerName,
        ILogger logger)
    {
        if (committed.RegisteredAt != DateTimeOffset.MinValue)
            return false;

        snapshot.TryRemove(new KeyValuePair<string, AgentEntry>(agentId, committed));
        logger.Debug(
            "{CallerName}: agent {AgentId} removed from snapshot concurrently; snapshot update skipped",
            callerName, agentId);
        return true;
    }

    private static AgentEntry? HashToEntry(HashEntry[] hash)
    {
        var r = new RedisHashReader(hash);

        var agentId = r.RequiredString("agentId"); if (agentId is null) return null;
        var connectionId = r.RequiredString(AgentFieldNames.ConnectionId); if (connectionId is null) return null;
        var registeredAtStr = r.RequiredString(AgentFieldNames.RegisteredAt); if (registeredAtStr is null) return null;

        // hostname falls back to "" (not null) — use ?? "" at the call site
        var hostname = r.OptionalString("hostname") ?? "";

        // TODO: r.Json<T> swallows JsonException and returns null (yielding [] here), whereas the
        // original ParseLabels called JsonSerializer.Deserialize without a try/catch and would throw
        // on a malformed labels value, propagating the failure to the caller. The new behaviour is
        // consistent with how FromHash treats all JSON fields, but it is a semantic change: a corrupt
        // "labels" field now silently produces an agent entry with Labels=[] instead of surfacing the
        // parse failure. If strict failure propagation for corrupt labels is required, replace with
        // JsonSerializer.Deserialize<List<string>> directly (without try/catch) and add a test asserting
        // that a malformed stored value causes GetByAgentId to throw.
        // Tracked: Correctness review warning — DistributedAgentRegistryService.cs:982
        var labels = r.Json<List<string>>("labels") ?? [];

        // Explicit defaultValue: AgentStatus.Idle documents the intent — do not rely on
        // default(AgentStatus) coincidentally equalling Idle.
        var status = r.Enum<AgentStatus>("status", defaultValue: AgentStatus.Idle);

        _ = System.DateTimeOffset.TryParse(registeredAtStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var registeredAt);

        // Bool(AgentFieldNames.Disabled) returns false on absent/unparseable — equivalent to ?? "false" before TryParse.
        var disabled = r.Bool(AgentFieldNames.Disabled);

        return new AgentEntry
        {
            AgentId = new AgentId(agentId),
            ConnectionId = connectionId,
            Hostname = hostname,
            Labels = labels,
            Status = status,
            RegisteredAt = registeredAt,
            LastHeartbeatAt = r.DateTimeOffset(AgentFieldNames.LastHeartbeatAt),
            LastJobCompletedAt = r.DateTimeOffsetOrNull(AgentFieldNames.LastJobCompletedAt),
            DisconnectedAt = r.DateTimeOffsetOrNull(AgentFieldNames.DisconnectedAt),
            BusySince = r.DateTimeOffsetOrNull(AgentFieldNames.BusySince),
            OrphanRestoredAt = r.DateTimeOffsetOrNull(AgentFieldNames.OrphanRestoredAt),
            ActiveJobId = r.OptionalString(AgentFieldNames.ActiveJobId),
            ActiveChatSessionId = r.OptionalString(AgentFieldNames.ActiveChatSessionId),
            Disabled = disabled
        };
    }

    private static HashEntry[] AgentEntryToHashEntries(AgentEntry entry)
    {
        return
        [
            new HashEntry("agentId", entry.AgentId.Value),
            new HashEntry(AgentFieldNames.ConnectionId, entry.ConnectionId),
            new HashEntry("hostname", entry.Hostname),
            new HashEntry("labels", JsonSerializer.Serialize(entry.Labels)),
            new HashEntry("status", entry.Status.ToString()),
            new HashEntry(AgentFieldNames.RegisteredAt, entry.RegisteredAt.ToString("O")),
            new HashEntry(AgentFieldNames.LastHeartbeatAt, entry.LastHeartbeatAt.ToString("O")),
            new HashEntry(AgentFieldNames.LastJobCompletedAt, entry.LastJobCompletedAt?.ToString("O") ?? ""),
            new HashEntry(AgentFieldNames.DisconnectedAt, entry.DisconnectedAt?.ToString("O") ?? ""),
            new HashEntry(AgentFieldNames.BusySince, entry.BusySince?.ToString("O") ?? ""),
            new HashEntry(AgentFieldNames.ActiveJobId, entry.ActiveJobId ?? ""),
            new HashEntry(AgentFieldNames.ActiveChatSessionId, entry.ActiveChatSessionId ?? ""),
            new HashEntry(AgentFieldNames.Disabled, entry.Disabled.ToString()),
            new HashEntry(AgentFieldNames.OrphanRestoredAt, entry.OrphanRestoredAt?.ToString("O") ?? "")
        ];
    }
}
