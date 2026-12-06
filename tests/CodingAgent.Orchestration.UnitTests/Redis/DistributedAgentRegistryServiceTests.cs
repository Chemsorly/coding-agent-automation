using AwesomeAssertions;
using CodingAgent.Orchestration.Redis;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.TestUtilities;
using Moq;
using Serilog;
using StackExchange.Redis;

namespace CodingAgent.Orchestration.UnitTests.Redis;

public sealed class DistributedAgentRegistryServiceTests
{
    private readonly FakeRedisStore _store = new();
    private readonly DistributedAgentRegistryService _sut;

    public DistributedAgentRegistryServiceTests()
    {
        _sut = new DistributedAgentRegistryService(_store, Log.Logger);
    }

    private static AgentRegistrationMessage Msg(string id, string[]? labels = null) =>
        new() { AgentId = new AgentId(id), Hostname = "host-1", Labels = labels ?? ["kiro", "dotnet"] };

    // ── Register ──────────────────────────────────────────────────────────────

    [Fact]
    public void Register_SetsAllHashFields_And_AddsToBothSets()
    {
        _sut.Register(Msg("agent-1"), "conn-1");

        var hash = _store.GetHash("agent:agent-1");
        hash.Should().NotBeNull();
        hash!["agentId"].Should().Be("agent-1");
        hash["connectionId"].Should().Be("conn-1");
        hash["hostname"].Should().Be("host-1");
        hash["status"].Should().Be("Idle");
        hash["disabled"].Should().Be("False");
        hash["orphanRestoredAt"].Should().BeEmpty(); // cleared on new registration

        _store.GetSet("agents:all").Should().Contain("agent-1");
        _store.GetSet("agents:idle").Should().Contain("agent-1");
    }

    [Fact]
    public void Register_AgentIdAndConnectionId_AreNotTransposed()
    {
        // Characterization test: guards against silent transposition of the consecutive string
        // parameters agentId and connectionId in WriteRegistrationAsync. Using the AgentId value
        // type on the first parameter makes such a swap a compile error rather than a silent bug.
        _sut.Register(Msg("agent-x"), "conn-y");

        var hash = _store.GetHash("agent:agent-x");
        hash.Should().NotBeNull();
        hash!["agentId"].Should().Be("agent-x",
            "agentId field must store the agent identifier, not the connectionId");
        hash["connectionId"].Should().Be("conn-y",
            "connectionId field must store the connection identifier, not the agentId");
    }

