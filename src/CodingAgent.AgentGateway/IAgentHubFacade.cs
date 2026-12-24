using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.AgentGateway;

/// <summary>
/// Facade interface that groups related operations currently spread across multiple
/// injected services in <see cref="AgentHub"/>. Reduces the hub's constructor
/// parameter count from 11 to 5 (facade, token vending, orchestration, model fetch, logger).
/// </summary>
/// <remarks>
/// <para>
/// The facade absorbs: <see cref="CodingAgent.Orchestration.Registry.AgentRegistryService"/>,
/// <see cref="CodingAgent.Orchestration.OrchestratorRunService"/>,
/// <see cref="IPipelineRunHistoryService"/>, <see cref="IConfigurationStore"/>,
/// and <see cref="IProviderFactory"/>.
/// </para>
/// <para>
/// Direct dependencies remaining on <see cref="AgentHub"/>:
/// <see cref="ITokenVendingService"/>,
/// <see cref="CodingAgent.Orchestration.Health.ModelFetchService"/>, and <c>ILogger</c>.
/// </para>
/// </remarks>
public interface IAgentHubFacade
{
    // ── Registry operations ─────────────────────────────────────────────

    /// <summary>
    /// Registers an agent or updates an existing entry on reconnection.
    /// </summary>
    AgentEntry Register(AgentRegistrationMessage message, string connectionId, bool preserveExistingConnectionId = false);

    /// <summary>
    /// Removes an agent from the registry entirely.
    /// </summary>
    bool Deregister(AgentId agentId);

    /// <summary>
    /// Looks up an agent by its unique agent identifier.
    /// </summary>
    AgentEntry? GetByAgentId(AgentId agentId);

    /// <summary>
    /// Looks up an agent by its unique agent identifier, reading from the authoritative store
    /// (Redis in distributed mode, in-memory in single-replica mode). Used by chat hub methods
    /// to validate session ownership cross-replica.
    /// </summary>
    Task<AgentEntry?> GetByAgentIdAsync(AgentId agentId, CancellationToken ct = default);

    /// <summary>
    /// Looks up an agent by its current SignalR connection ID.
    /// </summary>
    AgentEntry? GetByConnectionId(string connectionId);

    /// <summary>
    /// Removes the specified SignalR connection ID from the connection index.
    /// Called from <see cref="AgentHub.OnDisconnectedAsync"/> when a superseded connection closes
    /// after a mid-run reconnect, to reclaim the stale key at connection-close time.
    /// This is a no-op if the connection ID is not present.
    /// </summary>
    void RemoveFromConnectionIndex(string connectionId);

    /// <summary>
    /// Transitions an agent to a new status.
    /// </summary>
    void TransitionStatus(AgentId agentId, AgentStatus newStatus);

    /// <summary>
    /// Updates the heartbeat timestamp for the specified agent.
    /// </summary>
    void UpdateHeartbeat(AgentId agentId, DateTimeOffset timestamp);

    // ── Run state operations ────────────────────────────────────────────

    /// <summary>
    /// Gets a specific run by its RunId.
    /// </summary>
    PipelineRun? GetRun(JobId jobId);
    void ReplaceRun(PipelineRun run);

    /// <summary>
    /// Transitions the WorkItem row in Postgres to the given terminal status.
    /// Called from ReportJobCompleted to ensure DB state matches in-memory state.
    /// No-op if no DB-backed work distribution is configured.
    /// Returns <c>true</c> if the transition was accepted (or no DB is configured),
    /// <c>false</c> if the transition was rejected (e.g. WorkItem already in a terminal state).
    /// </summary>
    Task<bool> TransitionWorkItemAsync(JobId jobId, WorkItemStatus status, CancellationToken ct,
        string? errorMessage = null, FailureReason? failureReason = null);

    /// <summary>
    /// Adds a pipeline run to the active runs collection.
    /// </summary>
    void AddRun(PipelineRun run);

    /// <summary>
    /// Appends output lines to the run's persistent storage.
    /// For in-memory mode: writes to the OutputRingBuffer.
    /// For distributed mode: writes to Redis List for cross-replica backlog.
    /// </summary>
    void AppendOutputLines(JobId jobId, IReadOnlyList<string> lines);

    /// <summary>
    /// Returns the full output backlog for a run. For distributed mode, reads from Redis List;
    /// for in-memory mode, reads from the OutputRingBuffer.
    /// Used by <c>SubscribeToRun</c> to push backlog to late-joining UI circuits.
    /// </summary>
    Task<IReadOnlyList<string>> GetOutputBacklogAsync(JobId jobId);

