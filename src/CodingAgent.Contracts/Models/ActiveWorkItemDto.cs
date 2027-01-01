namespace CodingAgent.Pipeline.Models;

/// <summary>
/// DTO representing an active (non-terminal) work item.
/// </summary>
public sealed record ActiveWorkItemDto
{
    public required Guid Id { get; init; }
    public required WorkItemStatus Status { get; init; }
    public required DateTimeOffset? DispatchedAt { get; init; }
    public required string AgentSelector { get; init; }
    public required string IssueIdentifier { get; init; }
    /// <summary>
    /// The K8s Job name assigned at dispatch time. Null for items not yet dispatched
    /// or dispatched before this field was added.
    /// Used by <c>ReconciliationLoop</c> to match live Jobs without recomputing the name.
    /// </summary>
    public string? K8sJobName { get; init; }

    /// <summary>
    /// Per-item software-level timeout in seconds, set at enqueue time from
    /// <c>PipelineConfiguration.AgentTimeout</c> (with per-project override applied).
    /// Used by <c>ReconciliationLoop.EnforceTimeoutsAsync</c> to enforce the correct timeout
    /// per work item rather than a single global threshold.
    /// Post-migration #2405 and post-insertion-guard (issue #2745), all new rows have a positive
    /// value. Rows with TimeoutSeconds ≤ 0 are silently skipped by
    /// <c>ReconciliationLoop.EnforceTimeoutsAsync</c> rather than force-failed.
    /// </summary>
    // NOTE [WARNING]: The doc comment above does not describe the recovery path for skipped items.
    // Items with TimeoutSeconds <= 0 are permanently exempt from session-timeout enforcement;
    // they rely on orphan cleanup (K8s job TTL / orphan-detection pass) and
    // EnforceDispatchedTimeoutAsync for eventual recovery. Callers constructing an ActiveWorkItemDto
    // with TimeoutSeconds = 0 intentionally should be aware these items will never be force-failed
    // by the timeout path. Consider expanding the XML doc to document this recovery behaviour.
    // (Correctness review [WARNING])
    public int TimeoutSeconds { get; init; }

    /// <summary>
    /// The pipeline step the agent is currently executing, populated from the in-memory
    /// <see cref="IOrchestratorRunService"/> when a live run is tracked for this work item.
    /// Null when the item was just dispatched and no run has been registered yet, or when the
    /// API process has restarted (in-memory state lost) and the Redis-backed path is not in use.
    /// </summary>
    public PipelineStep? CurrentStep { get; init; }

    /// <summary>
    /// Issue title extracted from <c>JobDistributionRequest.IssueDetail.Title</c> in the Payload.
    /// Null when payload is absent, has no IssueDetail, or payload is malformed.
    /// Populated by the API for display purposes only — not used by the Job Controller.
    /// </summary>
    public string? IssueTitle { get; init; }

    /// <summary>
    /// Web URL of the issue on the provider, extracted from <c>JobDistributionRequest.IssueDetail.Url</c>
    /// in the Payload. Null when payload is absent, has no IssueDetail, or payload is malformed.
    /// Populated by the API for display purposes only — enables "open in provider" links on in-flight rows.
    /// </summary>
    public string? IssueUrl { get; init; }

    /// <summary>
    /// Dispatch source extracted from <c>JobDistributionRequest.InitiatedBy</c> in the Payload
    /// (e.g. <c>"loop:issue"</c>, <c>"manual"</c>, <c>"consolidation:auto"</c>).
    /// Null when payload is absent or payload is malformed.
    /// Populated by the API for display purposes only — not used by the Job Controller.
    /// </summary>
    public string? InitiatedBy { get; init; }

    /// <summary>
    /// UTC timestamp when the WorkItem was created (enqueued).
    /// Used by <c>ReconciliationLoop.EnforceTimeoutsAsync</c> as a fallback timeout anchor
    /// when <c>DispatchedAt</c> is null (e.g. a write failure on the claim path).
    /// After a configurable grace window (<c>DispatchServiceOptions.NullDispatchedAtGraceWindowSeconds</c>),
    /// items with null <c>DispatchedAt</c> are force-failed using <c>CreatedAt</c> as the age anchor.
    /// Null when the DTO was constructed by test code that pre-dates this field;
    /// the reconciliation loop treats null as "just created" and skips enforcement.
    /// </summary>
    public DateTimeOffset? CreatedAt { get; init; }

    /// <summary>
    /// The work item's project (<c>WorkItemEntity.ProjectId</c>); null for work without a project.
    /// The web UI checks cancel actions on active items against it (Spec 049 Req 8.10).
    /// </summary>
    public Guid? ProjectId { get; init; }

    /// <summary>
    /// The provider config of <see cref="IssueIdentifier"/>: the tracker for an issue or epic, the repository for a
    /// review, whose identifier is a pull request number. A consolidation or an operator triage has a fixed value.
    /// Null when an API of an earlier release answers.
    /// </summary>
    public string? IssueProviderConfigId { get; init; }

    /// <summary>What the run does. Null when an API of an earlier release answers.</summary>
    public WorkItemTaskType? TaskType { get; init; }

    /// <summary>Consolidation run type from <c>JobDistributionRequest.ConsolidationRunType</c>. Null when payload is absent or not a consolidation run.</summary>
    public ConsolidationRunType? ConsolidationType { get; init; }

    /// <summary>Template ID from <c>JobDistributionRequest.ConsolidationTemplateId</c>. Null for global runs or when payload is absent.</summary>
    public string? ConsolidationTemplateId { get; init; }

    /// <summary>Template display name from <c>JobDistributionRequest.ConsolidationTemplateName</c>. Null when payload is absent or has no name.</summary>
    public string? ConsolidationTemplateName { get; init; }
}