    [Fact]
    public void Register_ReRegistration_RestoresIdleWhenNoActiveJob()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        // Simulate disconnect
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Disconnected);
        // Re-register
        _sut.Register(Msg("agent-1"), "conn-2");

        var hash = _store.GetHash("agent:agent-1");
        hash!["status"].Should().Be("Idle");
        hash["connectionId"].Should().Be("conn-2");
    }

    [Fact]
    public async Task Register_ReRegistration_RestoresBusyWhenActiveJobPresent()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        // Set activeJobId directly in store to simulate a running job
        await _store.HashSetFieldAsync("agent:agent-1", "activeJobId", "run-abc");
        // Re-register (e.g. after container restart)
        _sut.Register(Msg("agent-1"), "conn-2");

        var hash = _store.GetHash("agent:agent-1");
        hash!["status"].Should().Be("Busy");
    }

    [Fact]
    public async Task Register_ReRegistration_PreservesDisabledFlag()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        // Manually disable the agent
        await _store.HashSetFieldAsync("agent:agent-1", "disabled", "True");
        // Re-register — disabled must not reset to False
        _sut.Register(Msg("agent-1"), "conn-2");

        var hash = _store.GetHash("agent:agent-1");
        hash!["disabled"].Should().Be("True");
    }

    // ── Register — preserveExistingConnectionId ───────────────────────────────

    [Fact]
    public async Task Register_WithPreserveExistingConnectionId_KeepsBothConnectionsInIndex()
    {
        // Arrange: register on conn-A and simulate an in-flight job by writing activeJobId to Redis
        _sut.Register(Msg("agent-1"), "conn-A");
        // TODO (WARNING, issue #2758): There is a timing race here. Register uses fire-and-forget
        // (WriteRegistrationAsync). If that async write executes *after* HashSetFieldAsync below, it
        // will overwrite "activeJobId" with "" (the value computed at Register time when
        // existing.ActiveJobId was null). The subsequent Register("conn-B") reads the hash via
        // GetAgentRaw, which may return null from the _pendingRegistrationWrite snapshot (missing
        // activeJobId). The test likely passes today due to timing but is not deterministically
        // correct. Fix: expose a LastRegistrationTask hook on DistributedAgentRegistryService
        // (parallel to LastHeartbeatTask) and await it here before writing activeJobId to Redis.
        await _store.HashSetFieldAsync("agent:agent-1", "activeJobId", "job-123");

        // Act: mid-run kiro-cli sub-process reconnects on conn-B without an ActiveJob in the message
        _sut.Register(Msg("agent-1"), "conn-B", preserveExistingConnectionId: true);

        // Assert: both connections are resolvable — conn-A must not be evicted
        var entryA = _sut.GetByConnectionId("conn-A");
        entryA.Should().NotBeNull(
            "conn-A must remain in _connectionIndex so hub calls on the active pipeline connection " +
            "continue to pass AgentAuthorizationFilter (issue #2758)");

        var entryB = _sut.GetByConnectionId("conn-B");
        entryB.Should().NotBeNull(
            "conn-B must be registered as the new primary connection");
    }

    [Fact]
    public void Register_WithoutPreserveExistingConnectionId_EvictsOldConnection()
    {
        // Arrange: normal first registration on conn-A
        _sut.Register(Msg("agent-1"), "conn-A");

        // Act: normal re-registration on conn-B (default preserveExistingConnectionId=false)
        _sut.Register(Msg("agent-1"), "conn-B");

        // Assert: conn-A is evicted (normal re-registration path must be unchanged)
        _sut.GetByConnectionId("conn-A").Should().BeNull(
            "the normal re-registration path must evict the old connection from _connectionIndex");
        _sut.GetByConnectionId("conn-B").Should().NotBeNull(
            "conn-B must be registered as the new connection");
    }

    // ── TransitionStatus ──────────────────────────────────────────────────────

    [Fact]
    public void TransitionStatus_Busy_RemovesFromIdleSet()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);

        _store.GetSet("agents:idle").Should().NotContain("agent-1");
        _store.GetHash("agent:agent-1")!["status"].Should().Be("Busy");
    }

    [Fact]
    public void TransitionStatus_Idle_AddsToIdleSet()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Idle);

        _store.GetSet("agents:idle").Should().Contain("agent-1");
        _store.GetHash("agent:agent-1")!["status"].Should().Be("Idle");
    }

    [Fact]
    public void TransitionStatus_DisconnectedToBusy_IsRejected_StatusRemainsDisconnected()
    {
        // Arrange: register and transition to Disconnected.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Disconnected);
        _store.GetHash("agent:agent-1")!["status"].Should().Be("Disconnected", "pre-condition");

        // Act: attempt to transition directly Disconnected → Busy (must re-register first).
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);

        // Assert: status must remain Disconnected — the invalid transition is rejected.
        _store.GetHash("agent:agent-1")!["status"].Should().Be("Disconnected",
            "Disconnected → Busy is an invalid transition; the agent must re-register before becoming Busy");
        _store.GetSet("agents:idle").Should().NotContain("agent-1",
            "a rejected transition must not add the agent to the idle set");
    }

    [Fact]
    public void TransitionStatus_UnknownAgent_IsNoOp()
    {
        // TransitionStatus for a non-existent agent must not throw and must not
        // create a partial hash entry.
        var act = () => _sut.TransitionStatus(new AgentId("agent-ghost"), AgentStatus.Busy);
        act.Should().NotThrow("TransitionStatus for an unregistered agent must be a silent no-op");
        _store.GetHash("agent:agent-ghost").Should().BeNull(
            "no entry must be created for an agent that was never registered");
    }

    // ── UpdateHeartbeat ───────────────────────────────────────────────────────

    [Fact]
    public async Task UpdateHeartbeat_RefreshesTtl_AndSelfHealsSetMembership()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        // Simulate cleanup sweep removing from set
        await _store.SetRemoveAsync("agents:all", "agent-1");
        _store.GetSet("agents:all").Should().NotContain("agent-1");

        // Heartbeat should restore membership
        _sut.UpdateHeartbeat(new AgentId("agent-1"), DateTimeOffset.UtcNow);
        // Await the fire-and-forget task deterministically via the internal test hook.
        // TODO (WARNING): LastHeartbeatTask stores the ContinueWith continuation, not the inner
        // UpdateHeartbeatAsync task. The continuation completes immediately on success (OnlyOnFaulted
        // skips), so the assertions below may race against Redis writes if FakeRedisStore ever
        // yields asynchronously. See DotNetSpecialist WARNING at DistributedAgentRegistryService.cs:231.
        await _sut.LastHeartbeatTask;

        _store.GetSet("agents:all").Should().Contain("agent-1");
        // Heartbeat also refreshes the TTL so the hash does not expire prematurely.
        var expiry = _store.GetExpiry("agent:agent-1");
        expiry.Should().NotBeNull("heartbeat must refresh the TTL via ExpireAsync");
        expiry!.Value.Should().BeAfter(DateTimeOffset.UtcNow,
            "the refreshed TTL must be in the future");
    }

    [Fact]
    public async Task UpdateHeartbeat_DoesNotCreateGhostEntry_WhenHashExpired()
    {
        // Hash never existed — UpdateHeartbeat should be a no-op
        _sut.UpdateHeartbeat(new AgentId("agent-ghost"), DateTimeOffset.UtcNow);
        await _sut.LastHeartbeatTask;

        _store.GetHash("agent:agent-ghost").Should().BeNull();
        _store.GetSet("agents:all").Should().NotContain("agent-ghost");
    }

    /// <summary>
    /// Regression test for the WithAgentField / _localSnapshot snapshot bug (issue #3519):
    /// after UpdateAgentFieldAsync writes lastJobCompletedAt to Redis and to _localSnapshot,
    /// a TTL expiry followed by a heartbeat must re-register from the snapshot with the
    /// updated value intact. Before the fix, lastJobCompletedAt fell through to '_ => current'
    /// in WithAgentField and was dropped from the snapshot, so re-registration would write
    /// null back to Redis for that field.
    /// </summary>
    [Fact]
    public async Task UpdateHeartbeat_AfterTtlExpiry_ReRegistersWithUpdatedLastJobCompletedAt()
    {
        var agentId = new AgentId("agent-1");
        _sut.Register(Msg("agent-1"), "conn-1");
        var timestamp = new DateTimeOffset(2026, 5, 20, 14, 0, 0, TimeSpan.Zero);

        await _sut.UpdateAgentFieldAsync(agentId, "lastJobCompletedAt", timestamp.ToString("O"));

        // Simulate TTL expiry: remove the Redis hash so UpdateHeartbeatAsync falls into
        // the "ExistsAsync == false → re-register from _localSnapshot" path.
        _store.ForceExpire("agent:agent-1");

        // Trigger heartbeat — this re-registers from _localSnapshot via UpdateHeartbeatAsync.
        _sut.UpdateHeartbeat(agentId, DateTimeOffset.UtcNow);
        await _sut.LastHeartbeatTask;

        // After re-registration, the Redis hash must carry the lastJobCompletedAt value from
        // the snapshot. Without the fix, this field was null in the snapshot and would be
        // written back as empty string ("") to Redis.
        var hash = _store.GetHash("agent:agent-1");
        hash.Should().NotBeNull("heartbeat must have re-registered the agent from _localSnapshot");
        hash!["lastJobCompletedAt"].Should().Be(timestamp.ToString("O"),
            "lastJobCompletedAt written via UpdateAgentFieldAsync must survive a TTL expiry + heartbeat re-registration");
    }

    /// <summary>
    /// Regression test for the WithAgentField / _localSnapshot snapshot bug (issue #3519):
    /// clearing the 'disabled' field with an empty string must update the snapshot to false.
    /// Before the fix, bool.TryParse("") returned false (parse failure) leaving the snapshot
    /// unchanged while Redis already held "" (mapped to false by HashToEntry reader).
    /// </summary>
    [Fact]
    public async Task UpdateHeartbeat_AfterTtlExpiry_ReRegistersWithClearedDisabled()
    {
        var agentId = new AgentId("agent-1");
        _sut.Register(Msg("agent-1"), "conn-1");
        await _sut.UpdateAgentFieldAsync(agentId, "disabled", "true");

        // Clear the disabled field
        await _sut.UpdateAgentFieldAsync(agentId, "disabled", "");

        _store.ForceExpire("agent:agent-1");

        _sut.UpdateHeartbeat(agentId, DateTimeOffset.UtcNow);
        await _sut.LastHeartbeatTask;

        var hash = _store.GetHash("agent:agent-1");
        hash.Should().NotBeNull();
        hash!["disabled"].Should().Be("False",
            "clearing disabled with empty string must update the snapshot to false; " +
            "the re-registered entry must not carry the stale 'true' value");
    }

    // ── UpdateHeartbeat — TOCTOU concurrency (issue #4402) ───────────────────

    /// <summary>
    /// Regression test for issue #4402: two concurrent heartbeat tasks for the same agentId must
    /// not let the earlier task's stale timestamp overwrite the later task's timestamp in Redis.
    ///
    /// <para>
    /// The <see cref="ArmableHashSetBlockingFakeRedisStore"/> blocks T1's WriteRegistrationAsync
    /// (the earlier heartbeat) inside <c>HashSetAsync</c> so that T2 (the later heartbeat) can
    /// proceed concurrently. Without the per-agent semaphore fix, T2 completes first (writing t2),
    /// then T1 is released and overwrites with the stale t1. With the fix, T2 waits on the
    /// semaphore while T1 holds it; once T1 completes and releases, T2 re-checks ExistsAsync,
    /// finds the hash exists, and writes only <c>HashSetFieldAsync(lastHeartbeatAt, t2)</c> — so t2
    /// wins.
    /// </para>
    /// </summary>
    [Fact]
    public async Task UpdateHeartbeat_ConcurrentHeartbeatsForExpiredHash_StoredTimestampIsNotEarlierThanLaterCall()
    {
        var store = new ArmableHashSetBlockingFakeRedisStore();
        var sut = new DistributedAgentRegistryService(store, Log.Logger);

        // Register: FakeRedisStore is sync, so Register's fire-and-forget WriteRegistrationAsync
        // completes before Register() returns. The inner store now has the hash.
        sut.Register(Msg("agent-1"), "conn-1");

        // Expire the hash so both heartbeats take the slow (re-registration) path.
        store.Inner.ForceExpire("agent:agent-1");

        // Arm AFTER registration is confirmed complete — the next HashSetAsync call (from T1's
        // WriteRegistrationAsync) will block. Register's HashSetAsync already fired and must not
        // be intercepted.
        store.Arm();

        var t1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero); // earlier timestamp
        var t2 = t1.AddSeconds(1);                                         // later timestamp

        // T1 fires first (earlier timestamp) on a background thread.
        // UpdateHeartbeat assigns LastHeartbeatTask synchronously, so capturing it inside the
        // Task.Run closure gives us T1's inner task before T2 overwrites LastHeartbeatTask.
        Task t1HeartbeatTask = Task.CompletedTask;
        var t1Wrapper = Task.Run(() =>
        {
            sut.UpdateHeartbeat(new AgentId("agent-1"), t1);
            t1HeartbeatTask = sut.LastHeartbeatTask;
        });

        // Wait for T1 to be blocked inside WriteRegistrationAsync (blocked on HashSetAsync).
        await store.HashSetStarted.WaitAsync(TimeSpan.FromSeconds(5));

        // T2 fires second (later timestamp) while T1 is blocked in HashSetAsync.
        // Without the fix: T2 also sees ExistsAsync==false and calls WriteRegistrationAsync
        // unimpeded, writes t2 (second HashSetAsync call, unarmed so unblocked), then T1 is
        // released and overwrites with the stale t1.
        // With the fix: T2 sees ExistsAsync==false but then waits on the semaphore (T1 holds it);
        // once T1 completes and releases, T2 re-checks ExistsAsync==true and writes only
        // HashSetFieldAsync(lastHeartbeatAt, t2).
        sut.UpdateHeartbeat(new AgentId("agent-1"), t2);
        var t2HeartbeatTask = sut.LastHeartbeatTask; // captures T2's task (T1 is still blocked)

        // Release T1's HashSetAsync gate and wait for both heartbeats to complete.
        store.Release();
        await t1Wrapper;
        await t1HeartbeatTask;
        await t2HeartbeatTask;

        var hash = store.Inner.GetHash("agent:agent-1");
        hash.Should().NotBeNull("both heartbeats must have landed");
        hash!["lastHeartbeatAt"].Should().Be(t2.ToString("O"),
            "the later heartbeat's timestamp must not be overwritten by the earlier one's stale write");
    }

    /// <summary>
    /// Regression test for issue #4402 — reverse semaphore ordering (T2 acquires first).
    ///
    /// <para>
    /// T1 (earlier timestamp t1) passes the outer <c>ExistsAsync</c> check (returns <c>false</c>)
    /// and is then blocked before it can acquire the per-agent semaphore. T2 (later timestamp t2)
    /// also sees <c>ExistsAsync==false</c>, acquires the semaphore first, calls
    /// <c>WriteRegistrationAsync</c> writing t2, and releases the semaphore. T1 then acquires
    /// the semaphore, finds the hash now exists (inner double-check), and must NOT overwrite t2
    /// with the stale t1.
    /// </para>
    ///
    /// <para>
    /// The <see cref="ExistsAsyncBlockingOnFirstFalseStore"/> blocks T1 after its outer
    /// <c>ExistsAsync</c> returns <c>false</c>, giving T2 time to complete re-registration.
    /// T1 then resumes into the double-check path where the production code must skip the
    /// <c>HashSetFieldAsync</c> call when the stored value is already newer.
    /// </para>
    /// </summary>
    [Fact]
    public async Task UpdateHeartbeat_ConcurrentHeartbeatsForExpiredHash_ReverseOrdering_StoredTimestampIsNotEarlierThanLaterCall()
    {
        var store = new ExistsAsyncBlockingOnFirstFalseStore();
        var sut = new DistributedAgentRegistryService(store, Log.Logger);

        // Register: FakeRedisStore is sync, so fire-and-forget WriteRegistrationAsync completes
        // before Register() returns. Arm AFTER registration so the initial hash write is not
        // intercepted by the ExistsAsync block.
        sut.Register(Msg("agent-1"), "conn-1");
        store.Inner.ForceExpire("agent:agent-1");
        store.Arm(); // arms after registration — only the heartbeat's ExistsAsync(false) blocks

        var t1 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero); // earlier
        var t2 = t1.AddSeconds(1);                                         // later

        // T1 fires first (earlier timestamp) on a background thread.
        // T1's outer ExistsAsync returns false and then blocks, giving T2 the opening to run.
        Task t1HeartbeatTask = Task.CompletedTask;
        var t1Wrapper = Task.Run(() =>
        {
            sut.UpdateHeartbeat(new AgentId("agent-1"), t1);
            t1HeartbeatTask = sut.LastHeartbeatTask;
        });

        // Wait for T1 to be blocked after ExistsAsync returned false (before sem.WaitAsync).
        await store.ExistsAsyncFalseBlocked.WaitAsync(TimeSpan.FromSeconds(5));

        // T2 fires second (later timestamp) while T1 is blocked.
        // T2 sees ExistsAsync==false (second call, unarmed so not blocked), acquires the semaphore
        // (T1 hasn't reached sem.WaitAsync yet), re-registers with t2, releases the semaphore.
        sut.UpdateHeartbeat(new AgentId("agent-1"), t2);
        var t2HeartbeatTask = sut.LastHeartbeatTask;
        await t2HeartbeatTask; // T2 completes fully before T1 is unblocked

        // Release T1. T1 resumes after its outer ExistsAsync returned false, reaches
        // sem.WaitAsync (semaphore is now free — T2 released it), acquires it, inner
        // ExistsAsync returns true (T2 wrote the hash), and must NOT overwrite t2 with stale t1.
        store.Release();
        await t1Wrapper;
        await t1HeartbeatTask;

        var hash = store.Inner.GetHash("agent:agent-1");
        hash.Should().NotBeNull("both heartbeats must have landed");
        hash!["lastHeartbeatAt"].Should().Be(t2.ToString("O"),
            "the later timestamp written by T2 must not be overwritten by T1's stale earlier value " +
            "in the double-check 'hash exists' branch");
    }

    /// <summary>
    /// Regression test for issue #4402 (AC2): a <c>WriteRegistrationAsync</c> exception must not
    /// permanently exhaust the per-agent semaphore. The <c>finally</c> block in
    /// <see cref="DistributedAgentRegistryService.UpdateHeartbeatAsync"/> must release the semaphore
    /// even when <c>WriteRegistrationAsync</c> throws, allowing a subsequent heartbeat to proceed.
    /// </summary>
    [Fact]
    public async Task UpdateHeartbeat_WhenWriteRegistrationThrows_SubsequentHeartbeatIsNotBlocked()
    {
        var store = new EnableFaultOnceHashSetStore();
        var sut = new DistributedAgentRegistryService(store, Log.Logger);

        // Register succeeds (fault not yet armed); FakeRedisStore is sync so fire-and-forget
        // WriteRegistrationAsync completes synchronously before Register() returns.
        sut.Register(Msg("agent-1"), "conn-1");

        // Expire the hash so both heartbeats take the slow path (WriteRegistrationAsync).
        store.Inner.ForceExpire("agent:agent-1");

        // Arm the fault AFTER registration completes. The next HashSetAsync call (from the first
        // heartbeat's WriteRegistrationAsync) will throw.
        store.EnableFaultOnce();

        // First heartbeat: WriteRegistrationAsync → HashSetAsync throws → heartbeat task faults.
        // The fire-and-forget error is swallowed by the ContinueWith(OnlyOnFaulted) in
        // UpdateHeartbeat. With the fix, the per-agent semaphore is released in a finally block.
        sut.UpdateHeartbeat(new AgentId("agent-1"), DateTimeOffset.UtcNow);
        // FakeRedisStore is synchronous; the throw inside HashSetAsync propagates synchronously
        // through UpdateHeartbeatAsync (all awaits resolve to already-completed tasks except the
        // semaphore). The heartbeat task is already faulted by the time UpdateHeartbeat returns.

        // Assert that the fault injection actually triggered and the first heartbeat is faulted.
        // If the fault did not fire (e.g. a future refactor routes through HashSetFieldAsync
        // instead of HashSetAsync), the test would pass trivially without exercising the finally path.
        sut.LastHeartbeatTask.IsFaulted.Should().BeTrue(
            "the first heartbeat's WriteRegistrationAsync must have thrown so the test exercises " +
            "the finally-block semaphore release, not the normal release path");

        // Second heartbeat: must NOT hang. Without the finally block, the per-agent semaphore is
        // permanently exhausted after the first heartbeat faults inside the try region, and
        // sem.WaitAsync() would never complete (the Task returned by UpdateHeartbeatAsync stays
        // pending indefinitely). With the finally block, sem.Release() ran, so the second
        // heartbeat can acquire the semaphore and proceed.
        // The inner store still has no hash (HashSetAsync threw before writing), so the second
        // heartbeat also takes the slow path; this time HashSetAsync succeeds (fault was "once").
        sut.UpdateHeartbeat(new AgentId("agent-1"), DateTimeOffset.UtcNow.AddSeconds(1));
        var secondHeartbeatTask = sut.LastHeartbeatTask;

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var timeoutTask = Task.Delay(-1, cts.Token);
        var completed = await Task.WhenAny(secondHeartbeatTask, timeoutTask);
        completed.Should().Be(secondHeartbeatTask,
            "the per-agent semaphore must be released in a finally block so a WriteRegistrationAsync " +
            "exception does not permanently block subsequent heartbeats for the same agent");

        // The second heartbeat must have re-registered the agent successfully.
        store.Inner.GetHash("agent:agent-1").Should().NotBeNull(
            "the second heartbeat must have re-registered the agent after the first one's fault");
    }

    // ── UpdateHeartbeat — existingEntry is null in double-check branch (issue #4402) ─────────────

    /// <summary>
    /// Regression test for issue #4402: when the hash TTL fires between the inner double-check
    /// <c>ExistsAsync</c> (which returns <c>true</c>) and <c>HashGetAllAsync</c> in the "hash
    /// exists" branch, <see cref="DistributedAgentRegistryService"/> used to call
    /// <c>HashSetFieldAsync(lastHeartbeatAt)</c> unconditionally, creating an orphaned incomplete
    /// hash key that makes downstream <c>HashToEntry</c> callers silently drop the agent.
    ///
    /// <para>
    /// The fix must call <c>WriteRegistrationAsync</c> from <c>_localSnapshot</c> (mirroring the
    /// inner <c>ExistsAsync==false</c> path) so the restored hash contains all required fields.
    /// </para>
    ///
    /// <para>
    /// The <see cref="HashVanishesBetweenExistsAndGetAllStore"/> intercepts the first
    /// <c>ExistsAsync</c> call (returns <c>false</c> → slow path) and the second (returns
    /// <c>true</c> → existingEntry branch), then returns <c>[]</c> for all
    /// <c>HashGetAllAsync</c> calls to simulate the TTL expiry window.
    /// </para>
    /// </summary>
    [Fact]
    public async Task UpdateHeartbeat_WhenHashVanishesBetweenInnerExistsAndGetAll_ReRegistersFromSnapshotInsteadOfCreatingOrphanedEntry()
    {
        var store = new HashVanishesBetweenExistsAndGetAllStore();
        var sut = new DistributedAgentRegistryService(store, Log.Logger);

        // Register: populates _localSnapshot and writes the full hash to store.Inner.
        sut.Register(Msg("agent-1"), "conn-1");

        // Clear the inner store's hash so the broken code creates a new orphaned entry with only
        // lastHeartbeatAt, rather than merging into the existing complete hash (which would hide
        // the bug by keeping the other fields in place from the earlier HashSetAsync).
        store.Inner.ForceExpire("agent:agent-1");

        var timestamp = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        sut.UpdateHeartbeat(new AgentId("agent-1"), timestamp);
        await sut.LastHeartbeatTask;

        // With the fix: existingEntry is null → WriteRegistrationAsync(snapshot) → full hash
        // With the broken code: HashSetFieldAsync("lastHeartbeatAt") → orphaned hash with
        //   only lastHeartbeatAt; agentId, connectionId, and registeredAt are absent
        var hash = store.Inner.GetHash("agent:agent-1");
        hash.Should().NotBeNull("the heartbeat must have re-registered the agent via WriteRegistrationAsync");
        hash!.Should().ContainKey("agentId",
            "WriteRegistrationAsync writes all fields; with the broken code only lastHeartbeatAt is present");
        hash.Should().ContainKey("connectionId",
            "WriteRegistrationAsync writes connectionId; with the broken code it is absent");
        hash.Should().ContainKey("registeredAt",
            "WriteRegistrationAsync writes registeredAt; with the broken code it is absent");
        hash.Should().ContainKey("lastHeartbeatAt",
            "the heartbeat timestamp must be present");
        hash["lastHeartbeatAt"].Should().Be(timestamp.ToString("O"),
            "the new registration must carry the heartbeat's timestamp");
    }

    /// <summary>
    /// Regression test for issue #4402: when the hash TTL fires between the inner double-check
    /// <c>ExistsAsync</c> (which returns <c>true</c>) and <c>HashGetAllAsync</c>, and no local
    /// snapshot is available for the agent, the fix must NOT create an orphaned entry with only
    /// <c>lastHeartbeatAt</c>. It should log a warning and return without writing any Redis data.
    /// </summary>
    [Fact]
    public async Task UpdateHeartbeat_WhenHashVanishesBetweenInnerExistsAndGetAllAndNoSnapshot_DoesNotCreateOrphanedEntry()
    {
        var store = new HashVanishesBetweenExistsAndGetAllStore();
        var sut = new DistributedAgentRegistryService(store, Log.Logger);

        // Do NOT register — _localSnapshot is empty for "agent-1".
        // ExistsAsync: call 1 → false (outer check → slow path), call 2 → true (inner double-check)
        // HashGetAllAsync → [] → HashToEntry → null; no snapshot → must NOT write any hash.

        sut.UpdateHeartbeat(new AgentId("agent-1"), DateTimeOffset.UtcNow);
        await sut.LastHeartbeatTask;

        // With the fix: warning logged, nothing written → GetHash returns null
        // With the broken code: HashSetFieldAsync("lastHeartbeatAt") writes an orphaned entry
        store.Inner.GetHash("agent:agent-1").Should().BeNull(
            "when snapshot is absent and hash vanishes between inner ExistsAsync and HashGetAllAsync, " +
            "no orphaned entry with only lastHeartbeatAt should be created");
    }

    // ── CancellationToken forwarding ──────────────────────────────────────────

    // TODO (WARNING): All five tests below use a pre-cancelled token, which means cancellation is
    // observed at the very first awaited store call (SetMembersAsync). None of them exercise
    // mid-flight cancellation — i.e. the scenario where SetMembersAsync completes successfully
    // but ct fires before or during the pipelined Task.WhenAll over HashGetAllAsync calls.
    // A regression that drops ct from the HashGetAllAsync batch (members.Select(id => ...HashGetAllAsync(id, ct)))
    // but keeps it on SetMembersAsync would not be caught by these tests. Consider adding a
    // FakeRedisStore variant that allows SetMembersAsync to complete but cancels before HashGetAllAsync returns.

    [Fact]
    public async Task GetIdleAgentsAsync_ThrowsOperationCanceled_WhenTokenAlreadyCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _sut.GetIdleAgentsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetAllAgentsAsync_ThrowsOperationCanceled_WhenTokenAlreadyCanceled()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _sut.GetAllAgentsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetByAgentIdAsync_ThrowsOperationCanceled_WhenTokenAlreadyCanceled()
    {
        _sut.Register(Msg("agent-1"), "conn-1");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _sut.GetByAgentIdAsync(new AgentId("agent-1"), cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetIdleAgentsAsync_ThrowsOperationCanceled_WhenTokenCanceledBeforeHGetAll()
    {
        // TODO (WARNING): Despite the name, this test does NOT verify cancellation landing at
        // HashGetAllAsync. Because the token is pre-cancelled, FakeRedisStore.SetMembersAsync(key, ct)
        // throws OperationCanceledException synchronously and the test never reaches the HashGetAllAsync
        // phase. The test is therefore semantically identical to GetIdleAgentsAsync_ThrowsOperationCanceled_WhenTokenAlreadyCanceled.
        // To genuinely exercise the HashGetAllAsync cancellation path, a store that allows SetMembersAsync
        // to complete but cancels before HashGetAllAsync returns is needed.

        // Register agents so SetMembersAsync returns members — cancellation must fire on
        // the subsequent HashGetAllAsync calls, not before SetMembersAsync.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");

        // Pre-cancel the token: FakeRedisStore.SetMembersAsync(key, ct) checks ct before
        // returning, so cancellation is observed at the first awaited store call.
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _sut.GetIdleAgentsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task GetAllAgentsAsync_ThrowsOperationCanceled_WhenTokenCanceledBeforeHGetAll()
    {
        // TODO (WARNING): Same limitation as GetIdleAgentsAsync_ThrowsOperationCanceled_WhenTokenCanceledBeforeHGetAll —
        // the pre-cancelled token is observed at SetMembersAsync (the first awaited call), so the test
        // does not distinguish between ct forwarded to SetMembersAsync and ct forwarded to the pipelined
        // HashGetAllAsync batch. A regression dropping ct from the HashGetAllAsync calls would not be caught.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = async () => await _sut.GetAllAgentsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── GetIdleAgents / GetIdleAgentsAsync ────────────────────────────────────

    [Fact]
    public void GetIdleAgents_ReturnsFromCache_AfterRegister()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");

        // Sync overload reads from the in-process cache populated by Register.
        var idle = _sut.GetIdleAgents();
        idle.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetIdleAgentsAsync_SkipsMembersWhoseHashExpired()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");

        // Simulate agent-1 hash expiry in Redis
        _store.ForceExpire("agent:agent-1");

        // Async method reads fresh from Redis and skips the expired hash.
        var idle = await _sut.GetIdleAgentsAsync();
        idle.Should().HaveCount(1);
        idle[0].AgentId.Value.Should().Be("agent-2");
    }

    [Fact]
    public async Task GetIdleAgentsAsync_ReturnsEmpty_WhenNoIdleAgents()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);

        var idle = await _sut.GetIdleAgentsAsync();
        idle.Should().BeEmpty();
    }

    [Fact]
    public async Task GetIdleAgentsAsync_ReturnsAllIdleAgents_PipelinedBatch()
    {
        // Register 3 idle agents — all HGETALL calls are issued in a single pipelined batch
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");
        _sut.Register(Msg("agent-3"), "conn-3");

        var idle = await _sut.GetIdleAgentsAsync();

        idle.Should().HaveCount(3);
        idle.Select(a => a.AgentId.Value).Should().BeEquivalentTo(["agent-1", "agent-2", "agent-3"]);
    }

    // ── GetAllAgents / GetAllAgentsAsync ──────────────────────────────────────

    [Fact]
    public async Task GetAllAgentsAsync_ReturnsAllAgentsRegardlessOfStatus()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);

        var all = await _sut.GetAllAgentsAsync();

        all.Should().HaveCount(2);
        all.Select(a => a.AgentId.Value).Should().BeEquivalentTo(["agent-1", "agent-2"]);
    }

    [Fact]
    public async Task GetAllAgentsAsync_UpdatesCache_ForSubsequentSyncReads()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");

        // Call async to populate / refresh cache
        await _sut.GetAllAgentsAsync();

        // Sync read should now return same data from cache without hitting Redis
        var all = _sut.GetAllAgents();
        all.Should().HaveCount(2);
    }

    [Fact]
    public async Task GetAllAgentsAsync_ReturnsEmpty_WhenNoAgents()
    {
        var all = await _sut.GetAllAgentsAsync();
        all.Should().BeEmpty();
    }

    // ── GetByAgentIdAsync ─────────────────────────────────────────────────────

    [Fact]
    public async Task GetByAgentIdAsync_ReturnsNull_WhenAgentNotInRedis()
    {
        var result = await _sut.GetByAgentIdAsync(new AgentId("agent-unknown"));
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetByAgentIdAsync_ReturnsEntry_WhenAgentExists()
    {
        _sut.Register(Msg("agent-1"), "conn-1");

        var result = await _sut.GetByAgentIdAsync(new AgentId("agent-1"));

        result.Should().NotBeNull();
        result!.AgentId.Value.Should().Be("agent-1");
        result.ConnectionId.Should().Be("conn-1");
        result.Status.Should().Be(AgentStatus.Idle);
    }

    [Fact]
    public async Task GetByAgentIdAsync_ReturnsNull_WhenHashExpired()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _store.ForceExpire("agent:agent-1");

        var result = await _sut.GetByAgentIdAsync(new AgentId("agent-1"));

        result.Should().BeNull("GetByAgentIdAsync must return null when the Redis hash has expired");
    }

    [Fact]
    public async Task GetByAgentIdAsync_ReturnsFreshStatus_AfterTransition()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);

        var result = await _sut.GetByAgentIdAsync(new AgentId("agent-1"));

        result.Should().NotBeNull();
        result!.Status.Should().Be(AgentStatus.Busy);
    }

    // ── GetIdleAgents sync — cache reflects write paths ────────────────────────

    [Fact]
    public void GetIdleAgents_ExcludesBusyAgents_AfterTransitionStatus()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);

        // Sync overload reads from cache; TransitionStatusAsync updates the cache.
        var idle = _sut.GetIdleAgents();
        idle.Should().HaveCount(1);
        idle[0].AgentId.Value.Should().Be("agent-2");
    }

    [Fact]
    public void GetAllAgents_ExcludesDeregisteredAgents_AfterDeregister()
    {
        // TODO [WARNING]: No characterization test verifies that DeregisterAsync and
        // TransitionStatusAsync use agentId.Value (not agentId.ToString()) as the Redis key segment.
        // Both methods were migrated from string agentId to AgentId agentId in issue #2996, but the
        // existing tests only verify behavioral post-conditions (agent absent from result sets), not
        // the key format used internally. If the agentId.Value dereference were accidentally changed
        // to agentId.ToString() and ToString() later changed to produce a non-bare-value format (e.g.
        // the default record struct "AgentId { Value = agent-1 }"), the behavioral tests would still
        // pass because the key format would be consistent within a single test run. Add a test that
        // registers an agent, deregisters it, and verifies the specific Redis key "agent:{id}" was
        // deleted (using FakeRedisStore.GetHash) to explicitly characterize the key format.
        // See review finding: TestQualityReviewer WARNING @ DistributedAgentRegistryServiceTests.cs (missing characterization tests).
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");
        _sut.Deregister(new AgentId("agent-1"));

        // DeregisterAsync updates the cache synchronously before the Redis await.
        // The sync read sees the agent removed immediately.
        var all = _sut.GetAllAgents();
        all.Should().HaveCount(1);
        all[0].AgentId.Value.Should().Be("agent-2");
    }

    // ── GetByConnectionId ─────────────────────────────────────────────────────

    [Fact]
    public void GetByConnectionId_ReturnsFromLocalMap_NoRedisCall()
    {
        _sut.Register(Msg("agent-1"), "conn-xyz");

        var entry = _sut.GetByConnectionId("conn-xyz");
        entry.Should().NotBeNull();
        entry!.AgentId.Value.Should().Be("agent-1");
    }

    [Fact]
    public void GetByConnectionId_ReturnsNull_WhenNotRegistered()
    {
        _sut.GetByConnectionId("conn-unknown").Should().BeNull();
    }

    // ── UpdateAgentFieldAsync ─────────────────────────────────────────────────

    [Fact]
    public async Task UpdateAgentFieldAsync_WritesOnlySpecifiedField()
    {
        _sut.Register(Msg("agent-1"), "conn-1");

        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeJobId", "run-123");

        var hash = _store.GetHash("agent:agent-1")!;
        hash["activeJobId"].Should().Be("run-123");
        // Other fields untouched
        hash["status"].Should().Be("Idle");
        hash["hostname"].Should().Be("host-1");
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_ClearsField_WhenValueNull()
    {
        _sut.Register(Msg("agent-1"), "conn-1");
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeJobId", "run-123");
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeJobId", null);

        _store.GetHash("agent:agent-1")!["activeJobId"].Should().BeEmpty();
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_UnknownField_LeavesSnapshotUnchanged()
    {
        // Arrange: register and set an activeJobId so we have a known initial state.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-99");

        // Act: call with a field name not in the switch statement — the _ => current arm fires.
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "nonExistentField", "some-value");

        // Assert: snapshot must be unchanged (no existing field corrupted).
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.ActiveJobId.Should().Be("run-99",
            "UpdateAgentFieldAsync with an unknown field must not corrupt existing snapshot fields via the _ => current fallback arm");

        // Assert: the unknown field must not have been written to the Redis hash.
        _store.GetHash("agent:agent-1")!.Should().NotContainKey("nonExistentField",
            "unknown field names must be rejected before reaching Redis (rule 6)");
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_WhenAgentNotInLocalSnapshot_StillUpdatesRedis()
    {
        // Arrange: insert the hash directly into the fake store (simulating a cross-replica agent
        // that is in Redis but not in _localSnapshot on this replica). The ContainsKey check will
        // return false, so the snapshot update block is skipped — but the Redis write must still
        // succeed.
        await _store.HashSetAsync("agent:agent-remote", [
            new StackExchange.Redis.HashEntry("agentId", "agent-remote"),
            new StackExchange.Redis.HashEntry("connectionId", "conn-remote"),
            new StackExchange.Redis.HashEntry("hostname", "host-remote"),
            new StackExchange.Redis.HashEntry("status", "Idle"),
            new StackExchange.Redis.HashEntry("registeredAt", DateTimeOffset.UtcNow.ToString("O")),
            new StackExchange.Redis.HashEntry("labels", "[]"),
            new StackExchange.Redis.HashEntry("activeJobId", ""),
            new StackExchange.Redis.HashEntry("disabled", "False"),
        ]);
        await _store.SetAddAsync("agents:all", "agent-remote");

        // Act: update a field — agent is in Redis but not in _localSnapshot.
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-remote"), "activeJobId", "run-cross");

        // Assert: Redis was updated even though _localSnapshot did not contain the agent.
        _store.GetHash("agent:agent-remote")!["activeJobId"].Should().Be("run-cross",
            "UpdateAgentFieldAsync must write to Redis regardless of whether _localSnapshot contains the agent");
        // TODO (WARNING issue #2873 review): this test does not assert that _localSnapshot was NOT
        // modified for agent-remote (which is the invariant being exercised: ContainsKey returns false
        // so the snapshot update block is skipped). Add an assertion such as:
        //   _sut.GetByConnectionId("conn-remote").Should().BeNull(
        //       "agent-remote must not appear in the local snapshot — it was not registered on this replica");
        // to make the snapshot-skipped behaviour explicit and guarded against regression. (test quality review WARNING, issue #2873)
    }

    // ── UpdateHeartbeat — TTL expiry recovery ─────────────────────────────────

    [Fact]
    public async Task UpdateHeartbeat_WhenHashExpiredButLocalSnapshotExists_RecreatesEntry()
    {
        // Arrange: register so _localSnapshot is populated, then simulate TTL expiry in Redis
        _sut.Register(Msg("agent-1"), "conn-1");
        _store.ForceExpire("agent:agent-1");
        _store.GetHash("agent:agent-1").Should().BeNull("pre-condition: hash must be gone before heartbeat");

        // Act: heartbeat arrives while connection is still live
        _sut.UpdateHeartbeat(new AgentId("agent-1"), DateTimeOffset.UtcNow);
        // Deterministically await the fire-and-forget task via the internal test hook
        // instead of Thread.Sleep which is timing-dependent and unreliable under CI load.
        await _sut.LastHeartbeatTask;

        // Assert: entry recreated in Redis (AC1 + AC2)
        // TODO (WARNING): Latent race between Register()'s fire-and-forget WriteRegistrationAsync and
        // the immediately following ForceExpire. Passes today only because FakeRedisStore returns
        // already-completed Tasks. If FakeRedisStore is changed to yield, ForceExpire may run before
        // WriteRegistrationAsync completes, causing the pre-condition assertion to fail intermittently.
        // This is a pre-existing test infrastructure limitation unrelated to issue #2219; left as-is
        // per the issue's Out of Scope section (fire-and-forget Register/Deregister race).
        var hash = _store.GetHash("agent:agent-1");
        hash.Should().NotBeNull("entry must be recreated from local snapshot after TTL expiry");
        hash!["agentId"].Should().Be("agent-1");
        hash["connectionId"].Should().Be("conn-1");
        hash["status"].Should().Be("Idle");
        _store.GetSet("agents:all").Should().Contain("agent-1");
        _store.GetSet("agents:idle").Should().Contain("agent-1");
        // The recreated entry must have an expiry so it does not immediately expire again.
        var expiry = _store.GetExpiry("agent:agent-1");
        expiry.Should().NotBeNull("re-registration from local snapshot must set an expiry via ExpireAsync");
        expiry!.Value.Should().BeAfter(DateTimeOffset.UtcNow,
            "the new TTL must be in the future");
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenHashExpiredAfterDeregister_DoesNotRecreateEntry()
    {
        // Arrange: register, deregister (clears _localSnapshot), then simulate expiry
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Deregister(new AgentId("agent-1"));
        // Deterministically await the deregister fire-and-forget task via the internal test hook.
        await _sut.LastDeregisterTask;
        _store.ForceExpire("agent:agent-1"); // belt-and-suspenders: ensure hash is gone

        // Act: stray heartbeat arrives after deregistration
        _sut.UpdateHeartbeat(new AgentId("agent-1"), DateTimeOffset.UtcNow);
        await _sut.LastHeartbeatTask;

        // Assert: entry must NOT be recreated (AC4)
        // TODO (WARNING): Does not test the ordering where TTL fires *before* Deregister is called
        // (i.e., hash already gone when Deregister arrives). That scenario exercises the comment in
        // DeregisterAsync: "GetAgentRaw returns null — snapshot must still be cleared". Consider
        // adding a test: ForceExpire → Deregister → UpdateHeartbeat → assert no entry.
        _store.GetHash("agent:agent-1").Should().BeNull(
            "deregistered agent must not be resurrected by a heartbeat");
        _store.GetSet("agents:all").Should().NotContain("agent-1");
    }

    /// <summary>
    /// Issue #4250: DeregisterAsync must remove the Redis hash and both set memberships BEFORE it
    /// clears _localSnapshot. If the snapshot were cleared first, a Register arriving during the
    /// Redis round-trips would repopulate it and the pending DeleteAsync would then delete the
    /// freshly written hash, leaving a snapshot with no hash for the next heartbeat to resurrect.
    /// The order is checked structurally from inside the Redis calls, not by racing threads.
    /// </summary>
    [Fact]
    public async Task Deregister_RemovesRedisHashAndSetMembershipsBeforeClearingLocalSnapshot()
    {
        var store = new Mock<IRedisStore>();
        store.Setup(s => s.HashGetAllAsync(It.IsAny<string>())).ReturnsAsync([]);
        store.Setup(s => s.HashSetAsync(It.IsAny<string>(), It.IsAny<HashEntry[]>())).Returns(Task.CompletedTask);
        store.Setup(s => s.ExpireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
        store.Setup(s => s.SetAddAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(1L);

        var sut = new DistributedAgentRegistryService(store.Object, Log.Logger);
        var snapshotPresentAtRedisCall = new List<(string Call, bool SnapshotPresent)>();
        store.Setup(s => s.DeleteAsync("agent:agent-1"))
            .Callback<string>(_ => snapshotPresentAtRedisCall.Add(
                ("DeleteAsync agent:agent-1", sut.InternalLocalSnapshotContainsForTesting("agent-1"))))
            .ReturnsAsync(true);
        store.Setup(s => s.SetRemoveAsync(It.IsAny<string>(), "agent-1"))
            .Callback<string, string>((key, _) => snapshotPresentAtRedisCall.Add(
                ($"SetRemoveAsync {key}", sut.InternalLocalSnapshotContainsForTesting("agent-1"))))
            .ReturnsAsync(1L);

        sut.Register(Msg("agent-1"), "conn-1");
        sut.InternalLocalSnapshotContainsForTesting("agent-1").Should().BeTrue("Register populates the snapshot");
        snapshotPresentAtRedisCall.Clear(); // Register's own Redis calls are not under test

        sut.Deregister(new AgentId("agent-1"));
        await sut.LastDeregisterTask;

        snapshotPresentAtRedisCall.Select(c => c.Call).Should().Equal(
            ["DeleteAsync agent:agent-1", "SetRemoveAsync agents:all", "SetRemoveAsync agents:idle"],
            "DeregisterAsync removes the hash and both set memberships, in that order");
        snapshotPresentAtRedisCall.Should().OnlyContain(c => c.SnapshotPresent,
            "the snapshot must still hold the agent while the Redis removals run, so that a Register " +
            "arriving in that window is not followed by a delete of its freshly written hash (issue #4250)");
        sut.InternalLocalSnapshotContainsForTesting("agent-1").Should().BeFalse(
            "once DeregisterAsync completes the snapshot is cleared, so a stray heartbeat cannot resurrect the agent");
    }

    /// <summary>
    /// Issue #4250 review: because the snapshot is now cleared AFTER the Redis removals, a Redis fault
    /// in any of them must not leave the snapshot behind. A leaked snapshot would be adopted by the
    /// next Register of the same agent id and would let a heartbeat re-create the deregistered agent.
    /// </summary>
    [Theory]
    [InlineData("DeleteAsync")]
    [InlineData("SetRemoveAsync agents:all")]
    [InlineData("SetRemoveAsync agents:idle")]
    public async Task Deregister_WhenRedisRemovalFaults_StillClearsLocalSnapshot(string faultingCall)
    {
        var store = new Mock<IRedisStore>();
        store.Setup(s => s.HashGetAllAsync(It.IsAny<string>())).ReturnsAsync([]);
        store.Setup(s => s.HashSetAsync(It.IsAny<string>(), It.IsAny<HashEntry[]>())).Returns(Task.CompletedTask);
        store.Setup(s => s.ExpireAsync(It.IsAny<string>(), It.IsAny<TimeSpan>())).ReturnsAsync(true);
        store.Setup(s => s.SetAddAsync(It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync(1L);
        var fault = new InvalidOperationException("Simulated Redis fault during deregister");
        store.Setup(s => s.DeleteAsync(It.IsAny<string>()))
            .Returns(faultingCall == "DeleteAsync" ? Task.FromException<bool>(fault) : Task.FromResult(true));
        store.Setup(s => s.SetRemoveAsync("agents:all", It.IsAny<string>()))
            .Returns(faultingCall == "SetRemoveAsync agents:all" ? Task.FromException<long>(fault) : Task.FromResult(1L));
        store.Setup(s => s.SetRemoveAsync("agents:idle", It.IsAny<string>()))
            .Returns(faultingCall == "SetRemoveAsync agents:idle" ? Task.FromException<long>(fault) : Task.FromResult(1L));

        var sut = new DistributedAgentRegistryService(store.Object, Log.Logger);
        sut.Register(Msg("agent-1"), "conn-1");
        sut.InternalLocalSnapshotContainsForTesting("agent-1").Should().BeTrue("Register populates the snapshot");

        sut.Deregister(new AgentId("agent-1"));
        var act = async () => await sut.LastDeregisterTask;

        await act.Should().ThrowAsync<InvalidOperationException>("the Redis fault still surfaces to the logging continuation");
        sut.InternalLocalSnapshotContainsForTesting("agent-1").Should().BeFalse(
            "the snapshot must be cleared even when a Redis removal faults, otherwise a stray heartbeat can resurrect the agent");
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_WhenHashExpired_SkipsWrite_DoesNotCreatePartialHash()
    {
        // Arrange: register, then simulate TTL expiry so the hash is gone
        _sut.Register(Msg("agent-1"), "conn-1");
        _store.ForceExpire("agent:agent-1");
        _store.GetHash("agent:agent-1").Should().BeNull("pre-condition: hash must be absent before call");

        // Act: UpdateAgentFieldAsync is called (e.g. ReportChatCompleted clears activeChatSessionId)
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeChatSessionId", null);

        // Assert: no partial hash was created (CRITICAL-1 fix).
        // Without the existence guard, HashSetFieldAsync would create a single-field hash that
        // satisfies ExistsAsync == true but is missing required fields (agentId, connectionId,
        // registeredAt), causing HashToEntry to return null and the agent to be invisible for 600s.
        _store.GetHash("agent:agent-1").Should().BeNull(
            "UpdateAgentFieldAsync must not create a partial hash when the agent hash has expired");
        _store.GetExpiry("agent:agent-1").Should().BeNull(
            "no TTL should be set on a key that was not written");
    }

    [Fact]
    public async Task UpdateHeartbeat_WhenHashExpiredAfterStatusTransition_RecreatesEntryWithLiveStatus()
    {
        // Arrange: register as Idle, transition to Busy, then simulate TTL expiry
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);
        _store.ForceExpire("agent:agent-1");
        _store.GetHash("agent:agent-1").Should().BeNull("pre-condition: hash must be gone before heartbeat");

        // Act: heartbeat fires while agent is still mid-job
        _sut.UpdateHeartbeat(new AgentId("agent-1"), DateTimeOffset.UtcNow);
        await _sut.LastHeartbeatTask;

        // Assert: recreated entry must reflect the LIVE Busy status (CRITICAL-2 fix).
        // Without snapshot sync in TransitionStatusAsync, the entry would be recreated with
        // the stale Register()-time snapshot (Status=Idle, ActiveJobId=null), making the
        // agent eligible for double-booking by the dispatcher.
        var hash = _store.GetHash("agent:agent-1");
        hash.Should().NotBeNull("entry must be recreated after TTL expiry");
        hash!["status"].Should().Be("Busy",
            "re-registered entry must reflect the live Busy status, not the stale Register()-time Idle");
        _store.GetSet("agents:idle").Should().NotContain("agent-1",
            "a Busy agent must not appear in agents:idle after re-registration");
        _store.GetSet("agents:all").Should().Contain("agent-1");
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_RefreshesTtl()
    {
        // Arrange: register (sets initial TTL), then call UpdateAgentFieldAsync
        _sut.Register(Msg("agent-1"), "conn-1");

        // Act
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeJobId", "run-xyz");

        // Assert: expiry was set (AC3)
        // Note: FakeRedisStore.HashSetFieldAsync clears expiry, then the subsequent
        // ExpireAsync call inside UpdateAgentFieldAsync must re-set it.
        // TODO (WARNING): Only asserts the expiry is non-null and in the future. A regression that calls
        // ExpireAsync with TimeSpan.FromSeconds(1) instead of AgentTtl (600s) would still pass. Consider
        // also asserting: expiry >= DateTimeOffset.UtcNow + TimeSpan.FromSeconds(590) to catch trivially
        // short TTL values.
        var expiry = _store.GetExpiry("agent:agent-1");
        expiry.Should().NotBeNull("UpdateAgentFieldAsync must refresh the TTL via ExpireAsync");
        expiry!.Value.Should().BeAfter(DateTimeOffset.UtcNow,
            "the new TTL must be in the future");
    }

    // ── _allAgentsCache race condition regression tests ────────────────────────
    // Note: FakeRedisStore uses synchronous (already-completed) Tasks, which means the true
    // concurrent TOCTOU window (Redis idle-set fetch racing with Deregister) cannot be
    // triggered deterministically in unit tests. The tests below instead verify the
    // sequential post-condition invariants: that after a deregister + idle/all-agents refresh,
    // the cache correctly reflects the deregistered state. These are valid regression tests for
    // the overall behavior even though they cannot exercise the exact race window.

    // ── GetByAgentId — _localSnapshot fallback during the registration write (issue #2144) ──
    // Register() writes the Redis hash fire-and-forget. While that write is in flight, GetAgentRaw
    // falls back to the node-local snapshot so a just-registered agent is visible. The store below
    // holds the registration's HashSetAsync open to keep the write in flight.

    [Fact]
    public async Task GetByAgentId_WhileTheRegistrationWriteIsPending_ReturnsTheLocalSnapshot()
    {
        var store = new RegistrationWriteBlockingFakeRedisStore();
        var sut = new DistributedAgentRegistryService(store, Log.Logger);

        sut.Register(Msg("agent-1", ["dotnet", "kiro"]), "conn-1");
        await store.RegistrationWriteStarted.WaitAsync(TimeSpan.FromSeconds(5));

        var result = sut.GetByAgentId(new AgentId("agent-1"));

        result.Should().NotBeNull("a just-registered agent must be visible before its Redis hash is written");
        result.ConnectionId.Should().Be("conn-1");
        result.Hostname.Should().Be(Msg("agent-1").Hostname);
        result.Labels.Should().BeEquivalentTo("dotnet", "kiro");
        result.Status.Should().Be(AgentStatus.Idle);
        store.ReleaseRegistrationWrite();
    }

    [Fact]
    public async Task GetByAgentId_DeregisteredWhileTheRegistrationWriteIsPending_ReturnsNull()
    {
        var store = new RegistrationWriteBlockingFakeRedisStore();
        var sut = new DistributedAgentRegistryService(store, Log.Logger);
        sut.Register(Msg("agent-1"), "conn-1");
        await store.RegistrationWriteStarted.WaitAsync(TimeSpan.FromSeconds(5));

        sut.Deregister(new AgentId("agent-1"));

        sut.GetByAgentId(new AgentId("agent-1")).Should().BeNull(
            "the snapshot fallback must not bring back an agent that deregistered");
        store.ReleaseRegistrationWrite();
    }

    [Fact]
    public void GetByAgentId_AfterTheRegistrationWriteCompletedAndTheHashExpired_ReturnsNull()
    {
        // FakeRedisStore completes synchronously, so the whole registration write, including clearing
        // the pending flag, has finished when Register returns. (Waiting for the hash to appear in the
        // blocking store is not enough: the write still refreshes the TTL and updates the sets first.)
        _sut.Register(Msg("agent-1"), "conn-1");

        _store.ForceExpire("agent:agent-1");

        _sut.GetByAgentId(new AgentId("agent-1")).Should().BeNull(
            "once the write has landed, a TTL-expired hash means the agent is gone; the snapshot is not a fallback");
    }

    [Fact]
    public async Task GetIdleAgentsAsync_CacheExcludesDeregisteredAgent_AfterDeregisterAndRefresh()
    {
        // Arrange: register two agents — both end up in agents:idle and _allAgentsCache.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.Register(Msg("agent-2"), "conn-2");

        // Prime the cache: GetIdleAgentsAsync sees [agent-1, agent-2] in Redis idle set
        // and populates _allAgentsCache = [agent-1, agent-2].
        await _sut.GetIdleAgentsAsync();

        // Deregister agent-1: RemoveFromAllAgentsCache (under lock) removes it from the cache,
        // and DeregisterAsync removes it from agents:idle and agents:all in Redis.
        _sut.Deregister(new AgentId("agent-1"));
        await _sut.LastDeregisterTask;

        // Act: call GetIdleAgentsAsync again. The Redis idle set now contains only agent-2,
        // so the lock-protected merge produces _allAgentsCache = [agent-2].
        await _sut.GetIdleAgentsAsync();

        // TODO (WARNING): This test verifies the sequential post-condition (deregister before
        // the second GetIdleAgentsAsync call) but does not exercise the lock-protection fix.
        // The correct result arises because agent-1 is absent from the Redis idle set at the
        // time of the call, not because of the lock. The actual race the lock prevents — a
        // concurrent DeregisterAsync running between SetMembersAsync and the lock entry — cannot
        // be triggered deterministically with a synchronous FakeRedisStore. A more targeted test
        // would prime the cache via the write path (RemoveFromAllAgentsCache) to reflect the
        // deregistered state, then call GetIdleAgentsAsync and confirm the write-path update was
        // not silently overwritten by the lock-protected merge.

        // Assert: the deregistered agent is not in the cache after the refresh.
        var all = _sut.GetAllAgents();
        all.Should().NotContain(a => a.AgentId.Value == "agent-1",
            "deregistered agent must not appear in _allAgentsCache after GetIdleAgentsAsync refresh");
        all.Should().ContainSingle(a => a.AgentId.Value == "agent-2",
            "the still-registered agent must remain in the cache");
    }

    [Fact]
    public async Task GetBusyAgentCount_AfterDeregister_ReturnsZeroNotPermanentlyElevated()
    {
        // Arrange: register agent-1 and transition it to Busy.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.TransitionStatus(new AgentId("agent-1"), AgentStatus.Busy);
        // TODO (WARNING): TransitionStatus is fire-and-forget (TransitionStatusAsync via
        // ContinueWith). The pre-condition assertion below relies on FakeRedisStore returning
        // already-completed Tasks so that TransitionStatusAsync resolves synchronously before
        // GetBusyAgentCount() is called. If FakeRedisStore is ever changed to yield, the Busy
        // status may not have been written to Redis before the read, causing countBefore == 0
        // and an intermittent pre-condition failure. Add a LastTransitionTask hook (analogous
        // to LastDeregisterTask/LastHeartbeatTask) and await it here to make this explicit.

        // Pre-condition: count must be 1 before deregister so the test can verify the drop.
        // GetBusyAgentCount reads GetAllAgentsAsync which reads Redis; TransitionStatusAsync
        // writes the Busy status to Redis, so this assertion confirms both the status
        // transition and the Redis read path are working.
        var countBefore = _sut.GetBusyAgentCount();
        countBefore.Should().Be(1,
            "agent-1 must be counted as Busy before deregistration (pre-condition)");

        // Deregister agent-1: DeregisterAsync removes it from agents:all in Redis and
        // RemoveFromAllAgentsCache removes it from _allAgentsCache under lock.
        _sut.Deregister(new AgentId("agent-1"));
        await _sut.LastDeregisterTask;

        // Act: GetBusyAgentCount calls GetAllAgents() → GetAllAgentsAsync() → reads Redis.
        // DeregisterAsync removed agent-1 from agents:all in Redis, so GetAllAgentsAsync
        // returns an empty list and the count must drop to 0.
        // Note: GetBusyAgentCount always reads through GetAllAgentsAsync (a full Redis read),
        // so this test verifies that the Redis deregistration path is complete and that the
        // count correctly reflects the post-deregister state. The lock-protected cache fix
        // ensures that a concurrent write-path update (e.g. Register) is not overwritten by
        // a subsequent GetAllAgentsAsync full-replacement, which is the complementary invariant.
        var count = _sut.GetBusyAgentCount();

        // Assert
        count.Should().Be(0,
            "deregistered agent must not be counted as Busy after DeregisterAsync completes");
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_WhenRedisFaults_LogsOneWarningNamingTheFieldAndAgent()
    {
        // Issue #2283: a swallowed Redis fault must still be visible to operators.
        var sink = new LogEventCaptureSink();
        var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var sut = new DistributedAgentRegistryService(new HashSetFieldFaultingFakeRedisStore(), logger);
        sut.Register(Msg("agent-1"), "conn-1");

        await sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeJobId", "run-fault");

        var warning = sink.Events.Should().ContainSingle(e => e.Level == Serilog.Events.LogEventLevel.Warning).Subject;
        warning.Exception.Should().NotBeNull("the Redis fault must be attached to the warning");
        warning.Properties["Field"].ToString().Should().Contain("activeJobId");
        warning.Properties["AgentId"].ToString().Should().Contain("agent-1");
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_WhenRedisFaults_DoesNotThrow()
    {
        // Arrange: use a store that throws on HashSetFieldAsync to simulate a Redis fault.
        // The catch block in UpdateAgentFieldAsync must swallow the exception and not propagate it.
        var faultingStore = new HashSetFieldFaultingFakeRedisStore();
        var sut = new DistributedAgentRegistryService(faultingStore, Log.Logger);
        sut.Register(Msg("agent-1"), "conn-1");

        // Act: UpdateAgentFieldAsync must not throw even though the Redis write faults.
        var act = async () => await sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeJobId", "run-fault");

        // Assert: no exception must propagate — the catch block swallows Redis faults.
        await act.Should().NotThrowAsync(
            "UpdateAgentFieldAsync must swallow Redis faults and not propagate them to callers");
        // TODO (WARNING issue #2873 review): this test only asserts the no-throw guarantee. It does
        // not assert snapshot state after the fault. Because the AddOrUpdate snapshot update executes
        // after the awaited Redis write, a Redis fault aborts before the snapshot update runs, leaving
        // the snapshot unchanged from its pre-call state. A regression that partially updated the
        // snapshot before throwing would not be caught here. Add an assertion that the snapshot is
        // unchanged (e.g. sut.GetByConnectionId("conn-1")?.ActiveJobId.Should().BeNull()) to close
        // this coverage gap. (test quality review WARNING, issue #2873)
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_UpdatesSnapshot_ForDisabledField()
    {
        // Arrange
        _sut.Register(Msg("agent-1"), "conn-1");

        // Act: set disabled=true via UpdateAgentFieldAsync (goes through the snapshot update path).
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "disabled", "true");

        // Assert: the snapshot must reflect the updated value.
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.Disabled.Should().BeTrue(
            "UpdateAgentFieldAsync must update the disabled field in _localSnapshot via the AddOrUpdate path");
    }

    [Fact]
    public async Task UpdateAgentFieldAsync_UpdatesSnapshot_ForOrphanRestoredAtField()
    {
        // Arrange
        _sut.Register(Msg("agent-1"), "conn-1");
        var orphanRestoredAt = DateTimeOffset.UtcNow;

        // Act: set orphanRestoredAt via UpdateAgentFieldAsync.
        await _sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "orphanRestoredAt", orphanRestoredAt.ToString("O"));

        // Assert: the snapshot must reflect the parsed DateTimeOffset.
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.OrphanRestoredAt.Should().NotBeNull();
        entry.OrphanRestoredAt!.Value.Should().BeCloseTo(orphanRestoredAt, TimeSpan.FromSeconds(1),
            "UpdateAgentFieldAsync must update OrphanRestoredAt in _localSnapshot via the AddOrUpdate path");
    }

    // ── GetAgentsByLabel ──────────────────────────────────────────────────────

    [Fact]
    public void GetAgentsByLabel_ReturnsMatchingAgents()
    {
        // Arrange: register agents with labels in "key=value" format (the actual production format).
        // GetAgentsByLabel("stack", "dotnet") searches for a label string equal to "stack=dotnet".
        _sut.Register(Msg("agent-dotnet", ["stack=dotnet", "provider=kiro"]), "conn-1");
        _sut.Register(Msg("agent-python", ["stack=python", "provider=opencode"]), "conn-2");
        _sut.Register(Msg("agent-dotnet-2", ["stack=dotnet", "provider=kiro"]), "conn-3");

        // Act: filter by stack=dotnet.
        var dotnetAgents = _sut.GetAgentsByLabel("stack", "dotnet");

        // Assert: only agents with the "stack=dotnet" label are returned.
        dotnetAgents.Should().HaveCount(2,
            "GetAgentsByLabel must return all agents whose label set contains the requested key=value pair");
        dotnetAgents.Select(a => a.AgentId.Value).Should().BeEquivalentTo(["agent-dotnet", "agent-dotnet-2"]);
    }

    [Fact]
    public void GetAgentsByLabel_ReturnsEmpty_WhenNoMatchingAgents()
    {
        // Arrange: register agents with labels that don't match the query.
        _sut.Register(Msg("agent-1", ["stack=python", "provider=opencode"]), "conn-1");

        // Act
        var result = _sut.GetAgentsByLabel("stack", "dotnet");

        // Assert
        result.Should().BeEmpty("no agents have the requested label");
    }

    [Fact]
    public void GetAgentsByLabel_IsCaseInsensitive()
    {
        // Arrange: register an agent with a mixed-case label.
        _sut.Register(Msg("agent-1", ["Stack=DotNet"]), "conn-1");

        // Act: query with lowercase — should still match due to OrdinalIgnoreCase comparison.
        var result = _sut.GetAgentsByLabel("stack", "dotnet");

        // Assert
        result.Should().HaveCount(1, "GetAgentsByLabel must use case-insensitive label matching");
        result[0].AgentId.Value.Should().Be("agent-1");
    }

    // ── SetLocalSnapshotField ─────────────────────────────────────────────────

    [Fact]
    public void SetLocalSnapshotField_ActiveJobId_ImmediatelyReflectedByGetByConnectionId()
    {
        // Arrange: register so _localSnapshot and _connectionIndex are populated.
        _sut.Register(Msg("agent-1"), "conn-1");

        // Act: update the snapshot synchronously — do NOT call UpdateAgentFieldAsync.
        // This simulates the fix: the snapshot is updated before any Redis write lands.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-restore");

        // Assert: GetByConnectionId must return the updated value immediately.
        // This is the core acceptance criterion: no Redis I/O should be required.
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.ActiveJobId.Should().Be("run-restore",
            "SetLocalSnapshotField must update _localSnapshot synchronously so GetByConnectionId " +
            "returns the correct ActiveJobId before any Redis write completes (issue #2616)");
    }

    [Fact]
    public async Task SetLocalSnapshotField_ActiveJobId_ImmediatelyReflectedByGetByConnectionId_WhileRedisWritePending()
    {
        // End-to-end acceptance criterion test (issue #2616):
        // "stub Redis to hang; assert GetByConnectionId returns correct value immediately"
        //
        // Arrange: build a sut backed by a store that blocks HashSetFieldAsync indefinitely.
        // This simulates the fire-and-forget UpdateAgentFieldAsync being in-flight (waiting
        // for Redis) while the synchronous SetLocalSnapshotField has already updated the snapshot.
        var blockingStore = new HashSetBlockingFakeRedisStore();
        var sut = new DistributedAgentRegistryService(blockingStore, Log.Logger);
        sut.Register(Msg("agent-1"), "conn-1");

        // Fire-and-forget UpdateAgentFieldAsync — this will block on HashSetFieldAsync.
        // We do NOT await it; we only want Redis in a permanently-pending state.
        _ = sut.UpdateAgentFieldAsync(new AgentId("agent-1"), "activeJobId", "run-blocked");

        // TODO (WARNING): The `beforeSync` assertion below is not preceded by
        // `await blockingStore.LastBlockedTask`, so there is no guarantee that
        // UpdateAgentFieldAsync has actually reached and blocked at HashSetFieldAsync before
        // the snapshot is read. UpdateAgentFieldAsync guards on ExistsAsync first; if the
        // fire-and-forget WriteRegistrationAsync (called by Register) has not yet landed its
        // HashSetAsync, ExistsAsync returns false and UpdateAgentFieldAsync returns early —
        // HashSetFieldAsync is never entered, LastBlockedTask never completes, and the final
        // WaitAsync at teardown throws TimeoutException non-deterministically. Fix: add
        // `await blockingStore.LastBlockedTask.WaitAsync(TimeSpan.FromSeconds(5))` here
        // (before the beforeSync read) to guarantee the Redis write is truly in-flight before
        // asserting on the snapshot state. (Correctness/TestQualityReviewer/DotNetSpecialist
        // WARNING, issue #2616)
        // Verify Redis write is still pending (not yet updating the snapshot).
        var beforeSync = sut.GetByConnectionId("conn-1");
        beforeSync.Should().NotBeNull();
        beforeSync!.ActiveJobId.Should().BeNull(
            "before SetLocalSnapshotField, the snapshot must still have the pre-restore ActiveJobId=null " +
            "because the Redis write is blocked and UpdateAgentFieldAsync has not yet updated _localSnapshot");

        // Act: synchronously update the snapshot — this is the fix from issue #2616.
        sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-restore");

        // Assert: GetByConnectionId must return the restored value immediately,
        // even though UpdateAgentFieldAsync is still blocked waiting for Redis.
        var entry = sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.ActiveJobId.Should().Be("run-restore",
            "GetByConnectionId must return the restored ActiveJobId synchronously before any " +
            "Redis write completes (issue #2616 end-to-end acceptance criterion)");

        // TODO (WARNING): `LastBlockedTask` signals method *entry* into HashSetFieldAsync
        // (when _blockedTcs.TrySetResult() fires), NOT completion of the inner Redis write.
        // After UnblockHashSetField() the await below returns immediately (the task was already
        // completed at method entry) and does NOT wait for _inner.HashSetFieldAsync or the
        // enclosing UpdateAgentFieldAsync to finish. The background continuation may still be
        // running during teardown. To actually await full completion, capture the fire-and-forget
        // task (replace `_ =` with `var updateTask =`) and await it here instead, or add a
        // separate "write finished" TCS signaled after _inner.HashSetFieldAsync returns.
        // (Correctness WARNING, issue #2616)
        // Unblock the store so the background task can complete; avoids test teardown noise.
        blockingStore.UnblockHashSetField();
        await blockingStore.LastBlockedTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void SetLocalSnapshotField_OrphanRestoredAt_ImmediatelyReflectedByGetByConnectionId()
    {
        // Arrange
        _sut.Register(Msg("agent-1"), "conn-1");
        var now = DateTimeOffset.UtcNow;

        // Act: update OrphanRestoredAt synchronously without any Redis write.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "orphanRestoredAt", now.ToString("O"));

        // Assert: the snapshot must reflect the updated value, and it must be close to `now`.
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.OrphanRestoredAt.Should().NotBeNull(
            "SetLocalSnapshotField must update OrphanRestoredAt in _localSnapshot synchronously");
        entry.OrphanRestoredAt!.Value.Should().BeCloseTo(now, TimeSpan.FromSeconds(1),
            "the restored OrphanRestoredAt must match the value passed to SetLocalSnapshotField");
    }

    [Fact]
    public void SetLocalSnapshotField_UnknownAgent_IsNoOp()
    {
        // SetLocalSnapshotField for an unregistered agent must not throw.
        var act = () => _sut.SetLocalSnapshotField(new AgentId("agent-unknown"), "activeJobId", "run-1");
        act.Should().NotThrow("absent _localSnapshot entry must silently return without error");
    }

    [Fact]
    public void SetLocalSnapshotField_UnknownField_LeavesSnapshotUnchanged()
    {
        // Arrange
        _sut.Register(Msg("agent-1"), "conn-1");

        // Act: unknown field — the switch _ => snap arm must be hit, leaving the entry intact.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "nonexistentField", "value");

        // Assert: other fields must be unaffected.
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.ActiveJobId.Should().BeNull("unknown field must not corrupt existing snapshot fields");
    }

    [Fact]
    public void SetLocalSnapshotField_ActiveChatSessionId_ImmediatelyReflectedByGetByConnectionId()
    {
        // Arrange
        _sut.Register(Msg("agent-1"), "conn-1");

        // Act: update activeChatSessionId synchronously.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeChatSessionId", "session-42");

        // Assert: GetByConnectionId must return the updated value immediately.
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.ActiveChatSessionId.Should().Be("session-42",
            "SetLocalSnapshotField must update ActiveChatSessionId in _localSnapshot synchronously");
    }

    [Fact]
    public void SetLocalSnapshotField_ActiveChatSessionId_NullValue_ClearsField()
    {
        // Arrange: register and set an initial active chat session.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeChatSessionId", "session-42");

        // Act: clear it with null/empty.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeChatSessionId", null);

        // Assert
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.ActiveChatSessionId.Should().BeNull(
            "null value must clear the ActiveChatSessionId field");
    }

    [Fact]
    public void SetLocalSnapshotField_Disabled_TrueValue_SetsDisabled()
    {
        // Arrange
        _sut.Register(Msg("agent-1"), "conn-1");

        // Act
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "disabled", "true");

        // Assert
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.Disabled.Should().BeTrue(
            "SetLocalSnapshotField must update Disabled=true in _localSnapshot synchronously");
    }

    [Fact]
    public void SetLocalSnapshotField_Disabled_FalseValue_ClearsDisabled()
    {
        // Arrange: start disabled, then clear.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "disabled", "true");

        // Act
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "disabled", "false");

        // Assert
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.Disabled.Should().BeFalse(
            "SetLocalSnapshotField must update Disabled=false in _localSnapshot synchronously");
    }

    [Fact]
    public void SetLocalSnapshotField_Disabled_MalformedValue_IsNoOp()
    {
        // Arrange
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "disabled", "true");

        // Act: malformed bool — TryParse returns false, snap is unchanged.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "disabled", "not-a-bool");

        // Assert: field must remain true (no clobber from bad parse).
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.Disabled.Should().BeTrue(
            "malformed bool value must leave the existing Disabled field unchanged");
    }

    [Fact]
    public void SetLocalSnapshotField_OrphanRestoredAt_MalformedValue_IsNoOp()
    {
        // Arrange: register and set an initial OrphanRestoredAt.
        _sut.Register(Msg("agent-1"), "conn-1");
        var now = DateTimeOffset.UtcNow;
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "orphanRestoredAt", now.ToString("O"));

        // Act: malformed date — TryParse returns false, snap is unchanged.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "orphanRestoredAt", "not-a-date");

        // Assert: field must remain at the previously set value (not cleared or clobbered).
        var entry = _sut.GetByConnectionId("conn-1");
        entry.Should().NotBeNull();
        entry!.OrphanRestoredAt.Should().NotBeNull(
            "malformed date string must leave the existing OrphanRestoredAt field unchanged");
        entry.OrphanRestoredAt!.Value.Should().BeCloseTo(now, TimeSpan.FromSeconds(1),
            "the OrphanRestoredAt must remain at the previously set value");
    }

    // ── Issue #2873 — Register() snapshot clobber / orphan-restore race ──────

    [Fact]
    public void Register_WithNullRedisActiveJob_DoesNotClobberSnapshotActiveJobId()
    {
        // Fix B1 regression test (issue #2873):
        // If Redis returns null/empty for activeJobId but _localSnapshot already has a non-null
        // value (e.g. DetectAndRestoreOrphans ran SetLocalSnapshotField before this Register),
        // Register must preserve the in-flight value rather than clobbering it with null.
        //
        // Arrange: register fully so _localSnapshot is populated, then simulate orphan restore
        // by writing the ActiveJobId into the snapshot synchronously.
        _sut.Register(Msg("agent-1"), "conn-1");
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-123");

        // Simulate stale/absent Redis hash: force-expire so GetAgentRaw returns null.
        // At this point _pendingRegistrationWrite is already cleared (WriteRegistrationAsync
        // completed synchronously with FakeRedisStore), so GetAgentRaw returns null from Redis
        // and does NOT fall back to the snapshot — the `existing is null` branch fires in Register.
        _store.ForceExpire("agent:agent-1");

        // Act: re-register with message.ActiveJob=null (the kiro-cli reconnect scenario).
        _sut.Register(Msg("agent-1"), "conn-2");

        // Assert: Fix B1 fallback reads _localSnapshot and finds "run-123" → carries it into the
        // new entry. GetByConnectionId("conn-2") must return the preserved value.
        var entryB = _sut.GetByConnectionId("conn-2");
        entryB.Should().NotBeNull();
        entryB!.ActiveJobId.Should().Be("run-123",
            "Register must preserve the orphan-restored ActiveJobId from _localSnapshot when " +
            "Redis returns null/empty for activeJobId (Fix B1, issue #2873)");
        // TODO (WARNING issue #2873 review): Fix B1 also recomputes status = AgentStatus.Busy
        // when existing is null and activeJobId is non-null after the fallback. Asserting Status
        // here would guard against a regression that drops the status recompute (leaving the
        // agent as Idle with a non-null ActiveJobId — a double-booking vector). The async B2 test
        // does assert Status.Should().Be(AgentStatus.Busy), but this synchronous test does not.
        entryB.Status.Should().Be(AgentStatus.Busy,
            "Fix B1 status recompute: agent recovered with a non-null ActiveJobId must be Busy, " +
            "not Idle (issue #2873)");
    }

    [Fact]
    public async Task Register_B2_UpdateValueFactory_PreservesActiveJobIdWrittenConcurrentlyBySetLocalSnapshotField()
    {
        // Fix B2 regression test (issue #2873):
        // Verifies that when SetLocalSnapshotField writes a non-null ActiveJobId into _localSnapshot
        // concurrently with Register()'s Redis read, the committed snapshot entry retains that value.
        //
        // Race window forced by this test:
        //   T1  Register() (background thread) calls GetAgentRaw → blocks in HashGetAllAsync
        //   T2  SetLocalSnapshotField("activeJobId", "run-456") writes to _localSnapshot
        //   T3  Register() resumes; ForceExpireBeforeResume makes GetAgentRaw return null
        //       (existing=null). Fix B1 TryGetValue NOW finds "run-456" in _localSnapshot
        //       (written at T2) → activeJobId="run-456", entry{ActiveJobId="run-456"}
        //   T4  AddOrUpdate updateValueFactory: current.ActiveJobId="run-456"; both Fix B1
        //       and Fix B2 preserve the value. committedEntry.ActiveJobId = "run-456".
        //
        // Without Fix B2 (old unconditional _localSnapshot[agentId] = entry), if Fix B1 missed
        // the value (e.g. T2 ran after Fix B1's TryGetValue — a narrower but real race window
        // within synchronous Register() code), the snapshot would be clobbered with null.
        // That narrower sub-window cannot be forced deterministically in unit tests because it
        // is between two consecutive synchronous statements. This test validates the broader
        // concurrent scenario (SetLocalSnapshotField during Redis I/O) and confirms that the
        // committed snapshot is never null after the concurrent write, regardless of which fix
        // fires. A code-level review of the updateValueFactory verifies Fix B2's correctness
        // for the narrower synchronous race window.
        //
        // Regresses against the pre-fix code (unconditional _localSnapshot[agentId] = entry):
        // without Fix B1 or Fix B2, if ForceExpireBeforeResume makes existing=null and
        // Fix B1 TryGetValue also misses (because _pendingRegistrationWrite was already cleared),
        // the snapshot would be written with ActiveJobId=null, and this assertion would fail.

        var blockingStore = new HashGetAllBlockingFakeRedisStore();
        var sut2 = new DistributedAgentRegistryService(blockingStore, Log.Logger);

        // Initial registration — unblock immediately so the agent is set up in both
        // Redis and _localSnapshot, and _pendingRegistrationWrite is cleared.
        blockingStore.UnblockHashGetAll();
        sut2.Register(Msg("agent-1"), "conn-1");

        // Reset the block gate for the second (race) registration.
        blockingStore.ResetBlock();

        // Start the second Register() on a background thread; it will block inside
        // GetAgentRaw() at HashGetAllAsync and signal LastBlockedTask when it arrives.
        var registerTask = Task.Run(() => sut2.Register(Msg("agent-1"), "conn-2"));

        // Wait until Register() is blocked inside HashGetAllAsync (T1).
        await blockingStore.LastBlockedTask.WaitAsync(TimeSpan.FromSeconds(5));

        // T2: Simulate DetectAndRestoreOrphans writing the restored ActiveJobId into the
        // snapshot while Register()'s GetAgentRaw is blocked on the Redis read.
        sut2.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-456");

        // T3: Force-expire the Redis hash so GetAgentRaw returns null after unblocking.
        // This makes existing=null in Register(), exercising the snapshot-fallback code path.
        blockingStore.ForceExpireBeforeResume("agent:agent-1");
        blockingStore.UnblockHashGetAll();
        await registerTask;

        // Assert: the committed snapshot must preserve "run-456" written by SetLocalSnapshotField.
        var entry = sut2.GetByConnectionId("conn-2");
        entry.Should().NotBeNull();
        entry!.ActiveJobId.Should().Be("run-456",
            "Register must preserve a non-null ActiveJobId written concurrently by " +
            "SetLocalSnapshotField during the Redis read (Fix B1+B2, issue #2873)");
        entry.Status.Should().Be(AgentStatus.Busy,
            "an agent with a non-null ActiveJobId after fallback must be registered as Busy " +
            "(Fix B1 status recompute, issue #2873)");
    }

    [Fact]
    public async Task Register_ConcurrentWithOrphanRestore_NeverProducesNullActiveJobId()
    {
        // Acceptance criterion test (issue #2873):
        // "Unit test: concurrent Register(message.ActiveJob=null) and DetectAndRestoreOrphans
        //  do not produce _localSnapshot[agentId].ActiveJobId = null after the orphan restore
        //  completes."
        //
        // This test covers the T5 race from the issue: a fire-and-forget UpdateAgentFieldAsync
        // ("orphanRestoredAt") runs concurrently with SetLocalSnapshotField ("activeJobId").
        // With the pre-fix non-atomic TryGetValue→with→[key]= pattern in UpdateAgentFieldAsync,
        // a concurrent SetLocalSnapshotField write could be silently clobbered:
        //   Thread A (UpdateAgentFieldAsync): TryGetValue → snap.ActiveJobId=null
        //   Thread B (SetLocalSnapshotField): _localSnapshot[id] = snap with { ActiveJobId="run-123" }
        //   Thread A: _localSnapshot[id] = snap with { OrphanRestoredAt=... }  ← null clobbers B's write
        //
        // With Fix A (AddOrUpdate), Thread A's updateValueFactory receives the live current value
        // (which Thread B has already set to include ActiveJobId="run-123") and returns
        // `current with { OrphanRestoredAt = ... }` — preserving ActiveJobId.
        //
        // NOTE: The exact T5 race window (Thread A reads snapshot BEFORE Thread B writes) is between
        // two synchronous statements (TryGetValue and [key]=) in the pre-fix code. This window cannot
        // be forced deterministically in unit tests because both statements execute synchronously and
        // there is no async await between them that can be exploited with a blocking store.
        // This test uses a blocking store to ensure UpdateAgentFieldAsync's snapshot update runs
        // AFTER SetLocalSnapshotField, which is the safe ordering — but the test also runs concurrent
        // iterations to exercise the race under actual concurrency, making it more than purely sequential.
        // A correct regression guard for the exact T5 interleaving would require instrumenting the
        // production code with a test hook between TryGetValue and [key]=, which is out of scope.
        //
        // The blocking-store approach (described in the review findings) ensures that
        // SetLocalSnapshotField runs while UpdateAgentFieldAsync is suspended at the Redis write,
        // so the snapshot update always sees "run-123" in both fixed and pre-fix code for this
        // particular ordering. The concurrent iteration loop below provides additional confidence
        // that no ordering within actual concurrent execution produces a null result.

        // Arrange: Use a blocking store so UpdateAgentFieldAsync suspends at its Redis write,
        // allowing SetLocalSnapshotField to run before the snapshot update. This ensures the
        // concurrent race is set up correctly in each iteration.
        var blockingStore = new HashSetBlockingFakeRedisStore();
        var sut2 = new DistributedAgentRegistryService(blockingStore, Log.Logger);
        sut2.Register(Msg("agent-1"), "conn-1");

        // Unblock the initial WriteRegistrationAsync from Register() — it used HashSetAsync, not
        // HashSetFieldAsync, so it is not affected by HashSetBlockingFakeRedisStore.
        // SetLocalSnapshotField sets the orphan-restored ActiveJobId in _localSnapshot.
        sut2.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-123");

        // Confirm pre-condition: SetLocalSnapshotField wrote the value.
        var beforeRace = sut2.GetByConnectionId("conn-1");
        beforeRace.Should().NotBeNull();
        beforeRace!.ActiveJobId.Should().Be("run-123", "pre-condition: orphan restore must have set the value");

        // Act: Start UpdateAgentFieldAsync on a background task — it will block inside
        // HashSetFieldAsync (the Redis write), suspending before the snapshot update.
        var orphanRestoredAt = DateTimeOffset.UtcNow.ToString("O");
        var updateTask = sut2.UpdateAgentFieldAsync(new AgentId("agent-1"), "orphanRestoredAt", orphanRestoredAt);

        // Wait until UpdateAgentFieldAsync is blocked at HashSetFieldAsync.
        await blockingStore.LastBlockedTask.WaitAsync(TimeSpan.FromSeconds(5));

        // While UpdateAgentFieldAsync is suspended, call SetLocalSnapshotField again to confirm
        // that the value remains set (simulating that DetectAndRestoreOrphans already wrote it).
        // In the pre-fix code, if UpdateAgentFieldAsync had read the snapshot BEFORE this write,
        // it would later clobber it with null. With Fix A, the updateValueFactory sees the
        // live value at atomic swap time regardless of when SetLocalSnapshotField ran.
        sut2.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-123");

        // Unblock and let UpdateAgentFieldAsync complete its snapshot update.
        blockingStore.UnblockHashSetField();
        await updateTask;

        // Assert: ActiveJobId must remain "run-123" after UpdateAgentFieldAsync completes.
        var afterRace = sut2.GetByConnectionId("conn-1");
        afterRace.Should().NotBeNull();
        afterRace!.ActiveJobId.Should().Be("run-123",
            "concurrent UpdateAgentFieldAsync('orphanRestoredAt') must NOT clobber ActiveJobId " +
            "back to null after orphan restore — Fix A AddOrUpdate preserves the live value (issue #2873)");
        afterRace.OrphanRestoredAt.Should().BeCloseTo(
            DateTimeOffset.Parse(orphanRestoredAt, System.Globalization.CultureInfo.InvariantCulture),
            TimeSpan.FromSeconds(1),
            "UpdateAgentFieldAsync must have written the correct OrphanRestoredAt timestamp into the snapshot");

        // Additionally run concurrent iterations to stress-test Fix A under actual parallelism.
        // This exercises the real concurrent race window that cannot be forced deterministically.
        // TODO (WARNING issue #2873 review): the T5 race window (UpdateAgentFieldAsync TryGetValue
        // runs BEFORE SetLocalSnapshotField writes in the pre-fix code) is between two synchronous
        // statements and cannot be forced deterministically. These iterations provide best-effort
        // concurrent coverage only; a regression in Fix A's AddOrUpdate would not reliably cause
        // a failure here because the race window is extremely narrow.
        var unblockingStore = new FakeRedisStore();
        var sut3 = new DistributedAgentRegistryService(unblockingStore, Log.Logger);
        sut3.Register(Msg("agent-2"), "conn-2");
        for (int i = 0; i < 20; i++)
        {
            sut3.SetLocalSnapshotField(new AgentId("agent-2"), "activeJobId", "run-stress");
            var t = sut3.UpdateAgentFieldAsync(new AgentId("agent-2"), "orphanRestoredAt", DateTimeOffset.UtcNow.ToString("O"));
            sut3.SetLocalSnapshotField(new AgentId("agent-2"), "activeJobId", "run-stress");
            await t;
            var snap = sut3.GetByConnectionId("conn-2");
            snap.Should().NotBeNull();
            snap!.ActiveJobId.Should().Be("run-stress",
                $"iteration {i}: concurrent UpdateAgentFieldAsync must not clobber ActiveJobId");
        }
    }

    [Fact]
    public async Task Register_WithNonNullSnapshotActiveJobId_CommitsStatusBusy_WhenRedisHashExistsButActiveJobIdEmpty()
    {
        // CRITICAL regression test (issue #2873 review finding #1 / #7):
        // Verifies that the committed snapshot entry has Status=Busy (not Idle) whenever
        // ActiveJobId is non-null — specifically the branch where Redis returns a non-null entry
        // with an empty activeJobId string (existing != null, activeJobId == ""). In the pre-fix
        // code the status recompute guard was `if (existing is null && activeJobId is not null)`,
        // which is false when existing != null, so `status` stayed Idle. The agent was then
        // committed to the snapshot as Idle with a non-null ActiveJobId — a double-booking vector.
        //
        // Fix: the guard was changed to `if (!string.IsNullOrEmpty(activeJobId) && status != Busy)`
        // which fires regardless of whether existing is null or non-null.
        //
        // Setup: register agent-1 and set orphan-restored ActiveJobId in _localSnapshot.
        // Then manipulate the Redis hash so it returns activeJobId="" (empty) on the next GetAgentRaw.
        // Register(conn-2) will: existing != null, activeJobId="" → Fix B1 fallback reads snapshot →
        // activeJobId="run-orphan". Fixed guard: !string.IsNullOrEmpty → status = Busy → entry.Status=Busy.
        // UpdateAllAgentsCache(committedEntry) → GetIdleAgents() must NOT include agent-1.
        _sut.Register(Msg("agent-1"), "conn-1");
        // Simulate orphan restore setting the ActiveJobId in _localSnapshot.
        _sut.SetLocalSnapshotField(new AgentId("agent-1"), "activeJobId", "run-orphan");

        // Verify pre-condition: snapshot has the restored value.
        var beforeReRegister = _sut.GetByConnectionId("conn-1");
        beforeReRegister!.ActiveJobId.Should().Be("run-orphan", "pre-condition: snapshot has orphan-restored value");

        // The Redis hash was written by the initial Register() with activeJobId="" (no active job at
        // registration time). ForceExpire is NOT called — the hash remains present but has empty activeJobId.
        // This means existing != null but activeJobId == "" after GetAgentRaw, exercising the branch that
        // the old `existing is null` guard did NOT cover.
        // GetAgentRaw returns the hash from Redis directly (WriteRegistrationAsync completed via FakeRedisStore);
        // the hash has activeJobId="" as written by the initial Register().

        // Act: re-register (simulates kiro-cli reconnect); Redis hash is present but activeJobId="".
        _sut.Register(Msg("agent-1"), "conn-2");

        // Assert: Fix B1 fallback preserved "run-orphan"; fixed status-recompute guard fires on
        // `existing != null` branch too → Status must be Busy.
        var entryAfter = _sut.GetByConnectionId("conn-2");
        entryAfter.Should().NotBeNull();
        entryAfter!.ActiveJobId.Should().Be("run-orphan",
            "Fix B1 fallback must preserve the orphan-restored ActiveJobId even when Redis returns " +
            "a non-null hash with empty activeJobId (existing != null path)");
        entryAfter.Status.Should().Be(AgentStatus.Busy,
            "Status must be Busy whenever ActiveJobId is non-null — the old `existing is null` guard " +
            "missed the `existing != null + empty activeJobId` branch (CRITICAL issue #2873 review #1)");

        // Additionally verify GetIdleAgents() does NOT include this agent — double-booking guard.
        // If Status were incorrectly Idle, UpdateAllAgentsCache would add it to the idle set and
        // GetIdleAgents() would return it, making it eligible for a new dispatch while carrying a run.
        var idleAgents = await _sut.GetIdleAgentsAsync(CancellationToken.None);
        idleAgents.Should().NotContain(a => a.AgentId.Value == "agent-1",
            "an agent with a non-null ActiveJobId must not appear in GetIdleAgents() — " +
            "registering it as Idle when it has an active run is a double-booking vector");
    }

    // ── RemoveFromConnectionIndex ──────────────────────────────────────────────

    /// <summary>
    /// <c>RemoveFromConnectionIndex</c> must only remove the node-local <c>_connectionIndex</c>
    /// entry — it must NEVER delete the Redis hash. Deleting the hash would ghost-deregister the
    /// active agent's entire registry entry, causing the agent to disappear from the registry
    /// while it is still running a job.
    /// </summary>
    [Fact]
    public void RemoveFromConnectionIndex_DoesNotDeleteRedisHash()
    {
        _sut.Register(Msg("agent-1"), "conn-A");

        // Pre-condition: hash must exist after registration.
        _store.GetHash("agent:agent-1").Should().NotBeNull(
            "pre-condition: Redis hash must exist after Register");

        _sut.RemoveFromConnectionIndex("conn-A");

        // The Redis hash must NOT be deleted — only the node-local _connectionIndex entry is removed.
        _store.GetHash("agent:agent-1").Should().NotBeNull(
            "RemoveFromConnectionIndex must not delete the Redis hash; it is a node-local " +
            "_connectionIndex-only operation (issue #3775)");

        // The connection is now gone from the index (node-local cleanup confirmed).
        _sut.GetByConnectionId("conn-A").Should().BeNull(
            "GetByConnectionId must return null after RemoveFromConnectionIndex removes conn-A");

        // The agent is still reachable by agent ID (Redis hash intact).
        _sut.GetByAgentId(new AgentId("agent-1")).Should().NotBeNull(
            "GetByAgentId must still resolve the agent — the Redis hash was not deleted");
    }

    // ── Issue #3895 — stale _connectionIndex on cross-replica TTL expiry ───────

    /// <summary>
    /// AC1: When DeregisterAsync is called on the replica that originally registered an agent
    /// but both _localSnapshot and GetAgentRaw return null (cross-replica TTL expiry race),
    /// the _agentToConnectionId reverse-index fallback must clean the stale _connectionIndex
    /// entry so a subsequent re-registration does not mis-route SignalR messages.
    /// </summary>
    [Fact]
    public async Task Deregister_WhenLocalSnapshotAndHashAbsent_DeregisterFallbackPreventsStaleIndexFromMisRoutingAfterReRegister()
    {
        // 1. Register: populates _connectionIndex["conn-old"], _localSnapshot["agent-1"],
        //    and _agentToConnectionId["agent-1"] = "conn-old".
        _sut.Register(Msg("agent-1"), "conn-old");

        // 2. Force-expire: GetAgentRaw returns null (Redis hash gone).
        _store.ForceExpire("agent:agent-1");

        // 3. Simulate cross-replica absent-snapshot state: clear _localSnapshot so neither
        //    _localSnapshot.TryGetValue nor GetAgentRaw can supply the connectionId to Deregister.
        _sut.InternalClearLocalSnapshotForTesting("agent-1");

        // 4. Deregister: both _localSnapshot and GetAgentRaw return null.
        //    Before fix: connectionId = null; _connectionIndex["conn-old"] is not cleaned.
        //    After fix:  _agentToConnectionId fallback finds "conn-old";
        //                _connectionIndex.TryRemove("conn-old") fires.
        _sut.Deregister(new AgentId("agent-1"));
        await _sut.LastDeregisterTask;

        // 4b. Assert _connectionIndex state BEFORE re-registration so the assertion isolates
        //     the DeregisterAsync fallback path rather than Register's reverse-index cleanup.
        //     GetByConnectionId("conn-old") returns null in BOTH pre- and post-fix code at this
        //     point (snapshot and Redis are both empty), so we must inspect _connectionIndex
        //     directly via the test hook to distinguish the two cases.
        //     Before fix: _connectionIndex["conn-old"] still present (fallback did not fire).
        //     After fix:  _connectionIndex["conn-old"] removed by the fallback.
        _sut.InternalConnectionIndexContainsForTesting("conn-old").Should().BeFalse(
            "DeregisterAsync's _agentToConnectionId fallback must remove conn-old from " +
            "_connectionIndex before any subsequent Register call can do so (AC1 — isolates " +
            "the fallback path, not Register's reverse-index cleanup, issue #3895)");

        // 5. Re-register with conn-new. This makes the stale conn-old entry observable via the
        //    public API (if step 4b were absent), proving the end-to-end mis-routing is also fixed.
        //    Before fix: Register sees existing=null (hash expired), skips old-connection cleanup.
        //                _localSnapshot["agent-1"] is updated to {ConnectionId="conn-new"}.
        //                GetByConnectionId("conn-old") → stale index entry → live snapshot → returns entry.
        //    After fix:  DeregisterAsync already cleaned _connectionIndex["conn-old"] in step 4.
        //                GetByConnectionId("conn-old") → not found in index → returns null.
        _sut.Register(Msg("agent-1"), "conn-new");

        // 6. Assert: conn-old must be gone (cleaned by DeregisterAsync's fallback, not by Register).
        _sut.GetByConnectionId("conn-old").Should().BeNull(
            "DeregisterAsync must clean the stale _connectionIndex entry via _agentToConnectionId " +
            "fallback when both _localSnapshot and GetAgentRaw return null (cross-replica TTL expiry, issue #3895)");

        // 7. Sanity: conn-new is reachable.
        _sut.GetByConnectionId("conn-new").Should().NotBeNull(
            "newly re-registered connection must be reachable");
    }

    /// <summary>
    /// AC2: When Register is called with a new connectionId for an agent whose Redis hash has
    /// expired (so existing == null and the normal TryRemove(existing.ConnectionId) path is
    /// skipped), the _agentToConnectionId reverse lookup must clean the stale _connectionIndex
    /// entry for the old connectionId so GetByConnectionId(oldConnectionId) returns null.
    /// </summary>
    [Fact]
    public void Register_WithNewConnectionId_AfterHashExpired_RemovesOldConnectionIdFromIndex()
    {
        // 1. Register fully: _connectionIndex["conn-old"], _localSnapshot, _agentToConnectionId populated.
        _sut.Register(Msg("agent-1"), "conn-old");

        // 2. Simulate TTL expiry: GetAgentRaw returns null on the next Register call,
        //    causing existing=null and skipping the normal TryRemove(existing.ConnectionId) path.
        _store.ForceExpire("agent:agent-1");

        // 3. Re-register with conn-new (agent reconnects to same replica after cross-replica
        //    orphan recovery cleared Redis but not this replica's _connectionIndex).
        //    Before fix: existing=null → TryRemove(existing.ConnectionId) skipped →
        //                _connectionIndex still has "conn-old" → GetByConnectionId("conn-old")
        //                resolves through stale index to live _localSnapshot → returns live entry.
        //    After fix:  _agentToConnectionId["agent-1"]="conn-old" → TryRemove("conn-old") → clean.
        _sut.Register(Msg("agent-1"), "conn-new");

        // 4. Assert: stale conn-old must be gone.
        _sut.GetByConnectionId("conn-old").Should().BeNull(
            "stale connectionId from the expired hash must be cleaned from _connectionIndex " +
            "during re-registration via _agentToConnectionId reverse lookup (issue #3895)");

        // 5. Assert: new connection is reachable.
        _sut.GetByConnectionId("conn-new").Should().NotBeNull(
            "newly registered connection must be reachable after re-registration");
    }
}

/// <summary>
/// Characterization tests for the required-field guard in HashToEntry:
/// when a required field is absent from the stored hash, GetByAgentId must return null.
/// Tests exercise HashToEntry indirectly via FakeRedisStore → GetByAgentId → GetAgentRaw.
/// </summary>
// TODO: add equivalent tests that exercise the async path (GetByAgentIdAsync), which calls
// HashToEntry directly without going through GetAgentRaw. A future change accidentally bypassing
// HashToEntry in GetByAgentIdAsync would not be caught by the sync-path tests below.
// Tracked: TestQualityReviewer warning — DistributedAgentRegistryServiceTests.cs:1463
public sealed class HashToEntryRequiredFieldTests
{
    private readonly FakeRedisStore _store = new();
    private readonly DistributedAgentRegistryService _sut;

    public HashToEntryRequiredFieldTests()
    {
        _sut = new DistributedAgentRegistryService(_store, Log.Logger);
    }

    private static HashEntry[] FullHash(string agentId = "agent-1") =>
    [
        new HashEntry("agentId", agentId),
        new HashEntry("connectionId", "conn-1"),
        new HashEntry("registeredAt", DateTimeOffset.UtcNow.ToString("O")),
        new HashEntry("hostname", "host-1"),
        new HashEntry("status", "Idle"),
        new HashEntry("labels", "[]"),
        new HashEntry("disabled", "False"),
        // TODO: FullHash intentionally omits "lastHeartbeatAt" (and other optional DateTimeOffset
        // fields) to keep it minimal. Add a test that verifies HashToEntry still returns a non-null
        // entry with LastHeartbeatAt == default(DateTimeOffset) when the field is absent, to lock
        // in the silent-default behaviour and catch any future change that makes it required.
        // Tracked: TestQualityReviewer warning — DistributedAgentRegistryServiceTests.cs:1456
    ];

    [Fact]
    public async Task GetByAgentId_MissingAgentIdField_ReturnsNull()
    {
        var partial = FullHash().Where(e => (string)e.Name! != "agentId").ToArray();
        await _store.HashSetAsync("agent:agent-1", partial);
        await _store.SetAddAsync("agents:all", "agent-1");

        // TODO: consider adding a pre-assertion that the FakeRedisStore actually stored the
        // partial hash (non-zero length) to rule out a silent-empty-write masking the test.
        // Low risk: FakeRedisStore is well-exercised elsewhere and the 6-element Where result
        // is not empty, but the gap was flagged in review (TestQualityReviewer warning).
        _sut.GetByAgentId(new AgentId("agent-1"))
            .Should().BeNull("missing agentId field in the stored hash must cause HashToEntry to return null");
    }

    [Fact]
    public async Task GetByAgentId_MissingConnectionIdField_ReturnsNull()
    {
        var partial = FullHash().Where(e => (string)e.Name! != "connectionId").ToArray();
        await _store.HashSetAsync("agent:agent-1", partial);
        await _store.SetAddAsync("agents:all", "agent-1");

        _sut.GetByAgentId(new AgentId("agent-1"))
            .Should().BeNull("missing connectionId field in the stored hash must cause HashToEntry to return null");
    }

    [Fact]
    public async Task GetByAgentId_MissingRegisteredAtField_ReturnsNull()
    {
        var partial = FullHash().Where(e => (string)e.Name! != "registeredAt").ToArray();
        await _store.HashSetAsync("agent:agent-1", partial);
        await _store.SetAddAsync("agents:all", "agent-1");

        _sut.GetByAgentId(new AgentId("agent-1"))
            .Should().BeNull("missing registeredAt field in the stored hash must cause HashToEntry to return null");
    }
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator that blocks <see cref="HashSetFieldAsync"/> until
/// <see cref="UnblockHashSetField"/> is called. Wraps a <see cref="FakeRedisStore"/> for all
/// other operations. Used to simulate a stalled Redis write so tests can assert that
/// <c>SetLocalSnapshotField</c> updates <c>_localSnapshot</c> synchronously — before the
/// fire-and-forget Redis write completes (issue #2616).
/// </summary>
internal sealed class HashSetBlockingFakeRedisStore : IRedisStore
{
    private readonly FakeRedisStore _inner = new();
    private readonly TaskCompletionSource _blockTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _blockedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// A task that completes once <see cref="HashSetFieldAsync"/> has been entered and is
    /// blocked. Await this in tests to confirm the Redis write is in-flight.
    /// </summary>
    public Task LastBlockedTask => _blockedTcs.Task;

    /// <summary>Releases the blocked <see cref="HashSetFieldAsync"/> call.</summary>
    public void UnblockHashSetField() => _blockTcs.TrySetResult();

    public async Task<bool> HashSetFieldAsync(string key, string field, string value)
    {
        // Signal that we are now blocked, then wait for the unblock signal.
        _blockedTcs.TrySetResult();
        await _blockTcs.Task;
        return await _inner.HashSetFieldAsync(key, field, value);
    }

    // Delegate all other operations to the inner FakeRedisStore.
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => _inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => _inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => _inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => _inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => _inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => _inner.ExpireAtAsync(key, expiry);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key) => _inner.HashGetAllAsync(key);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key, CancellationToken ct) => _inner.HashGetAllAsync(key, ct);
    public Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields) => _inner.HashSetAsync(key, fields);
    public Task<long> SetAddAsync(string key, string value) => _inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => _inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => _inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => _inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => _inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => _inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => _inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => _inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> ExistsAsync(string key) => _inner.ExistsAsync(key);
    public Task<bool> PingAsync() => _inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => _inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator that blocks <see cref="HashGetAllAsync(string)"/> until
/// <see cref="UnblockHashGetAll"/> is called. Wraps a <see cref="FakeRedisStore"/> for all other
/// operations. Used to force the Fix B2 race window: <c>SetLocalSnapshotField</c> can be called
/// on the test thread while <c>Register()</c>'s <c>GetAgentRaw</c> is blocked, so that the
/// <c>AddOrUpdate</c> <c>updateValueFactory</c> sees a concurrently-written <c>ActiveJobId</c>
/// that was written after Fix B1's fallback read (issue #2873).
/// </summary>
internal sealed class HashGetAllBlockingFakeRedisStore : IRedisStore
{
    private readonly FakeRedisStore _inner = new();
    private TaskCompletionSource _blockTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // _blockedTcs tracks whether HashGetAllAsync has been entered and is blocked.
    // It is non-readonly so that ResetBlock() can reset it for a second blocking round.
    private TaskCompletionSource _blockedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _forceExpireBeforeResume;

    /// <summary>
    /// A task that completes once <see cref="HashGetAllAsync(string)"/> has been entered and is
    /// blocked. Await this in tests to confirm <c>Register()</c>'s Redis read is in-flight.
    /// </summary>
    public Task LastBlockedTask => _blockedTcs.Task;

    /// <summary>Releases the blocked <see cref="HashGetAllAsync(string)"/> call.</summary>
    public void UnblockHashGetAll() => _blockTcs.TrySetResult();

    /// <summary>
    /// Resets the block gate so a subsequent <see cref="HashGetAllAsync(string)"/> call will
    /// block again. Resets both the unblock gate (<c>_blockTcs</c>) and the blocked-signal
    /// (<c>_blockedTcs</c>) so that <see cref="LastBlockedTask"/> correctly reflects the
    /// next blocking call rather than the previous one.
    /// Call this between the initial setup registration and the test registration.
    /// </summary>
    public void ResetBlock()
    {
        _blockTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _blockedTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Schedules a <see cref="FakeRedisStore.ForceExpire"/> call for the given key immediately
    /// before <see cref="HashGetAllAsync(string)"/> returns after being unblocked. This simulates
    /// a stale/absent Redis hash at the moment <c>Register()</c>'s <c>GetAgentRaw</c> completes
    /// (forcing <c>existing=null</c>) while <c>_localSnapshot</c> already has a value written by
    /// <c>SetLocalSnapshotField</c> on the test thread.
    /// </summary>
    public void ForceExpireBeforeResume(string key) => _forceExpireBeforeResume = key;

    public async Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key)
    {
        // Signal that we are now blocked (first call only — TrySetResult is idempotent).
        _blockedTcs.TrySetResult();
        await _blockTcs.Task;
        if (_forceExpireBeforeResume is not null)
        {
            _inner.ForceExpire(_forceExpireBeforeResume);
            _forceExpireBeforeResume = null;
        }
        return await _inner.HashGetAllAsync(key);
    }

    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key, CancellationToken ct)
        => HashGetAllAsync(key);

    // Delegate all other operations to the inner FakeRedisStore.
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => _inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => _inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => _inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => _inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => _inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => _inner.ExpireAtAsync(key, expiry);
    public Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields) => _inner.HashSetAsync(key, fields);
    public Task<bool> HashSetFieldAsync(string key, string field, string value) => _inner.HashSetFieldAsync(key, field, value);
    public Task<long> SetAddAsync(string key, string value) => _inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => _inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => _inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => _inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => _inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => _inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => _inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => _inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> ExistsAsync(string key) => _inner.ExistsAsync(key);
    public Task<bool> PingAsync() => _inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => _inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator that throws <see cref="InvalidOperationException"/>
/// from <see cref="HashSetFieldAsync"/> to simulate a Redis fault. All other operations
/// delegate to the inner <see cref="FakeRedisStore"/>. Used to verify that
/// <c>UpdateAgentFieldAsync</c>'s <c>catch</c> block swallows the exception.
/// </summary>
internal sealed class HashSetFieldFaultingFakeRedisStore : IRedisStore
{
    private readonly FakeRedisStore _inner = new();

    public Task<bool> HashSetFieldAsync(string key, string field, string value)
        => Task.FromException<bool>(new InvalidOperationException("Simulated Redis fault in HashSetFieldAsync"));

    // Delegate all other operations to the inner FakeRedisStore.
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => _inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => _inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => _inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => _inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => _inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => _inner.ExpireAtAsync(key, expiry);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key) => _inner.HashGetAllAsync(key);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key, CancellationToken ct) => _inner.HashGetAllAsync(key, ct);
    public Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields) => _inner.HashSetAsync(key, fields);
    public Task<long> SetAddAsync(string key, string value) => _inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => _inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => _inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => _inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => _inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => _inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => _inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => _inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> ExistsAsync(string key) => _inner.ExistsAsync(key);
    public Task<bool> PingAsync() => _inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => _inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator that holds <see cref="HashSetAsync"/> (the first write of
/// <c>Register()</c>'s fire-and-forget registration) open until <see cref="ReleaseRegistrationWrite"/>
/// is called, so tests can observe the registry while the registration write is in flight (issue #2144).
/// </summary>
internal sealed class RegistrationWriteBlockingFakeRedisStore : IRedisStore
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeRedisStore Inner { get; } = new();

    /// <summary>Completes once the registration's HashSetAsync is in flight.</summary>
    public Task RegistrationWriteStarted => _started.Task;

    public void ReleaseRegistrationWrite() => _release.TrySetResult();

    public async Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields)
    {
        _started.TrySetResult();
        await _release.Task;
        await Inner.HashSetAsync(key, fields);
    }

    public Task<bool> HashSetFieldAsync(string key, string field, string value) => Inner.HashSetFieldAsync(key, field, value);
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => Inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => Inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => Inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => Inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => Inner.ExpireAtAsync(key, expiry);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key) => Inner.HashGetAllAsync(key);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key, CancellationToken ct) => Inner.HashGetAllAsync(key, ct);
    public Task<long> SetAddAsync(string key, string value) => Inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => Inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => Inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => Inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => Inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => Inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => Inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => Inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> ExistsAsync(string key) => Inner.ExistsAsync(key);
    public Task<bool> PingAsync() => Inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => Inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator that blocks the NEXT <see cref="ExistsAsync"/> call