    /// <summary>
    /// Appends one chat entry to the run's persistent chat history.
    /// Delegates to the run service; in distributed mode writes to Redis.
    /// </summary>
    void AppendChatEntry(JobId jobId, ChatEntry entry);

    /// <summary>
    /// Returns the run's chat history, oldest entries first.
    /// Used by <c>SubscribeToRun</c> to seed <see cref="RunStateSnapshot.ChatHistory"/>.
    /// </summary>
    Task<IReadOnlyList<ChatEntry>> GetChatHistoryAsync(JobId jobId);

    /// <summary>
    /// Appends one quality-gate report to the run's persistent history.
    /// Delegates to the run service; in distributed mode writes to Redis.
    /// </summary>
    void AppendQualityGateReport(JobId jobId, QualityGateReport report);

    /// <summary>
    /// Returns the run's quality-gate history, oldest entries first.
    /// Used by <c>SubscribeToRun</c> to seed <see cref="RunStateSnapshot.QualityGateHistory"/>.
    /// </summary>
    Task<IReadOnlyList<QualityGateReport>> GetQualityGateHistoryAsync(JobId jobId);

    /// <summary>
    /// Removes a pipeline run from the active runs collection.
    /// </summary>
    void RemoveRun(JobId jobId);

    /// <summary>
    /// Returns all active runs assigned to the specified agent.
    /// </summary>
    IReadOnlyList<PipelineRun> GetActiveRunsByAgent(AgentId agentId);

    // ── Dispatch operations ─────────────────────────────────────────────

    /// <summary>
    /// Gets the current retry count for a work item (how many times it has been rejected and re-queued).
    /// Returns 0 if the work item doesn't exist or has no retries.
    /// </summary>
    Task<int> GetWorkItemRetryCountAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Re-queues a rejected work item: transitions it back to Pending status,
    /// increments RetryCount, clears DispatchedAt and AssignedAgentId.
    /// The drain service will pick it up again on the next cycle.
    /// </summary>
    Task RequeueWorkItemAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Resolves the effective <c>BrainReadOnly</c> flag for the given job by applying the full
    /// configuration resolution chain (global → project overrides → template overrides).
    /// Used by <see cref="AgentTokenRefreshService"/> to vend a read-only token for the brain
    /// when the resolved setting is true.
    /// </summary>
    /// <remarks>
    /// Fails closed: returns <c>true</c> (read-only) when the job, project, or configuration
    /// cannot be resolved, to prevent a misbehaving agent from obtaining write access.
    /// GitLab and personal-access-token brains are unaffected — they keep their own token
    /// regardless of this flag.
    /// </remarks>
    Task<bool> ResolveBrainReadOnlyAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Resolves provider config IDs from a WorkItem's payload (K8s mode fallback).
    /// Returns null if the work item doesn't exist or has no payload.
    /// Used by token vending when no in-memory PipelineRun exists.
    /// </summary>
    Task<(string? RepoProviderConfigId, string? BrainProviderConfigId)?> GetWorkItemProviderConfigIdsAsync(
        JobId jobId, CancellationToken ct);

    // ── History ─────────────────────────────────────────────────────────

    /// <summary>
    /// Persists a completed pipeline run to history (async).
    /// </summary>
    Task AddRunToHistoryAsync(PipelineRun run, CancellationToken ct = default);

    /// <summary>
    /// Returns all completed pipeline run summaries from history (async).
    /// </summary>
    Task<IReadOnlyList<PipelineRunSummary>> GetRunHistoryAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns the completed pipeline run summary for the specified run ID,
    /// or <see langword="null"/> when the run is not in history, the ID is not a valid GUID,
    /// or the store is unavailable.
    /// Use instead of <see cref="GetRunHistoryAsync"/> when only one run needs to be checked —
    /// this is a point lookup (O(1) DB query) rather than a full-history fetch.
    /// </summary>
    Task<PipelineRunSummary?> GetRunSummaryAsync(string runId, CancellationToken ct = default);

    // ── Issue provider operations ───────────────────────────────────────

    /// <summary>
    /// Loads all templates belonging to the specified project.
    /// Returns an empty list if no project store is available or the project has no templates.
    /// </summary>
    Task<IReadOnlyList<PipelineJobTemplate>> LoadTemplatesForProjectAsync(ProjectId projectId, CancellationToken ct);

