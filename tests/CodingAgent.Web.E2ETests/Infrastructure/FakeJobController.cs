using System.Collections.Concurrent;
using CodingAgent.Api.Client;
using CodingAgent.Web.E2ETests.Fakes;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Services;
using Microsoft.Extensions.DependencyInjection;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Web.E2ETests.Infrastructure;

/// <summary>
/// Stands in for <c>CodingAgent.JobController</c>'s dispatch loop.
///
/// Before Spec 041 the monolith's SignalR work distributor pushed a job straight to a connected
/// agent, so a WorkItem went <c>Pending → Dispatched</c> inside <c>DistributeAsync</c>. Spec 041
/// deleted that mode and Spec 043 moved dispatch into a separate Job Controller process, which the
/// E2E harness does not run — so nothing moved a WorkItem out of <c>Pending</c> and every test
/// that waited for <c>Dispatched</c> timed out.
///
/// This class restores the missing link by doing what the real controller does, against the real
/// endpoints:
/// <list type="number">
///   <item>poll <c>GET /api/work-items/pending</c>;</item>
///   <item>pick an idle registered agent whose labels satisfy the item's selector, move the item
///         <c>Pending → Dispatched</c> with that agent as <c>AssignedAgentId</c> (the API's own compare-and-swap,
///         as <c>POST /dispatch</c> does without the Kubernetes Job) and set <c>agent:state:in-progress</c>, which
///         production does when the agent picks the run up;</item>
///   <item>bootstrap the agent the way a pod bootstraps: fetch the assignment over HTTP, then
///         re-register on the hub declaring its active job.</item>
/// </list>
///
/// Step 4 matters twice over. It is how a real work-item pod learns its job (there is no
/// <c>AssignJob</c> push in Kubernetes mode), and it is what sets <c>ActiveJobId</c> in the
/// registry — without which the now-active <c>AgentAuthorizationFilter</c> rejects every
/// <c>[RequiresActiveJob]</c> call the agent goes on to make.
/// </summary>
public sealed class FakeJobController : IAsyncDisposable
{
    private readonly IPipelineApiWorkItemClient _workItems;
    private readonly AgentRegistryService _registry;
    private readonly IDbContextFactory<PipelineDbContext> _dbFactory;
    private readonly WorkItemTransitionService _transitions;
    private readonly ILabelService _labels;
    private readonly CodingAgent.Api.Dispatch.DispatchRouter _router;
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;

    /// <summary>Held by the poll loop during a pass and by <see cref="RunBetweenPassesAsync"/> during its action.</summary>
    private readonly SemaphoreSlim _passLock = new(1, 1);

    /// <summary>A pass takes milliseconds, seconds at most on a loaded runner; one that takes longer than this is stuck.</summary>
    private static readonly TimeSpan PassTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Work item ids this controller has claimed, for test assertions.
    ///
    /// Backed by a <see cref="List{T}"/> protected by a lock so that:
    /// <list type="bullet">
    ///   <item>The background poll loop (running on a thread-pool thread) can call
    ///         <see cref="ClaimedWorkItemIdsLock"/>-guarded adds concurrently with test code.</item>
    ///   <item>Test code that needs indexed access (<c>[0]</c>, <c>[1]</c>) can read via
    ///         <see cref="ClaimedWorkItemIds"/> under the same lock, or snapshot via
    ///         <c>ClaimedWorkItemIds.ToList()</c>.</item>
    /// </list>
    /// Tests that need a stable snapshot (to avoid holding the lock across awaits) should call
    /// <c>Fixture.JobController.ClaimedWorkItemIds.ToList()</c> or access individual indices
    /// only after asserting the expected count is already reached.
    ///
    /// TODO [WARNING]: ClaimedWorkItemIds is a public ThreadSafeList&lt;Guid&gt; that exposes
    /// Add and Clear to any caller. The internal ClearClaimedWorkItemIds() method enforces the
    /// intended clear-only-from-reset contract, but test code can also call
    /// ClaimedWorkItemIds.Clear() directly, bypassing the contract. Add is also callable from
    /// test code, enabling silent mutation of the claimed list in assertions. The prior design
    /// (IReadOnlyList&lt;Guid&gt; snapshot property + private TrackClaimed) prevented both.
    /// The new design trades encapsulation for indexed access; the risk is low in practice
    /// (test-only code, no production path), but callers should prefer the snapshot pattern
    /// (ClaimedWorkItemIds.ToList()) and avoid direct mutation.
    /// </summary>
    public ThreadSafeList<Guid> ClaimedWorkItemIds { get; } = new();

