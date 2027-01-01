namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Serialized to WorkItems.Payload (JSONB). Contains the full context needed
/// by an agent to execute a work item. Does NOT contain per-project runtime secrets.
/// </summary>
public record JobDistributionRequest
{
    /// <summary>Issue identifier (e.g., "owner/repo#123").</summary>
    public required IssueIdentifier IssueIdentifier { get; init; }

    /// <summary>
    /// ID of the provider config that holds the work item's subject: the issue tracker for issues and epics,
    /// the repository for a review's pull request. A pull request is identified by its repository and number,
    /// an issue by its tracker and number, so the two never share a work item key (in GitLab, issue #N and
    /// pull request !N are different things).
    /// </summary>
    public required string IssueProviderConfigId { get; init; }

    /// <summary>ID of the repository provider config for the work target.</summary>
    public required string RepoProviderConfigId { get; init; }

    /// <summary>ID of the brain provider config, if applicable.</summary>
    public string? BrainProviderConfigId { get; init; }

    /// <summary>ID of the pipeline provider config, if applicable.</summary>
    public string? PipelineProviderConfigId { get; init; }

    /// <summary>User or system identity that initiated this work item.</summary>
    public required string InitiatedBy { get; init; }

    /// <summary>
    /// When a person queued the work in the app, which accepts the issue as it is then (see <see cref="IssueAcceptance"/>).
    /// Null for every other work, whose acceptance is the label on the issue.
    /// </summary>
    public DateTimeOffset? AcceptedAt { get; init; }

    /// <summary>Type of work to perform.</summary>
    public required WorkItemTaskType TaskType { get; init; }

    /// <summary>
    /// The job template key the work runs on: set by the API's router when it creates the work item (spec 053 DD1).
    /// Callers leave it empty.
    /// </summary>
    public string AgentSelector { get; init; } = "";

    /// <summary>Maximum execution time in seconds before timeout.</summary>
    public required int TimeoutSeconds { get; init; }

    /// <summary>Project ID this work item belongs to, if any.</summary>
    public Guid? ProjectId { get; init; }

    /// <summary>Project display name, if any.</summary>
    public string? ProjectName { get; init; }

    /// <summary>Pipeline run type discriminator.</summary>
    public PipelineRunType RunType { get; init; }

    // --- Full issue context (pre-fetched at enqueue time) ---

    /// <summary>Full issue details fetched from the issue provider.</summary>
    public IssueDetail? IssueDetail { get; init; }

    /// <summary>Parsed issue structure (requirements, acceptance criteria, etc.).</summary>
    public ParsedIssue? ParsedIssue { get; init; }

    /// <summary>Issue comments at time of enqueue.</summary>
    public IReadOnlyList<IssueComment>? IssueComments { get; init; }

    /// <summary>Existing analysis content from a previous run, if any.</summary>
    public string? ExistingAnalysis { get; init; }

    /// <summary>Whether existing analysis should be force-refreshed (e.g., after gate rejection).</summary>
    public bool ForceRefreshAnalysis { get; init; }

    /// <summary>Which staleness signal triggered force-refresh (null if not staleness-triggered).</summary>
    public string? StalenessSignal { get; init; }

    /// <summary>Number of prior analysis refreshes for this issue (for OTel).</summary>
    public int AnalysisRefreshCount { get; init; }

    // --- Provider configs (serialized without secrets) ---

    /// <summary>
    /// Payload schema version discriminator.
    /// <list type="bullet">
    ///   <item><c>null</c> — old schema (pre-#2171): full config snapshot frozen at enqueue time.
    ///     <c>ProviderConfigs</c> is non-null. Served as-is from the frozen snapshot.</item>
    ///   <item><c>1</c> — new schema (post-#2171): minimal identity payload.
    ///     <c>ProviderConfigs</c> is null. All mutable config is fetched fresh at assignment time
    ///     via <c>AssignmentEnricher</c>.</item>
    /// </list>
    /// Replaces the fragile <c>ProviderConfigs == null</c> null-discriminator for schema detection.
    /// </summary>
    public int? PayloadSchemaVersion { get; init; }

    /// <summary>Provider configurations relevant to this work item.</summary>
    public IReadOnlyList<ProviderConfig>? ProviderConfigs { get; init; }

    /// <summary>Pipeline configuration snapshot at enqueue time.</summary>
    public PipelineConfiguration? PipelineConfiguration { get; init; }

    /// <summary>Resolved agent profile ID for this work item.</summary>
    public string? ResolvedProfileId { get; init; }

    /// <summary>
    /// The route the API pinned when it created the work item (spec 053 req 4.4): profile, tool, model, effort and
    /// source. Null for a work item created before spec 053; such an item is routed at claim.
    /// </summary>
    public AgentRouteSnapshot? Route { get; init; }

    /// <summary>Resolved agent provider config ID from the agent profile.</summary>
    public string? AgentProviderConfigId { get; init; }

    /// <summary>
    /// Spec 061 DD6: the agent config of the row's fallback when it can take over inside the pod. Set at delivery time
    /// by the assignment enricher; never part of the stored payload (WorkItemEntityBuilder.BuildMinimalPayload does not
    /// copy it) and never in <see cref="ProviderConfigs"/>.
    /// </summary>
    public ProviderConfig? FallbackAgentConfig { get; init; }

    /// <summary>Spec 061 DD6: the credential of <see cref="FallbackAgentConfig"/>; null when there is none.</summary>
    public string? FallbackCredential { get; init; }

    /// <summary>Quality gate configurations applicable to this work item.</summary>
    public IReadOnlyList<QualityGateConfiguration>? QualityGateConfigs { get; init; }