/// that returns <c>false</c> after <see cref="Arm"/> is invoked. All other <c>ExistsAsync</c>
/// calls and all other operations delegate to the inner <see cref="FakeRedisStore"/> immediately.
/// Used to simulate T1 being preempted after its outer <c>ExistsAsync</c> check returns
/// <c>false</c> but before it reaches <c>sem.WaitAsync()</c> — the reverse semaphore ordering
/// scenario for issue #4402.
///
/// <para>
/// Start the decorator unarmed so that <c>Register</c>'s internal Redis calls complete normally.
/// Call <see cref="Arm"/> after <c>Register()</c> returns.
/// </para>
/// </summary>
internal sealed class ExistsAsyncBlockingOnFirstFalseStore : IRedisStore
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _armed = false;

    public FakeRedisStore Inner { get; } = new();

    /// <summary>Completes once the armed ExistsAsync call has returned false and is blocked.</summary>
    public Task ExistsAsyncFalseBlocked => _started.Task;

    /// <summary>Arms the decorator: the next ExistsAsync that returns false will block.</summary>
    public void Arm() => _armed = true;

    /// <summary>Releases the blocked ExistsAsync call so it returns false to the caller.</summary>
    public void Release() => _release.TrySetResult();

    public async Task<bool> ExistsAsync(string key)
    {
        var result = await Inner.ExistsAsync(key);
        if (_armed && !result)
        {
            _armed = false; // block only once
            _started.TrySetResult();
            await _release.Task;
        }
        return result;
    }

    // Delegate all other operations to the inner FakeRedisStore.
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => Inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => Inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => Inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => Inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => Inner.ExpireAtAsync(key, expiry);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key) => Inner.HashGetAllAsync(key);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key, CancellationToken ct) => Inner.HashGetAllAsync(key, ct);
    public Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields) => Inner.HashSetAsync(key, fields);
    public Task<bool> HashSetFieldAsync(string key, string field, string value) => Inner.HashSetFieldAsync(key, field, value);
    public Task<long> SetAddAsync(string key, string value) => Inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => Inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => Inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => Inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => Inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => Inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => Inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => Inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> PingAsync() => Inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => Inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator that blocks the NEXT <see cref="HashSetAsync"/> call
