using CodingAgent.Pipeline.Models;

namespace CodingAgent.Infrastructure.Persistence.Entities;

/// <summary>
/// Represents a unit of work in the distribution queue, persisted to PostgreSQL.
/// Maps to the "WorkItems" table.
/// </summary>
public class WorkItemEntity
{
    public Guid Id { get; set; }
    public WorkItemTaskType TaskType { get; set; }
    public string IssueIdentifier { get; set; } = "";

    /// <summary>
    /// The provider config that holds the subject: the tracker for issues and epics, the repository for a
    /// review's pull request. Together with <see cref="IssueIdentifier"/> it is the work item's key.
    /// </summary>
    public string IssueProviderConfigId { get; set; } = "";
    public WorkItemStatus Status { get; set; }

    /// <summary>Full JobDistributionRequest serialized as JSONB string — contains NO secrets.
    /// Stored as string to avoid JsonDocument memory leaks (ArrayPool buffer retention).</summary>
    public string? Payload { get; set; }

    /// <summary>Sorted comma-joined agent selector labels for image resolution.</summary>
    public string AgentSelector { get; set; } = "";

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? DispatchedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? K8sJobName { get; set; }
    public string? AssignedAgentId { get; set; }
    public string? ErrorMessage { get; set; }
    public FailureReason? FailureReason { get; set; }
    public int RetryCount { get; set; }
    public int TimeoutSeconds { get; set; }

    /// <summary>Agent-reported result payload (JSONB string, nullable).</summary>
    public string? Result { get; set; }

    public Guid? ProjectId { get; set; }

    /// <summary>
    /// The original enqueue timestamp, carried forward across re-dispatches of the same issue.
    /// When a WorkItem is created for an issue that has prior WorkItems, this preserves the
    /// earliest CreatedAt from any predecessor. Falls back to CreatedAt when no prior exists.
    /// Used by the UI to show true "time in queue" rather than the latest WorkItem creation time.
    /// </summary>
    public DateTimeOffset? OriginalEnqueuedAt { get; set; }

    /// <summary>
    /// Last time the agent reported progress (step transition or heartbeat with active step).
    /// Updated with throttling (only when current DB value is >5 min stale) to reduce write load.
    /// Used by ReconciliationService for progress-aware timeout enforcement.
    /// </summary>
    public DateTimeOffset? LastProgressAt { get; set; }

    /// <summary>PVC name claimed from the pool for kiro agents, null for other agent types.</summary>
    public string? ClaimedPvcName { get; set; }

    /// <summary>
    /// W3C traceparent captured from the API span that created this WorkItem.
    /// Propagated to the worker K8s Job via the TRACEPARENT env var so the
    /// worker's spans attach to the originating API trace.
    /// </summary>
    public string? TraceParent { get; set; }

    /// <summary>
    /// Git branch name created by the agent. Null until the branch has been pushed.
    /// Populated via PostStatus(Running) after the agent's CreateBranchStep completes.
    /// Used by GET /api/pipeline-runs/active-branches to serve a DB-backed branch list
    /// that is immune to ghost runs caused by lost SignalR completion signals.
    /// </summary>
    public string? BranchName { get; set; }

    /// <summary>Concurrency token mapped to PostgreSQL xmin system column.</summary>
    public uint RowVersion { get; set; }

    /// <summary>
    /// Timestamp of the agent's first <c>GET /assignment</c> call for this work item.
    /// Set on the first call via a CAS UPDATE (WHERE FirstAssignmentAt IS NULL).
    /// Null until the agent fetches its assignment for the first time.
    /// Used by <c>WorkItemAgentEndpoints.GetAssignment</c> to record
    /// <c>workdistribution.pod_start_seconds</c> exactly once per WorkItem.
    /// </summary>
    public DateTimeOffset? FirstAssignmentAt { get; set; }

    /// <summary>
    /// Intra-queue dispatch priority. Higher values are dispatched first (ORDER BY PriorityWeight DESC, CreatedAt ASC).
    /// Manual dispatches receive 100; closed-loop dispatches receive 0 (the default).
    /// Allowed range: 0–1000.
    /// </summary>
    public int PriorityWeight { get; set; }

    /// <summary>
    /// Spec 056 D15, DD7: why dispatch last did not start this Pending item (<c>HoldReasons</c>); null when it was never
    /// held or was dispatched. Written only when the reason or the text changes.
    /// </summary>
    public string? HoldReason { get; set; }

    /// <summary>The text of <see cref="HoldReason"/> as the Work page shows it (at most 500 characters).</summary>
    public string? HoldText { get; set; }

    /// <summary>When <see cref="HoldReason"/> first appeared; kept while the same reason repeats.</summary>
    public DateTimeOffset? HeldAt { get; set; }

    /// <summary>
    /// Spec 056 DD7: the credential (<c>AgentCredentials</c>) of the item's last route resolution; null before it. The
    /// Scheduler's loop skips items of a credential it stopped for the cycle, except items with an empty
    /// <see cref="AgentSelector"/>: their route may have changed.
    /// </summary>
    public string? Credential { get; set; }

    /// <summary>
    /// Spec 061 DD2: the credential of the other route of the item's row when fallback routes are on: the fallback's
    /// first credential while the item runs on its main route, the main route's credential while it runs on its
    /// fallback; null when the row has no usable fallback. An item is held only when both credentials are paused.
    /// </summary>
    public string? FallbackCredential { get; set; }
}