    /// <summary>
    /// Clears ClaimedWorkItemIds between tests. Must be called from ResetAll() so assertions
    /// in each test start from a clean slate rather than accumulating across the fixture lifetime.
    /// </summary>
    internal void ClearClaimedWorkItemIds() => ClaimedWorkItemIds.Clear();

    public FakeJobController(
        IPipelineApiWorkItemClient workItems,
        AgentRegistryService registry,
        IDbContextFactory<PipelineDbContext> dbFactory,
        IServiceProvider apiServices)
    {
        _workItems = workItems;
        _registry = registry;
        _dbFactory = dbFactory;
        _transitions = apiServices.GetRequiredService<WorkItemTransitionService>();
        _labels = apiServices.GetRequiredService<ILabelService>();
        _router = apiServices.GetRequiredService<CodingAgent.Api.Dispatch.DispatchRouter>();
        _loop = Task.Run(() => PollAsync(_cts.Token));
    }

    private async Task PollAsync(CancellationToken ct)
    {
        // 250ms keeps a dispatch well inside the 10s waits the tests use without busy-spinning.
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _passLock.WaitAsync(ct);
                try
                {
                    await DispatchOnceAsync(ct);
                    Interlocked.Increment(ref _completedPasses);
                }
                finally
                {
                    _passLock.Release();
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // A poll failing is not fatal — the API host may still be starting, or a claim may
                // have raced another iteration. The next tick retries; a genuine failure surfaces
                // as the test's own timeout with its own diagnostic.
            }

            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// Waits for the poll loop's current pass to end and runs <paramref name="action"/> before the next pass starts.
    ///
    /// <para>
    /// A pass can outlive the test that started it: handing a job to an agent can end the test, and the pass then goes
    /// on to route the remaining Pending items. Such a write between the read and the delete of the next test's
    /// database clear failed that test with a <see cref="DbUpdateConcurrencyException"/>.
    /// </para>
    /// </summary>
    /// <exception cref="TimeoutException">The current pass did not end in time; <paramref name="action"/> did not run.</exception>
    internal async Task RunBetweenPassesAsync(Action action)
    {
        if (!await _passLock.WaitAsync(PassTimeout))
            throw new TimeoutException($"The fake job controller's current pass did not end within {PassTimeout.TotalSeconds:0}s.");

        try
        {
            action();
        }
        finally
        {
            _passLock.Release();
        }
    }

    private int _completedPasses;

    /// <summary>
    /// Waits until a whole pass of the poll loop has started and ended after this call. "This agent gets no job" is only
    /// proven once a pass has looked at the queue and the agents again; a fixed sleep hopes that one did.
    /// </summary>
    /// <exception cref="TimeoutException">No pass completed in time.</exception>
    public async Task WaitForFullPassAsync()
    {
        // The pass that runs right now may have read the queue before the caller's last change, so it does not count.
        var target = Volatile.Read(ref _completedPasses) + 2;
        var deadline = DateTime.UtcNow + PassTimeout;
        while (Volatile.Read(ref _completedPasses) < target)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException($"The fake job controller completed no full pass within {PassTimeout.TotalSeconds:0}s.");
            await Task.Delay(25);
        }
    }