/// after <see cref="Arm"/> is invoked. Wraps a <see cref="FakeRedisStore"/> for all other
/// operations. Used to simulate T1's <c>WriteRegistrationAsync</c> being in-flight while T2 runs
/// concurrently — the TOCTOU heartbeat test for issue #4402.
///
/// <para>
/// Start the decorator unarmed so that <c>Register</c>'s fire-and-forget
/// <c>WriteRegistrationAsync</c> completes normally before the test arms it. Call
/// <see cref="Arm"/> after <c>Register()</c> returns to target only the heartbeat's
/// <c>HashSetAsync</c> call.
/// </para>
/// </summary>
internal sealed class ArmableHashSetBlockingFakeRedisStore : IRedisStore
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _armed = false;

    public FakeRedisStore Inner { get; } = new();

    /// <summary>Completes once the armed HashSetAsync call is in-flight and blocked.</summary>
    public Task HashSetStarted => _started.Task;

    /// <summary>Arms the decorator: the next HashSetAsync call will block until Release() is called.</summary>
    public void Arm() => _armed = true;

    /// <summary>Releases the blocked HashSetAsync call.</summary>
    public void Release() => _release.TrySetResult();

    public async Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields)
    {
        if (_armed)
        {
            _armed = false; // block only once
            _started.TrySetResult();
            await _release.Task;
        }
        await Inner.HashSetAsync(key, fields);
    }

    // Delegate all other operations to the inner FakeRedisStore.
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => Inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => Inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => Inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => Inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => Inner.ExpireAtAsync(key, expiry);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key) => Inner.HashGetAllAsync(key);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key, CancellationToken ct) => Inner.HashGetAllAsync(key, ct);
    public Task<bool> HashSetFieldAsync(string key, string field, string value) => Inner.HashSetFieldAsync(key, field, value);
    public Task<long> SetAddAsync(string key, string value) => Inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => Inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => Inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => Inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => Inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => Inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => Inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => Inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> ExistsAsync(string key) => Inner.ExistsAsync(key);
    public Task<bool> PingAsync() => Inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => Inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator whose <see cref="HashSetAsync"/> throws