    /// <summary>Reviewer configurations applicable to this work item.</summary>
    public IReadOnlyList<ReviewerConfiguration>? ReviewerConfigs { get; init; }

    /// <summary>MCP server configurations for the agent workspace.</summary>
    public IReadOnlyList<McpServerConfig>? McpServers { get; init; }

    /// <summary>Project-level steering content (markdown) for agent workspace.</summary>
    public string? ProjectSteeringContent { get; init; }

    /// <summary>Repository-level steering content (markdown) for agent workspace.</summary>
    public string? RepoSteeringContent { get; init; }

    /// <summary>W3C trace context (traceparent, tracestate) for distributed tracing.</summary>
    public Dictionary<string, string>? TraceContext { get; init; }

    /// <summary>Pre-fetched linked issue contexts: the issues a reviewed pull request refers to, or an implementation run's parent and mentioned issues.</summary>
    public IReadOnlyList<LinkedIssueContext>? LinkedIssueContexts { get; init; }

    // --- Review-specific ---

    /// <summary>Linked pull request metadata for review runs.</summary>
    public LinkedPullRequest? LinkedPullRequest { get; init; }

    /// <summary>Target branch of the PR under review.</summary>
    public string? ReviewPrTargetBranch { get; init; }

    /// <summary>Description/body of the PR under review.</summary>
    public string? ReviewPrDescription { get; init; }

    /// <summary>Author of the PR under review.</summary>
    public string? ReviewPrAuthor { get; init; }

    /// <summary>Whether the author of the PR under review is on the repository. Missing in a work item stored before this field, it reads false.</summary>
    public bool ReviewPrAuthorVerified { get; init; }

    // --- Decomposition-specific ---

    /// <summary>Project context for cross-repo decomposition.</summary>
    public DecompositionProjectContext? ProjectContext { get; init; }

    /// <summary>Scope of a decomposition: "project-level" for a project epic, "template-level" for a repo epic.</summary>
    public string? DecompositionSource { get; init; }

    // --- Project review (implementation and PR review runs) ---

    /// <summary>The project's reviewers, which join the code review (see <see cref="PipelineProject.ActiveProjectReviewers"/>). Empty or null when the project review is off.</summary>
    public IReadOnlyList<ReviewAgent>? ProjectReviewers { get; init; }

    /// <summary>The project's other repositories, which the project reviewers read from read-only clones. Null when the project review is off.</summary>
    public IReadOnlyList<RepositoryTarget>? ProjectReviewRepositories { get; init; }

    // --- Consolidation-specific ---

    /// <summary>The consolidation run type (Brain, RefactoringDetection).</summary>
    public ConsolidationRunType? ConsolidationRunType { get; init; }

    /// <summary>Template ID for template-scoped consolidation runs (null for global).</summary>
    public string? ConsolidationTemplateId { get; init; }

    /// <summary>Display name of the template for template-scoped consolidation runs (null for global).</summary>
    public string? ConsolidationTemplateName { get; init; }

    /// <summary>
    /// When the last consolidation of the same type and scope succeeded; null when there is none in the run
    /// history. Set at delivery time; brain consolidation focuses on what changed since.
    /// </summary>
    public DateTimeOffset? ConsolidationLastSuccessfulRunUtc { get; init; }

    /// <summary>
    /// For triage runs: the triage's earlier attempts and the project's other triages, as Markdown. Set at
    /// delivery time by the assignment enricher; never part of the stored payload.
    /// </summary>
    public string? TriageContextMarkdown { get; init; }

    /// <summary>
    /// For implementation runs: feedback category labels of the project's earlier runs. Set at delivery time by the
    /// assignment enricher; never part of the stored payload.
    /// </summary>
    public FeedbackCategoryLabels? PreviousFeedbackCategories { get; init; }

    /// <summary>
    /// For implementation runs: the epic the issue is a part of, with all its parts. For an epic review: the epic
    /// itself, with its parts and their descriptions. Set at delivery time by the assignment enricher; never part of
    /// the stored payload.
    /// </summary>
    public EpicScope? EpicScope { get; init; }

    /// <summary>
    /// When true, created refactoring issues will receive both <c>agent:generated</c> and
    /// <c>agent:next</c> labels. Propagated through the queue/drain/K8s path to ensure
    /// the flag reaches the executor even when the job is enqueued and dispatched later.
    /// Defaults to <c>false</c> for backward compatibility.
    /// </summary>
    public bool AutoDispatch { get; init; }

    /// <summary>
    /// Which detection agent a refactoring scan runs. Propagated like <see cref="AutoDispatch"/>.
    /// Defaults to <see cref="RefactoringScanFocus.All"/>, so payloads written before this field existed run every agent.
    /// </summary>
    public RefactoringScanFocus RefactoringFocus { get; init; }

    /// <summary>
    /// Pre-assigned run/job ID from orchestration. When set, the work distributor
    /// should use this as the WorkItem ID instead of generating a new one.
    /// This ensures the agent's jobId matches the in-memory PipelineRun.RunId
    /// for hub method routing (token refresh, step transitions, etc.).
    /// </summary>
    public string? RunId { get; init; }

    /// <summary>Stack labels from the pipeline job template (spec 054, req 10, task 3.6).</summary>
    public IReadOnlyList<string>? StackLabels { get; init; }

    /// <summary>Brain group for brain consolidation assignments (spec 054, req 10.2, task 3.6).</summary>
    public IReadOnlyList<BrainGroupMember>? BrainGroup { get; init; }
}

// ── Brain v2 fields (spec 054, req 10, task 3.6) ──
// Added here as extension properties (the record uses init properties).