    /// <summary>
    /// Runs a single dispatch pass. Exposed so a test can drive dispatch deterministically
    /// instead of waiting for the poll interval.
    /// </summary>
    public async Task DispatchOnceAsync(CancellationToken ct = default)
    {
        await ReconcileOnceAsync(ct);

        // ── Pending items (consolidation and queued runs) ─────────────────────────────────
        // In production the Scheduler's WorkItemDispatchLoop calls POST /dispatch, which takes a
        // Postgres advisory lock, creates the Job and moves the item to Dispatched; agent:state:in-progress
        // follows when the agent picks the run up (AgentHub.RegisterAgent). The harness has neither Postgres
        // nor Kubernetes, so it does both in process: the API's own Pending→Dispatched compare-and-swap and
        // label service.
        // Routing writes the row (spec 056), so it runs only when an idle fake agent could take the item; otherwise a test
        // that drives POST /dispatch itself (ProductionDispatchE2ETests) would race this pass on the same rows.
        // The queue is read once per pass, so only agents idle at that moment may take items from it.
        // An agent that connects mid-pass would otherwise take a later item after an earlier one was
        // skipped for lack of capacity, breaking queue order (Work_Priority_ChangesClaimOrder flake).
        // It gets work on the next pass, which re-reads the queue.
        var idleAtPassStart = _registry.GetIdleAgents()
            .Where(a => !a.Disabled)
            .Select(a => a.AgentId.Value)
            .ToHashSet(StringComparer.Ordinal);
        var pending = idleAtPassStart.Count > 0
            ? await _workItems.GetPendingAsync(50, ct: ct)
            : [];
        foreach (var item in pending)
        {
            // Spec 056 DD2: POST /dispatch routes the item first and holds what cannot start; a held item stays Pending.
            var route = await _router.RouteAsync(item.Id, ct);
            if (route.Status != CodingAgent.Api.Dispatch.DispatchRouteStatus.Routed) continue;

            var agent = FindIdleAgentFor(route.TemplateKey!, idleAtPassStart);
            if (agent is null) continue; // no capacity — the item stays Pending, as in production

            var dispatched = await _transitions.TransitionIfAsync(item.Id, WorkItemStatus.Pending, WorkItemStatus.Dispatched,
                entity =>
                {
                    entity.AssignedAgentId = agent.AgentId.Value;
                    entity.DispatchedAt = DateTimeOffset.UtcNow;
                    // As DispatchLifecycleService does (spec 056 DD7): a dispatched item no longer waits.
                    entity.HoldReason = null;
                    entity.HoldText = null;
                    entity.HeldAt = null;
                }, ct);
            if (!dispatched) continue; // another pass won the race

            ClaimedWorkItemIds.Add(item.Id);
            _inFlight[item.Id] = agent.AgentId.Value;

            // The in-progress label is the only sign on the tracker that work has started, and the
            // agent's terminal swap replaces it: the epic-decomposition tests assert on the transition.
            // Non-fatal, as in production: the work is already running.
            try
            {
                await PostInProgressLabelAsync(item.Id, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Serilog.Log.Warning(ex, "FakeJobController: in-progress label for WorkItem {WorkItemId} failed", item.Id);
            }

            if (FakeAgentClient.TryGetConnected(agent.AgentId.Value, out var fakeAgent))
                await fakeAgent.StartAssignedWorkItemAsync(item.Id, ct);
        }

        // ── Dispatched items ─────────────────────────────────────────────────────────────
        // Items dispatched by the pass above, by a test's seed or by the UI's synchronous dispatch.
        // Poll GetActiveAsync with a large negative olderThanSeconds so the cutoff is far in the
        // future, matching all active items regardless of when they were dispatched.
        var active = await _workItems.GetActiveAsync(olderThanSeconds: -3600, ct: ct);
        foreach (var item in active)
        {
            if (item.Status != WorkItemStatus.Dispatched) continue;
            if (_inFlight.ContainsKey(item.Id)) continue; // already being handled

            var agent = FindIdleAgentFor(item.AgentSelector);
            if (agent is null) continue;

            // Track in-flight before calling StartAssignedWorkItemAsync so concurrent poll
            // iterations don't also try to bootstrap the same item.
            if (!_inFlight.TryAdd(item.Id, agent.AgentId.Value)) continue;
            ClaimedWorkItemIds.Add(item.Id);

            // Set AssignedAgentId directly on the WorkItem so AuthorizeAgentForWorkItemAsync
            // allows the agent's derived-key request to GET /assignment.
            // In the old Pending→Claim path this was done by ClaimWorkItem; the new synchronous
            // dispatch path skips Claim, so the assignment endpoint would otherwise 403 the agent.
            try
            {
                await using var db = await _dbFactory.CreateDbContextAsync(ct);
                var entity = await db.WorkItems.FindAsync([item.Id], ct);
                if (entity is not null && string.IsNullOrEmpty(entity.AssignedAgentId))
                {
                    entity.AssignedAgentId = agent.AgentId.Value;
                    await db.SaveChangesAsync(ct);
                }
            }
            catch (Exception ex)
            {
                // Best-effort — if the write fails, StartAssignedWorkItemAsync will get a 403
                // and silently return; the job controller will retry on the next poll.
                // Log so the failure is visible in test output rather than producing a silent timeout.
                Serilog.Log.Warning(ex,
                    "FakeJobController: failed to write AssignedAgentId for WorkItem {WorkItemId} — " +
                    "StartAssignedWorkItemAsync may return 403 on GET /assignment",
                    item.Id);
            }

            if (FakeAgentClient.TryGetConnected(agent.AgentId.Value, out var fakeAgent))
                await fakeAgent.StartAssignedWorkItemAsync(item.Id, ct);
        }
    }

    /// <summary>
    /// Swaps the item's issue (a review's pull request) to agent:state:in-progress with the best-effort swap the
    /// production paths use. A review's label goes through its repository provider, which only the payload names.
    /// </summary>
    private async Task PostInProgressLabelAsync(Guid workItemId, CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var item = await db.WorkItems.AsNoTracking().FirstAsync(w => w.Id == workItemId, ct);
        var isReview = item.TaskType == WorkItemTaskType.Review;
        var providerConfigId = item.IssueProviderConfigId;
        if (isReview && item.Payload is { } payload && System.Text.Json.JsonSerializer.Deserialize<JobDistributionRequest>(
                payload, CodingAgent.Pipeline.PipelineJsonOptions.Default) is { RepoProviderConfigId: { Length: > 0 } repo })
        {
            providerConfigId = repo;
        }

        await _labels.TrySwapLabelAsync(new ProviderConfigId(providerConfigId), new IssueIdentifier(item.IssueIdentifier),
            AgentLabels.InProgress, isReview ? LabelTargetKind.PullRequest : LabelTargetKind.Issue,
            Serilog.Log.Logger, nameof(FakeJobController), ct);
    }

    /// <summary>
    /// Fails work items whose agent has gone away.
    ///
    /// This is the Kubernetes-mode liveness path. Before Spec 041, <c>HeartbeatMonitorService</c>
    /// swept the registry and failed the run when an agent stopped responding; that service is
    /// deliberately not registered in Kubernetes mode, where a dead agent shows up instead as a
    /// failed Job that <c>ReconciliationLoop</c> reconciles into a status post. The harness has no
    /// real Jobs, so a pod dying is modelled as its agent leaving the registry.
    ///
    /// Without this, a work item whose agent disconnects sits in <c>Running</c> forever and every
    /// test asserting the disconnect path times out.
    ///
    /// <para>
    /// A disconnect is not immediately fatal: a real pod survives a dropped websocket and re-registers
    /// with its job intact, so this waits <see cref="DisconnectGracePeriod"/> before declaring the pod
    /// dead, the way the Job outlives a dropped connection in Kubernetes. Failing on the
    /// first Disconnected sighting made the reconnection path untestable: the work item was already
    /// Failed by the time the agent came back, so there was no orphan left to restore.
    /// </para>
    /// </summary>
    private async Task ReconcileOnceAsync(CancellationToken ct)
    {
        if (_inFlight.IsEmpty) return;

        var gracePeriod = DisconnectGracePeriod;

        foreach (var (workItemId, agentId) in _inFlight.ToArray())
        {
            // A dropped agent is not removed from the registry — OnDisconnectedAsync transitions it
            // to Disconnected and leaves it there for the grace period. Treat both that state and a
            // missing entry as "the pod is gone".
            var entry = _registry.GetByAgentId(new AgentId(agentId));
            if (entry is not null && entry.Status != AgentStatus.Disconnected)
            {
                // Back, or never left. Any earlier absence no longer counts against it.
                _goneSince.TryRemove(workItemId, out _);
                continue;
            }

            var goneSince = _goneSince.GetOrAdd(workItemId, _ => DateTimeOffset.UtcNow);
            if (DateTimeOffset.UtcNow - goneSince < gracePeriod)
                continue; // inside the grace period — give it a chance to come back

            _goneSince.TryRemove(workItemId, out _);
            _inFlight.TryRemove(workItemId, out _);

            await _workItems.PostStatusAsync(
                workItemId,
                new WorkItemStatusUpdate
                {
                    Status = nameof(WorkItemStatus.Failed),
                    AgentId = agentId,
                    ErrorMessage = "Agent pod terminated before reporting completion.",
                    FailureReason = nameof(CodingAgent.Pipeline.Models.FailureReason.InfrastructureFailure)
                },
                ct);
        }
    }

    /// <summary>Claimed work items still believed to be running, keyed by work item id.</summary>
    private readonly ConcurrentDictionary<Guid, string> _inFlight = new();

    /// <summary>
    /// When each in-flight item's agent was first seen gone, so the disconnect grace period is
    /// measured from the disconnect rather than from the poll that noticed it.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, DateTimeOffset> _goneSince = new();

    /// <summary>
    /// How long an in-flight item's agent may be gone before its pod counts as dead: 2 seconds unless a test
    /// sets it, for example longer so an agent can reconnect. <see cref="ForgetAllInFlight"/> restores the
    /// default between tests.
    /// </summary>
    public TimeSpan DisconnectGracePeriod { get; set; } = DefaultDisconnectGracePeriod;

    private static readonly TimeSpan DefaultDisconnectGracePeriod = TimeSpan.FromSeconds(2);

    /// <summary>Stops tracking a work item, so a completed job is not reconciled as a dead pod.</summary>
    internal void ForgetInFlight(Guid workItemId)
    {
        _inFlight.TryRemove(workItemId, out _);
        _goneSince.TryRemove(workItemId, out _);
    }

    /// <summary>Drops all in-flight tracking. Called between tests so a work item from a
    /// previous test cannot be reconciled into a failure during the next one.</summary>
    internal void ForgetAllInFlight()
    {
        _inFlight.Clear();
        _goneSince.Clear();
        DisconnectGracePeriod = DefaultDisconnectGracePeriod;
    }

    /// <summary>
    /// Picks an idle agent whose labels satisfy the selector. The real controller matches a
    /// selector to a job template and starts a pod; the harness has its pods already connected,
    /// so it matches against their labels instead. An empty selector matches any idle agent,
    /// mirroring how an unlabelled template is dispatchable anywhere.
    ///
    /// Two things the registry does not do for us:
    ///
    /// <c>GetIdleAgents</c> filters on <c>Status == Idle</c> only, so an agent an operator has
    /// disabled is still in the list. Selecting one would dispatch work to an agent that is
    /// meant to be drained, so it is excluded here.
    ///
    /// The same call returns <c>ConcurrentDictionary.Values</c>, whose order is unspecified.
    /// Picking the first would make selection depend on hash order — a coin flip that is stable
    /// within a run and different across runs, which is the worst kind of flake. Longest-idle
    /// first is deterministic and is the policy the lifecycle tests describe. Production has no
    /// equivalent choice to make: it starts one pod per work item rather than choosing among a
    /// standing pool.
    /// </summary>
    private AgentEntry? FindIdleAgentFor(string selector, HashSet<string>? eligibleAgentIds = null)
    {
        // Live Idle status is still checked, so an agent that became Busy mid-pass is excluded.
        var idle = _registry.GetIdleAgents()
            .Where(a => !a.Disabled)
            .Where(a => eligibleAgentIds is null || eligibleAgentIds.Contains(a.AgentId.Value))
            .OrderBy(a => a.LastJobCompletedAt ?? a.RegisteredAt)
            .ToList();

        if (idle.Count == 0) return null;

        if (string.IsNullOrWhiteSpace(selector))
            return idle[0];

        var required = selector.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return idle.FirstOrDefault(a =>
            required.All(r => a.Labels.Contains(r, StringComparer.OrdinalIgnoreCase)));
    }

    public async ValueTask DisposeAsync()
    {
        await _cts.CancelAsync();
        try
        {
            await _loop;
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        _cts.Dispose();
        _passLock.Dispose();
    }
}

/// <summary>
/// A <see cref="List{T}"/>-backed collection that is safe for concurrent <see cref="Add"/> calls
/// from background threads and also supports indexed access (<c>[i]</c>), <see cref="Count"/>,
/// <see cref="Clear"/>, and <see cref="ToList"/> from test code.
///
/// <para>
/// <see cref="System.Collections.Concurrent.ConcurrentBag{T}"/> was used here previously, but it
/// does not support indexing — <c>ClaimedWorkItemIds[0]</c> caused CS0021 compilation errors in
/// tests that assert on dispatch order (e.g. <c>MonitoringInteractionTests</c>). A plain
/// <c>List&lt;T&gt;</c> is unsafe for concurrent access. This wrapper satisfies both requirements
/// with a minimal lock-per-operation approach, which is sufficient for the test harness
/// (low contention, not a hot path).
/// </para>
///
/// <para>
/// TODO [WARNING]: <see cref="Count"/> and <c>this[int]</c> are each individually lock-protected
/// but are not atomic together. A pattern like <c>for (int i = 0; i &lt; list.Count; i++) list[i]</c>
/// acquires the lock twice per iteration; a concurrent <see cref="Add"/> or <see cref="Clear"/>
/// between the <see cref="Count"/> read and the indexer read can produce
/// <see cref="ArgumentOutOfRangeException"/>. Since <see cref="Clear"/> is called from
/// <c>ResetAll()</c> on the test thread while the poll loop's <see cref="Add"/> runs on a
/// background thread, the race is real (though narrow). Callers must always take a snapshot via
/// <see cref="ToList()"/> before performing multiple indexed reads. Direct indexed access (e.g.
/// <c>list[0]</c>, <c>list[1]</c> in separate statements) is only safe after the loop is stopped
/// and no further <see cref="Add"/> calls can occur.
/// </para>
/// </summary>
public sealed class ThreadSafeList<T> : IEnumerable<T>
{
    private readonly List<T> _inner = new();
    private readonly object _lock = new();

    /// <summary>Number of items currently in the list.</summary>
    public int Count
    {
        get { lock (_lock) return _inner.Count; }
    }

    /// <summary>Returns the item at the given index.</summary>
    public T this[int index]
    {
        get { lock (_lock) return _inner[index]; }
    }

    /// <summary>Appends an item. Safe to call from any thread.</summary>
    public void Add(T item)
    {
        lock (_lock) _inner.Add(item);
    }

    /// <summary>Removes all items.</summary>
    public void Clear()
    {
        lock (_lock) _inner.Clear();
    }

    /// <summary>Returns a stable snapshot of the current contents.</summary>
    public List<T> ToList()
    {
        lock (_lock) return new List<T>(_inner);
    }

    /// <inheritdoc cref="Enumerable.Any{T}(IEnumerable{T})"/>
    public bool Any()
    {
        lock (_lock) return _inner.Count > 0;
    }

    /// <summary>
    /// Returns a snapshot enumerator. The snapshot is taken under the lock so the enumeration is
    /// consistent, but the caller does not hold the lock during iteration.
    /// </summary>
    public IEnumerator<T> GetEnumerator() => ToList().GetEnumerator();

    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
}