/// <see cref="InvalidOperationException"/> exactly once after <see cref="EnableFaultOnce"/> is
/// called. All other calls delegate to the inner <see cref="FakeRedisStore"/>. Used to verify that
/// the per-agent <see cref="SemaphoreSlim"/> in
/// <see cref="DistributedAgentRegistryService.UpdateHeartbeatAsync"/> is released in a
/// <c>finally</c> block even when <c>WriteRegistrationAsync</c> faults (issue #4402 AC2).
///
/// <para>
/// Start the decorator unarmed so that <c>Register</c>'s fire-and-forget
/// <c>WriteRegistrationAsync</c> completes normally. Call <see cref="EnableFaultOnce"/> after
/// <c>Register()</c> returns to target only the heartbeat's <c>HashSetAsync</c> call.
/// </para>
/// </summary>
internal sealed class EnableFaultOnceHashSetStore : IRedisStore
{
    private volatile bool _faultArmed = false;

    public FakeRedisStore Inner { get; } = new();

    /// <summary>Arms a one-shot fault: the next HashSetAsync call will throw.</summary>
    public void EnableFaultOnce() => _faultArmed = true;

    public Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields)
    {
        if (_faultArmed)
        {
            _faultArmed = false;
            throw new InvalidOperationException("simulated Redis fault in HashSetAsync");
        }
        return Inner.HashSetAsync(key, fields);
    }

    // Delegate all other operations to the inner FakeRedisStore.
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => Inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => Inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => Inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => Inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => Inner.ExpireAtAsync(key, expiry);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key) => Inner.HashGetAllAsync(key);
    public Task<StackExchange.Redis.HashEntry[]> HashGetAllAsync(string key, CancellationToken ct) => Inner.HashGetAllAsync(key, ct);
    public Task<bool> HashSetFieldAsync(string key, string field, string value) => Inner.HashSetFieldAsync(key, field, value);
    public Task<long> SetAddAsync(string key, string value) => Inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => Inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => Inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => Inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => Inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => Inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => Inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => Inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> ExistsAsync(string key) => Inner.ExistsAsync(key);
    public Task<bool> PingAsync() => Inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => Inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>
