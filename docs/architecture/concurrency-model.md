# Concurrency Model — Orchestration Locking Strategy

This document describes the locking patterns used in the orchestration layer. It exists to
prevent well-intentioned "simplification" from introducing race conditions. If you are
modifying concurrency-related code in these services, read this document first.

## Overview

After Spec 045 the system runs as **five distinct processes** (web UI, Pipeline API, Job Controller, Scheduler, Agent — the Scheduler was split out as a fifth process in Spec 047), each with its own in-memory state. The locking invariants below apply within a single process — they do not span process boundaries.

### Process Map

```
┌─────────────────────────────────────────────────────────────────────────────┐
│  Web UI  (CodingAgent.Web)                                                  │
│  ───────                                                                    │
│  BFF for the Blazor WebAssembly UI, which runs in the browser               │
│  Stateless: no circuits, no page state; any replica serves any request      │
│  Forwards /api/ui/** and /hubs/ui to the API with the user's token          │
│  No leader election, no Kubernetes API access, no SignalR hub of its own    │
│                                                                             │
│  No EF Core. No AgentHub. Live run output and chat replies come from the    │
│  API's UI hub (IUiHubConnection in the browser, one per tab, user token),   │
│  which reconnects through any web replica.                                  │
└─────────────────────────────────────────────────────────────────────────────┘
         │  REST calls (HTTP) + SignalR UI hub subscribe (/hubs/ui, user token)
         ▼
┌─────────────────────────────────────────────────────────────────────────────┐
│  Pipeline API  (CodingAgent.Api)                                       │
│  ──────────────                                                             │
│  AgentHub (/hubs/agent) for agent pods; UiHub (/hubs/ui) for the UI         │
│  AgentRegistryService  ─┐                                                  │
│  OrchestratorRunService ├── singleton in-memory state (locking applies)    │
│  PipelineDbContext (EF Core)  — authoritative Postgres access               │
│  WorkItemEndpoints, ConfigEndpoints, PipelineRunEndpoints                  │
│  DispatchLifecycleService: creates K8s Jobs                                 │
│    (POST /api/work-items/{id}/dispatch)                                     │
│  DatabaseMaintenanceService (triggered by Scheduler via HTTP)              │
│  ChatJobDispatcher + ChatSessionWatcher + ChatHeartbeatTracker             │
│  No leader election lease                                                   │
└─────────────────────────────────────────────────────────────────────────────┘
         │  GET /api/work-items/active,    ▲ hub: ReportOutputLines etc.
         │  POST /api/work-items/{id}/     │
         │    status                       │
         ▼                                 │
┌──────────────────────┐     ┌─────────────────────────────────────────────┐
│  Job Controller      │     │  Agent Pod (CodingAgent.Agent)          │
│  (CodingAgent.       │     │  ─────────────                              │
│   JobController)     │     │  Ephemeral K8s Job                          │
│  ─────────────────── │     │  caa-{8 hex}  (every work-item run type)    │
│  Reconciliation      │     │  caa-chat-{8 hex}  (chat pods)              │
│   Service: timeouts, │     │  caa-models-{8 hex}  (model list, any tool) │
│   K8s Job status     │     │  Connects to API hub                        │
│   sync, orphan       │     │  GET /api/work-items/{id}/assignment        │
│   cleanup            │     │  POST /api/work-items/{id}/status           │
│  Lease: caa-{rel}-   │     │                                             │
│    dispatch-lock     │     │                                             │
└──────────────────────┘     └─────────────────────────────────────────────┘

┌─────────────────────────────────────────────────────────────────────────────┐
│  Scheduler  (CodingAgent.Scheduler)                                    │
│  ─────────────                                                              │
│  PipelineLoopService  — picks issues and creates Pending WorkItems          │
│  WorkItemDispatchLoop  — dispatches Pending WorkItems                       │
│    (POST /api/work-items/{id}/dispatch)                                     │
│  OrphanedLabelRecoveryService                                               │
│  HousekeepingService                                                        │
│  WorkItemCountsService  — emits WorkDistributionTelemetry gauges            │
│  Lease: caa-{release}-scheduler-lock                                        │
│                                                                             │
│  No EF Core. All persistence via Pipeline API (HTTP).                       │
└─────────────────────────────────────────────────────────────────────────────┘
```

### Where the Locking-Critical Singletons Live