    /// <summary>
    /// Loads a project by ID. Returns null if no project store is available or the project does not exist.
    /// </summary>
    Task<PipelineProject?> GetProjectByIdAsync(ProjectId projectId, CancellationToken ct);

    /// <summary>
    /// Loads provider configurations of the specified kind.
    /// </summary>
    Task<IReadOnlyList<ProviderConfig>> LoadProviderConfigsAsync(ProviderKind kind, CancellationToken ct);

    /// <summary>
    /// Gets a single provider configuration by ID and kind.
    /// </summary>
    Task<ProviderConfig?> GetProviderConfigByIdAsync(string id, ProviderKind kind, CancellationToken ct);

    /// <summary>
    /// Creates an issue provider from the given configuration.
    /// </summary>
    IIssueProvider CreateIssueProvider(ProviderConfig config);

    /// <summary>
    /// Creates a repository provider from the given configuration.
    /// </summary>
    IRepositoryProvider CreateRepositoryProvider(ProviderConfig config);

    /// <summary>
    /// Updates WorkItemEntity.LastProgressAt in the DB with throttling.
    /// Only writes if the current DB value is null or older than the throttle interval (5 minutes).
    /// Called from ReportStepTransition and Heartbeat to persist progress evidence for
    /// timeout enforcement across replicas.
    /// </summary>
    Task TouchLastProgressAsync(JobId jobId, DateTimeOffset timestamp, CancellationToken ct);

    /// <summary>
    /// Stores the branch of a running job in WorkItemEntity.BranchName, so housekeeping's
    /// active-branch guard skips that branch while the run is active. Called from
    /// ReportStepTransition when the step metadata carries the branch. Failures are logged,
    /// not thrown.
    /// </summary>
    Task RecordBranchNameAsync(JobId jobId, string branchName, CancellationToken ct);

    /// <summary>
    /// Reads IssueIdentifier and IssueProviderConfigId from a WorkItem in the database.
    /// Used for best-effort label recovery when no in-memory PipelineRun is available.
    /// Returns null if the work item doesn't exist or DB is not configured.
    /// </summary>
    Task<(string IssueIdentifier, string IssueProviderConfigId)?> GetWorkItemIssueMetadataAsync(
        JobId jobId, CancellationToken ct);

    /// <summary>
    /// True when a WorkItem store is configured — always the case in the API host, the process that
    /// hosts the hub. Orphan recovery then checks an agent's reported active job against the store
    /// before trusting it; hosts without a store (in-memory / test) keep the unverified behaviour.
    /// </summary>
    bool CanVerifyWorkItems { get; }

    /// <summary>
    /// Reads the server-side record of the work item with ID <paramref name="jobId"/>. Returns null
    /// when the work item does not exist, the ID is not a work item ID, or no store is configured.
    /// A failed read throws, so callers cannot mistake it for a missing work item.
    /// </summary>
    Task<WorkItemRunRecord?> GetWorkItemRunRecordAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Reads the current status of the work item with ID <paramref name="jobId"/>. Returns null when the work item
    /// does not exist, the ID is not a work item ID, or no store is configured. A failed read throws, so callers
    /// cannot mistake it for a missing work item.
    /// </summary>
    Task<WorkItemStatus?> GetWorkItemStatusAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// The consolidation kind of the job, from the in-memory run or else from the work item's record. Null when the
    /// job is not a consolidation run or is unknown. A failed read throws, so callers cannot mistake it for null.
    /// </summary>
    Task<ConsolidationRunType?> GetConsolidationRunTypeAsync(JobId jobId, CancellationToken ct);

    /// <summary>
    /// Updates a single field on the agent's registry entry.
    /// Use instead of direct <see cref="AgentEntry"/> property mutation so writes are
    /// visible to all replicas under <c>DistributedAgentRegistryService</c>.
    /// </summary>
    Task UpdateAgentFieldAsync(AgentId agentId, string field, string? value);

    /// <summary>
    /// Synchronously updates the local in-memory snapshot for the specified agent.
    /// Does <b>not</b> write to Redis. Use when <see cref="GetByConnectionId"/> must reflect
    /// the new field value immediately — before a fire-and-forget Redis write completes.
    /// </summary>
    void SetLocalAgentSnapshotField(AgentId agentId, string field, string? value);
}