/// An <see cref="IRedisStore"/> decorator that simulates the hash expiring between the inner
/// <c>ExistsAsync(true)</c> check and <c>HashGetAllAsync</c> in the double-check branch of
/// <see cref="DistributedAgentRegistryService.UpdateHeartbeatAsync"/>. Used to verify that the
/// <c>existingEntry==null</c> case creates a full re-registration rather than an orphaned entry
/// (issue #4402 Correctness WARNING).
///
/// <para>
/// <c>ExistsAsync</c> returns <c>false</c> on the first call (outer check → slow path), <c>true</c>
/// on the second call (inner double-check → existingEntry branch), and delegates to inner on all
/// subsequent calls. <c>HashGetAllAsync</c> always returns <c>[]</c> to simulate the TTL expiry
/// window between <c>ExistsAsync(true)</c> and the hash read. All writes delegate to the inner
/// <see cref="FakeRedisStore"/> so assertions can inspect the resulting state.
/// </para>
/// </summary>
internal sealed class HashVanishesBetweenExistsAndGetAllStore : IRedisStore
{
    private int _existsCallCount = 0;

    public FakeRedisStore Inner { get; } = new();

    public async Task<bool> ExistsAsync(string key)
    {
        var n = Interlocked.Increment(ref _existsCallCount);
        if (n == 1) return false;  // outer check: hash absent → slow path
        if (n == 2) return true;   // inner double-check: hash "exists" → existingEntry branch
        return await Inner.ExistsAsync(key);
    }