The **authoritative** instances of the services described in this document run in the **Pipeline API** process (`CodingAgent.Api`). The web host holds none of them (specs 051, 052): it keeps no state of its own, and the browser client reads agents and runs from the API's `/api/ui` surface and live updates from its UI hub, both through the web host. The Redis-backed `DistributedAgentRegistryService` and `DistributedRunService` are used only by the Pipeline API.

The Job Controller and Agent pods do **not** hold these singletons. This is important: the guarantee that `AgentEntry.SyncRoot` prevents races on the authoritative dispatch path holds only because all authoritative instances are in the same Pipeline API process.

If a future change splits any of these singletons across processes (e.g., separate API
replicas without Redis), the in-process lock guarantees no longer apply — distributed
coordination (e.g., Postgres advisory locks, Redis `SETNX`) would be required.

> **api.replicas must remain 1 without Redis.** `AgentRegistryService` and `OrchestratorRunService` are in-memory singletons. With Redis configured (`signalr.redis.connectionString`), both switch to distributed Redis-backed implementations — multi-replica is supported in that mode (Spec 046). Without Redis, do not scale the API beyond one replica. See [Multi-replica double-booking prevention](#multi-replica-double-booking-prevention) for what protects against double-booking in the distributed path.

---

## AgentRegistryService

**File:** `src/CodingAgent.Orchestration/Registry/AgentRegistryService.cs`
**Hosted in:** `CodingAgent.Api`

### Data structures

| Field | Type | Purpose |
|-------|------|---------|
| `_agents` | `ConcurrentDictionary<string, AgentEntry>` | Primary agent store (keyed by AgentId) |
| `_connectionIndex` | `ConcurrentDictionary<string, AgentEntry>` | Reverse lookup by SignalR ConnectionId |

### Per-entry locking via `SyncRoot`

Each `AgentEntry` (defined in `src/CodingAgent.Contracts/Models/AgentEntry.cs`) has:

```csharp
public object SyncRoot => _syncRoot;
```

This provides **fine-grained per-entry locking** for mutable property mutations (Status,
ConnectionId, ActiveJobId, LastHeartbeatAt, etc.). The `ConcurrentDictionary` guarantees
dictionary-level safety (add/remove/lookup), but entry-level mutations need their own lock
because multiple properties must change atomically (e.g., status + timestamp).

### Methods that acquire `entry.SyncRoot`

- **`Register()`** (update factory) — reconnection: updates ConnectionId, resets status
- **`UpdateHeartbeat()`** — updates `LastHeartbeatAt`
- **`TransitionStatus()`** — validates and applies status transitions
- **`UpdateAgentFieldAsync()`** — sets one named field (activeJobId, orphanRestoredAt, activeChatSessionId, lastJobCompletedAt, disabled)

## SyncRoot Consumers

The `AgentEntry.SyncRoot` lock is public and acquired by multiple services. This is an
intentional design tradeoff — the alternative (routing all mutations through
`AgentRegistryService`) would bloat its API with dozens of specialized mutation methods.

All authorized consumers run in the **Pipeline API** process. The lock is meaningless
across process boundaries.

### Authorized consumers

| Service | File | Usage |
|---------|------|-------|
| `AgentRegistryService` | `Orchestration/Registry/AgentRegistryService.cs` | `Register()`, `UpdateHeartbeat()`, `TransitionStatus()`, `UpdateAgentFieldAsync()` |
| `AgentOrphanRecoveryService` | `AgentGateway/AgentOrphanRecoveryService.cs` | Check-and-set `ActiveJobId` on reconnect; sets `OrphanRestoredAt` when no active job reported |

`RunLifecycleManager` (for `ActiveJobId`) and `ChatService` (for `ActiveChatSessionId` on every chat prompt,
`SendPromptAsync`, `POST /api/ui/chat/{agentId}/prompt`) change agent fields only through
`IAgentRegistryService.UpdateAgentFieldAsync`, which takes `SyncRoot` inside `AgentRegistryService`.

### Key invariant

All consumers acquire `SyncRoot` in isolation — never nested inside another lock. This
guarantees deadlock freedom: there is no lock ordering to violate because no code path
holds two locks simultaneously.

## Lock Ordering

`entry.SyncRoot` is the only lock that several services share. Other in-process locks exist
(for example `_cacheUpdateLock` in `DistributedAgentRegistryService` and `_pvcSelectLock` in
`DispatchLifecycleService`), but each is private to its class. All authorized consumers
acquire `SyncRoot` in isolation, with no nesting.

### Why this is deadlock-free

- No consumer acquires `SyncRoot` while already holding another lock
- No consumer acquires any other lock while holding `SyncRoot`
- Therefore, no circular wait is possible

## The Release-Then-Reacquire Pattern

Several services follow this pattern when mutating agent state:

```csharp
lock (agent.SyncRoot)
{
    agent.ActiveJobId = null;
}
// Lock released here

_registry.TransitionStatus(agentId, AgentStatus.Idle);
// TransitionStatus() acquires agent.SyncRoot internally
```

This is **intentional**, not an optimization opportunity. `TransitionStatus()` acquires
`SyncRoot` internally. If the caller already held `SyncRoot`, C#'s reentrant `lock`
would allow it, but:

1. It obscures the locking discipline — callers shouldn't need to know that
   `TransitionStatus()` also locks
2. It increases the lock hold duration unnecessarily
3. It creates coupling between the caller's lock scope and the callee's implementation

Do **not** "optimize" this into a single lock scope.

## Multi-replica double-booking prevention

When `api.replicas > 1` (Redis configured), `AgentRegistryService` is replaced by
`DistributedAgentRegistryService`, which stores agent state in Redis. There is **no
per-agent distributed selection lock** in this path — `TransitionStatusAsync` writes
status to Redis without acquiring any lock. Double-booking is prevented by a layered set
of guards instead:

### Defense 1 — DB partial unique index (strongest)

`WorkItems` has a partial unique index on `(IssueIdentifier, IssueProviderConfigId)` that
excludes terminal statuses (Succeeded=3, Failed=4, Cancelled=5). Any attempt to insert a
second active `WorkItem` for the same issue is rejected by Postgres at the constraint
level, regardless of which API replica makes the insert.

The pair identifies the work item's subject, which lives in one provider: an issue or epic
by its tracker and number, a review's pull request by its repository and number. So for
review work items `IssueProviderConfigId` holds the repository. GitLab numbers issues and
merge requests separately (issue #5 and merge request !5 are different things), and a
tracker can be a different system than the repository, so keying a review by the tracker
would let a live issue block its same-numbered pull request, or the other way round.
Provider config ids are unique across provider kinds, so the two never collide.

> This is the primary backstop. The guards below reduce the probability of hitting it.

### Defense 2 — Active-issue pre-check (probabilistic)

New-run dispatch runs in the Scheduler (`PipelineLoopService` → `DispatchScheduler`). Before
it creates a WorkItem it skips issues in the cycle's `ActiveIssueIdentifiers` snapshot, which
`KubernetesWorkDistributor.GetActiveIssueIdentifiersAsync()` reads from
`GET /api/work-items/active-identifiers` (WorkItems in Postgres that are not terminal or ended within the dedup cooldown).
`IsIssueBeingProcessed()` is also called, but in the Scheduler it always returns false
(`SchedulerRunQueryService`); in the API process, `DistributedRunService.IsIssueBeingProcessed()`
queries Postgres for an active WorkItem or a recently-completed one within the dedup cooldown (to close the TOCTOU window between a run completing and the next dispatch cycle). The snapshot can be up to one cycle old, so a
second replica or cycle can still pass the check; Defense 1 is the backstop.

### Defense 3 — `IsIssueDistributedAsync` from orphan-recovery

`IPipelineApiWorkItemClient.IsIssueDistributedAsync()` (`GET /api/work-items/is-distributed`)
calls the Pipeline API before the orphan sweep changes an issue's labels. This guard fires on the **orphan-recovery path** only
(`OrphanedLabelRecoveryService`), not on every primary dispatch decision. It prevents
the orphan sweep from swapping an issue that a different replica has already picked up
to `agent:state:error`. Primary new-run dispatch relies on the snapshot pre-check and Defense 1.

### Known gap — no per-agent selection lock

<!-- TODO: The causal ordering description below is slightly imprecise. The actual race
     sequence is: dispatcher snapshots agent as Idle → agent disconnects and
     TransitionStatusAsync writes Disconnected to Redis → dispatcher inserts the WorkItem
     (assigning to the now-disconnected agent). The DB unique-index (Defense 1) and
     IsIssueBeingProcessed (Defense 2) do not help here — those guards prevent a *second*
     WorkItem for the same issue, not assignment to a disconnected agent. ReconciliationService
     is the sole recovery path for this specific window. The phrase "after … but before the
     WorkItem insert" inverts the ordering; consider rewriting for clarity. -->

`DistributedAgentRegistryService.TransitionStatusAsync` writes agent status to Redis
without a distributed lock (`lock:agent:{id}` was never implemented). This creates a
small race window: if an agent disconnects while a dispatch is in flight, the agent's
status could be written as Disconnected after the dispatcher has already snapshotted it as
Idle but before the `WorkItem` insert. `ReconciliationService` detects and recovers from
this within its reconciliation interval. Implementing a per-agent Redis lock is tracked as
a separate issue.

---

## Cross-Process Communication

The five processes communicate strictly via defined interfaces:

| From | To | Mechanism |
|------|----|-----------|
| Web UI | Pipeline API | REST on `/api/ui/**` as the signed-in user: the `IUi*Client`s of `CodingAgent.Web.Client` run in the browser and call the web host, which forwards each call with a user token it signs |
| Web UI | Pipeline API | SignalR UI hub `/hubs/ui` (`IUiHubConnection` in the browser, one per tab), forwarded by the web host with the user's session-long token. A dropped connection reconnects through any web replica |
| Scheduler | Pipeline API | REST — `POST /api/work-items` (create Pending), `GET /api/work-items/pending`, `POST /api/work-items/{id}/dispatch`, `GET /api/work-items/active-identifiers`, `GET /api/work-items/is-distributed`, `POST /api/scheduler/maintenance/retention-sweep`, `PUT /api/scheduler/loop-status` (leader only), among others |
| Job Controller | Pipeline API | REST — `GET /api/work-items/active`, `GET`/`POST /api/work-items/{id}/status` (reconciliation) |
| Agent pod | Pipeline API | REST — `GET /api/work-items/{id}/assignment`, `POST /api/work-items/{id}/status` |
| Agent pod | Pipeline API | SignalR hub — `ReportOutputLines`, `ReportStepTransition`, `ReportJobCompleted`, `RequestTokenRefresh` (token vending; the hub decides the scope), etc. |
| Pipeline API | Agent pod | SignalR hub push — `CancelJob`, `CancelChat`, `AssignChatPrompt`, `ForceDisconnect`, `RequestFetchModels` (names the tool; only the agent it was sent to may answer) |

There is no direct process-to-process communication between the web UI and the
Scheduler, the Job Controller or Agent pods.

## PVC Dispatch Race in Multi-Replica Deployments

Kiro agents mount a credential PVC from the configured pool (`credentialPools.kiro`, `WorkDistribution:CredentialPools:Kiro`). Every agent start goes through
the agent start gate (`AgentStartGate`): it takes the Postgres advisory lock `dispatch-agents` and lists the
agent Jobs (`app.kubernetes.io/component=agent-job`) once. That list gives both the running agents, for the
[agent limits](../deployment.md#agent-capacity-limits), and the PVCs that agent Jobs which have not ended
mount. A work-item dispatch picks its PVC in `DispatchLifecycleService`: `QueryDispatchablePvcsAsync`
computes the free PVCs from the `ClaimedPvcName` of active WorkItems and leaves out the PVCs from the gate's
Job list, which covers chats: they have no WorkItem. `SelectPvcAsync` takes one from that list under
`_pvcSelectLock`. A chat (`ChatJobDispatcher`) takes the first pool PVC that the gate's Job list does not
show as mounted, so it skips the PVCs of pipeline, consolidation and triage runs too. The PVCs are
`ReadWriteOnce`: a pod that mounts a PVC another node holds stays `Pending` (`FailedAttachVolume`).
`_pvcSelectLock` is an in-process `SemaphoreSlim`, so it serialises requests within one API pod only; the
advisory lock serialises them across replicas. Redis (`signalr.redis.connectionString`) makes agent
selection and run tracking safe across replicas, but it plays no part in PVC selection.

All work, including a manual dispatch from the drawers and a re-dispatch from the Run page, is queued as
`Pending` and started by one endpoint. Chats are started by the chat launch. Both take the same lock:

| Endpoint | Caller | Cross-replica guard |
|---|---|---|
| `POST /api/work-items/{id}/dispatch` (`DispatchPendingWorkItem`) | Scheduler `WorkItemDispatchLoop` | Postgres advisory lock `dispatch-agents`, held from before the Job list (running agents and held PVCs) until the WorkItem is `Dispatched`. A lock timeout (60 s) returns an empty `503`, counted as a `lock_timeout` dispatch attempt. |
| `POST /api/ui/chat` (`ChatJobDispatcher.DispatchChatPodAsync`) | Chat window, on any API replica | The same `dispatch-agents` lock, from the Job list until the chat Job is created; it is released before the wait for the pod to connect. A lock timeout (60 s) answers `502` "Another agent is starting. Try again." |

The synchronous `POST /api/work-items/dispatch`, which the Run page's re-dispatch used and which took no
lock, was removed in spec 051 2.3c. The lock replaced the per-selector lock `dispatch-selector:{selector}`
(spec 057), which let two Kiro selectors that draw from the same pool, and every chat, race each other.

### Model-fetch Jobs

A model list update starts a model-fetch Job (`caa-models-*`, `app.kubernetes.io/component=model-fetch`) for
any tool. Only a Kiro fetch mounts a credential PVC; since spec 058 it takes it inside the `dispatch-agents`
lock, from the PVCs that no unfinished agent Job or model-fetch Job mounts, and creates its Job before the lock
is released, as a chat does. When every pool PVC is held, the update fails without a Job. The gate lists the
model-fetch Jobs as well, so the PVC of a running Kiro fetch counts as held for every run, chat and fetch; the
fetch Jobs are not counted as running agents. Claude Code and OpenCode fetches take neither the lock nor a PVC.
The race of earlier releases (a run or chat picking the PVC a fetch pod mounts) is closed.

### Detection and cleanup

After creating the Job, `HandleOrphanedJobIfRaceDetectedAsync` reloads the WorkItem. If another request
already moved it on, the losing request releases its PVC and deletes its Job (best effort). If both reach
`FinalizeDispatchAsync`, the EF concurrency token fails one `SaveChangesAsync`; its Job is orphaned and
the ReconciliationService removes it.

A `503` is transient: the item stays `Pending`, and the Scheduler retries it on its next cycle.

### Improvement path

One lock for every agent start closed the cross-selector and chat windows. Work-item dispatch was already
sequential (one Scheduler leader), so its throughput did not change; a chat launch may wait behind one
dispatch. Model-fetch Jobs stay outside the count and the limits (spec 057 D4, spec 058 D13): they are short,
started by an operator on the settings page, and only a Kiro fetch takes the lock, for its PVC.

## Anti-patterns — Don't Do This

### ❌ Don't merge the release-then-reacquire into one lock scope

The pattern of locking `SyncRoot`, mutating a property, releasing, then calling
`TransitionStatus()` (which re-acquires `SyncRoot`) is deliberate. Merging creates
unnecessary coupling and extended lock hold times.

### ❌ Don't add new `SyncRoot` consumers without updating this document

If a new service needs to acquire `AgentEntry.SyncRoot`, add it to the "Authorized
consumers" table above and verify it doesn't introduce lock nesting that violates the
isolation rule.

### ❌ Don't scale the API beyond one replica without Redis

`AgentRegistryService` and `OrchestratorRunService` are process-local singletons without
Redis. With Redis configured, both switch to distributed implementations automatically:
`AgentRegistryService` → `DistributedAgentRegistryService`;
`OrchestratorRunService` → `DistributedRunService`.


---

## Loop Control as Desired State

Spec 051 D11. `POST /api/ui/loop/start`, `/stop` and `/resume` on the Pipeline API only write the
pipeline configuration: `ClosedLoopAutoStart` for Start and Stop, a new `LoopResumeRequestedAt`
for Resume. No pod receives a command. Every 5 s, `LoopWatchdogService` on the Scheduler leader
reads the configuration and:

1. resumes the loop when `LoopResumeRequestedAt` is newer than the last request it handled (the
   first value it sees is only noted);
2. starts the loop if it should run and doesn't, which also self-heals a loop an exception stopped;
3. stops the loop if it runs and shouldn't;
4. pushes the loop status to `PUT /api/scheduler/loop-status` when it changed, and at least every
   30 s.

The API keeps the last status in Redis (in memory without Redis) and serves it on
`GET /api/ui/loop/status`. A status older than 2 minutes counts as missing, so the UI can tell a
silent Scheduler from an idle loop.

The watchdog is also how the loop starts after a pod start or a leadership change; there is no
separate auto-start. `PipelineLoopService` never writes `ClosedLoopAutoStart`, so a Stop that
arrives while the loop starts is not undone: the next cycle reads it and stops. Nothing calls the
Scheduler, so it has no Kubernetes Service.