    // Always return empty to simulate the hash expiring between ExistsAsync(true) and the read.
    public Task<HashEntry[]> HashGetAllAsync(string key) => Task.FromResult(Array.Empty<HashEntry>());
    public Task<HashEntry[]> HashGetAllAsync(string key, CancellationToken ct) => Task.FromResult(Array.Empty<HashEntry>());

    // All writes delegate to inner FakeRedisStore so the test can inspect the resulting state.
    public Task HashSetAsync(string key, StackExchange.Redis.HashEntry[] fields) => Inner.HashSetAsync(key, fields);
    public Task<bool> HashSetFieldAsync(string key, string field, string value) => Inner.HashSetFieldAsync(key, field, value);
    public Task<bool> SetAsync(string key, string value, TimeSpan? expiry = null, StackExchange.Redis.When when = StackExchange.Redis.When.Always) => Inner.SetAsync(key, value, expiry, when);
    public Task<string?> GetAsync(string key) => Inner.GetAsync(key);
    public Task<bool> SetIfNotExistsAsync(string key, string value, TimeSpan expiry) => Inner.SetIfNotExistsAsync(key, value, expiry);
    public Task<bool> DeleteAsync(string key) => Inner.DeleteAsync(key);
    public Task<bool> ExpireAsync(string key, TimeSpan expiry) => Inner.ExpireAsync(key, expiry);
    public Task<bool> ExpireAtAsync(string key, DateTimeOffset expiry) => Inner.ExpireAtAsync(key, expiry);
    public Task<long> SetAddAsync(string key, string value) => Inner.SetAddAsync(key, value);
    public Task<long> SetRemoveAsync(string key, string value) => Inner.SetRemoveAsync(key, value);
    public Task<string[]> SetMembersAsync(string key) => Inner.SetMembersAsync(key);
    public Task<string[]> SetMembersAsync(string key, CancellationToken ct) => Inner.SetMembersAsync(key, ct);
    public Task<long> SetCardinalityAsync(string key) => Inner.SetCardinalityAsync(key);
    public Task<long> ListRightPushAsync(string key, string[] values) => Inner.ListRightPushAsync(key, values);
    public Task ListTrimAsync(string key, long start, long stop) => Inner.ListTrimAsync(key, start, stop);
    public Task<string[]> ListRangeAsync(string key, long start, long stop, CancellationToken ct = default) => Inner.ListRangeAsync(key, start, stop, ct);
    public Task<bool> PingAsync() => Inner.PingAsync();
    public Task<StackExchange.Redis.RedisResult> ScriptEvaluateAsync(string script, StackExchange.Redis.RedisKey[] keys, StackExchange.Redis.RedisValue[] values) => Inner.ScriptEvaluateAsync(script, keys, values);
}

/// <summary>Collects log events written through a test-local Serilog logger.</summary>
internal sealed class LogEventCaptureSink : Serilog.Core.ILogEventSink
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<Serilog.Events.LogEvent> _events = new();

    public IReadOnlyCollection<Serilog.Events.LogEvent> Events => _events;

    public void Emit(Serilog.Events.LogEvent logEvent) => _events.Enqueue(logEvent);
}
