using MessagePack;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Agent → Orchestrator: Registration payload sent when an agent connects to the hub.
/// </summary>
[MessagePackObject]
public sealed record AgentRegistrationMessage
{
    [Key(0)]
    public required AgentId AgentId { get; init; }

    [Key(1)]
    public required string Hostname { get; init; }

    /// <summary>Reserved slot for wire compatibility (formerly AgentType).</summary>
    [Key(2)]
    public string? Reserved2 { get; init; }

    [Key(3)]
    public required IReadOnlyList<string> Labels { get; init; }

    /// <summary>
    /// Active job state included when agent has a running job during registration.
    /// Enables orchestrator to re-track runs after restart.
    /// </summary>
    [Key(4)]
    public ActiveJobState? ActiveJob { get; init; }
}

/// <summary>
/// Agent → Orchestrator: Active job state included in registration when agent has a running job.
/// Enables orchestrator to re-track runs after restart.
/// </summary>
[MessagePackObject]
public sealed record ActiveJobState
{
    [Key(0)] public required string RunId { get; init; }
    [Key(1)] public required string IssueIdentifier { get; init; }
    [Key(2)] public required string IssueTitle { get; init; }
    [Key(3)] public required string IssueProviderConfigId { get; init; }
    [Key(4)] public required string RepoProviderConfigId { get; init; }
    [Key(5)] public required string AgentProviderConfigId { get; init; }
    [Key(6)] public string? BrainProviderConfigId { get; init; }
    [Key(7)] public string? PipelineProviderConfigId { get; init; }
    [Key(8)] public required string InitiatedBy { get; init; }
    [Key(9)] public string? ResolvedProfileId { get; init; }
    [Key(10)] public string? ProjectId { get; init; }
    [Key(11)] public string? ProjectName { get; init; }
    [Key(12)] public required PipelineStep CurrentStep { get; init; }
    [Key(13)] public required DateTimeOffset StartedAt { get; init; }
    [Key(14)] public PipelineRunType RunType { get; init; }
    [Key(15)] public string? RepositoryName { get; init; }
    [Key(16)] public string? ModelName { get; init; }
    /// <summary>
    /// Web URL of the issue on the provider (e.g. GitHub HtmlUrl), or null if unknown.
    /// Wire-compat note: additive field — old agents omit it (null on the orchestrator side),
    /// new agents sending to an old orchestrator have it silently ignored. Both directions are safe.
    /// Added for issue #3095: restored runs were losing their issue URL on re-registration.
    /// </summary>
    [Key(17)] public string? IssueUrl { get; init; }
}

/// <summary>
/// Agent → Orchestrator: Periodic heartbeat confirming the agent is alive.
/// </summary>
[MessagePackObject]
public sealed record HeartbeatMessage
{
    [Key(0)]
    public required AgentId AgentId { get; init; }

    [Key(1)]
    public required DateTimeOffset Timestamp { get; init; }

    [Key(2)]
    public PipelineStep? CurrentStep { get; init; }

    [Key(3)]
    public long MemoryUsageMb { get; init; }
}

/// <summary>
/// Orchestrator → Agent: Job assignment containing all data needed to execute a pipeline run.
/// </summary>
[MessagePackObject]
public sealed record JobAssignmentMessage
{
    [Key(0)]
    public required string JobId { get; init; }

    [Key(1)]
    public required string IssueIdentifier { get; init; }

    [Key(2)]
    public required IssueDetail IssueDetail { get; init; }

    [Key(3)]
    public required ParsedIssue ParsedIssue { get; init; }

    /// <summary>Pre-fetched issue comments, capped at 50.</summary>
    [Key(4)]
    public required IReadOnlyList<IssueComment> IssueComments { get; init; }

    [Key(5)]
    public string? ExistingAnalysis { get; init; }

    [Key(6)]
    public bool ForceRefreshAnalysis { get; init; }

    [Key(7)]
    public LinkedPullRequest? LinkedPullRequest { get; init; }

    [Key(8)]
    public required string RepoProviderConfigId { get; init; }

    [Key(9)]
    public required string AgentProviderConfigId { get; init; }

    [Key(10)]
    public string? BrainProviderConfigId { get; init; }

    [Key(11)]
    public string? PipelineProviderConfigId { get; init; }

    /// <summary>Serialized provider configs (repository, agent, brain, pipeline — NO issue provider).</summary>
    [Key(12)]
    public required IReadOnlyList<ProviderConfig> ProviderConfigs { get; init; }

    [Key(13)]
    public required PipelineConfiguration PipelineConfiguration { get; init; }

    [Key(14)]
    public required string InitiatedBy { get; init; }

    [Key(15)]
    public string? ResolvedProfileId { get; init; }

    [Key(16)]
    public required IReadOnlyList<QualityGateConfiguration> QualityGateConfigs { get; init; }

    [Key(17)]
    public IReadOnlyList<McpServerConfig> McpServers { get; init; } = [];

    [Key(18)]
    public IReadOnlyList<ReviewerConfiguration> ReviewerConfigs { get; init; } = [];

    /// <summary>
    /// Pre-fetched linked issue contexts for PR review and implementation runs. Populated at dispatch time
    /// so the agent doesn't need IIssueProvider credentials. Null for other run types
    /// or when no linked issues were found.
    /// </summary>
    [Key(19)]
    public IReadOnlyList<LinkedIssueContext>? LinkedIssueContexts { get; init; }

    /// <summary>
    /// Discriminates implementation vs review runs. Defaults to Implementation for backward compatibility.
    /// </summary>
    [Key(20)]
    public PipelineRunType RunType { get; init; } = PipelineRunType.Implementation;

    /// <summary>PR target branch for review runs (e.g., "main", "develop"). Used for diff computation.</summary>
    [Key(21)]
    public string? ReviewPrTargetBranch { get; init; }

    /// <summary>PR body/description for review runs.</summary>
    [Key(22)]
    public string? ReviewPrDescription { get; init; }

    /// <summary>
    /// Project context for cross-repo decomposition. Populated at dispatch time when
    /// the epic originates from a project-level EpicIssueProviderId.
    /// Null for non-decomposition runs or per-template decomposition.
    /// </summary>
    [Key(23)]
    public DecompositionProjectContext? ProjectContext { get; init; }

    /// <summary>
    /// Project ID that owned the dispatching template at dispatch time.
    /// Used for telemetry tagging on the agent side.
    /// </summary>
    [Key(24)]
    public string? ProjectId { get; init; }

    /// <summary>
    /// Project display name for telemetry tagging on the agent side.
    /// </summary>
    [Key(25)]
    public string? ProjectName { get; init; }

    /// <summary>
    /// Project-level secrets resolved at dispatch time. Merged with repo-level secrets on the agent
    /// (repo wins on key collision) and injected as process-wide environment variables for the run.
    /// </summary>
    [Key(26)]
    public Dictionary<string, string>? ProjectSecrets { get; init; }

    /// <summary>PR author username for review runs (used for [HUMAN/AUTHOR] attribution in conversation context).</summary>
    [Key(27)]
    public string? ReviewPrAuthor { get; init; }

    /// <summary>Project-level steering content (markdown) to write to the workspace before agent invocation.</summary>
    [Key(28)]
    public string? ProjectSteeringContent { get; init; }

    /// <summary>Repository-level steering content (markdown) to write to the workspace before agent invocation.</summary>
    [Key(29)]
    public string? RepoSteeringContent { get; init; }

    /// <summary>
    /// W3C trace context (traceparent, tracestate) injected at dispatch time.
    /// Used by the agent to create a child span linked to the orchestrator's trace.
    /// Null when the orchestrator has no active trace or for backward compatibility.
    /// </summary>
    // TODO: Issue #562 specified [Key(28)] but Keys 28-29 were already allocated on main.
    // Using Key(30) to avoid breaking wire compatibility with deployed agents.
    [Key(30)]
    public Dictionary<string, string>? TraceContext { get; init; }

    /// <summary>
    /// Issue provider config ID from the orchestrator's dispatch context.
    /// Passed to the agent so it can relay back in ActiveJobState on re-registration.
    /// </summary>
    [Key(31)]
    public string? IssueProviderConfigId { get; init; }

    /// <summary>Task type discriminator — distinguishes implementation, review, decomposition, and consolidation.</summary>
    [Key(32)]
    public WorkItemTaskType TaskType { get; init; } = WorkItemTaskType.Implementation;

    /// <summary>Consolidation run type (Brain, RefactoringDetection). Only set for consolidation tasks.</summary>
    [Key(33)]
    public ConsolidationRunType? ConsolidationRunType { get; init; }

    /// <summary>Template ID for template-scoped consolidation runs. Null for global runs.</summary>
    [Key(34)]
    public string? ConsolidationTemplateId { get; init; }

    // Key(35) is retired (was ConsolidationWorkspacePath; the agent now chooses the workspace itself). Do not reuse.

    /// <summary>Which staleness signal triggered analysis force-refresh (null if not triggered).</summary>
    [Key(36)]
    public string? StalenessSignal { get; init; }

    /// <summary>Number of prior analysis refreshes for this issue (for OpenTelemetry).</summary>
    [Key(37)]
    public int AnalysisRefreshCount { get; init; }

    /// <summary>
    /// When true, created refactoring issues will receive both <c>agent:generated</c> and
    /// <c>agent:next</c> labels. Propagated from <see cref="ConsolidationRun.AutoDispatch"/>
    /// through the K8s/DB dispatch path. Defaults to <c>false</c> for backward compatibility.
    /// </summary>
    [Key(38)]
    public bool AutoDispatch { get; init; }

    /// <summary>
    /// The project's reviewers, which join the code review next to <see cref="ReviewerConfigs"/>. Empty when the
    /// project review is off.
    /// </summary>
    [Key(39)]
    public IReadOnlyList<ReviewAgent> ProjectReviewers { get; init; } = [];

    /// <summary>
    /// The project's other repositories. The agent clones them read-only into
    /// <see cref="AgentWorkspacePaths.ProjectReviewRepositoriesDirectory"/> for the project reviewers. Null when the
    /// project review is off.
    /// </summary>
    [Key(40)]
    public IReadOnlyList<RepositoryTarget>? ProjectReviewRepositories { get; init; }

    /// <summary>
    /// When the last consolidation of the same type and scope succeeded. Null for other task types, or when
    /// there is none in the run history.
    /// </summary>
    [Key(41)]
    public DateTimeOffset? ConsolidationLastSuccessfulRunUtc { get; init; }

    // Key(42) is retired (was ConsolidationFeedbackDataJson). Do not reuse.

    /// <summary>
    /// For triage runs: the triage's earlier attempts and the project's other triages, as Markdown for
    /// <see cref="AgentWorkspacePaths.TriageContextFilePath"/>. Rendered by the API at claim time.
    /// </summary>
    [Key(43)]
    public string? TriageContextMarkdown { get; init; }

    /// <summary>Which detection agent a refactoring scan runs. Propagated from <see cref="JobDistributionRequest.RefactoringFocus"/>.</summary>
    // Key(43) was occupied by TriageContextMarkdown; Key(44) is the correct assignment (issue #3583, resolved).
    [Key(44)]
    public RefactoringScanFocus RefactoringFocus { get; init; }

    /// <summary>Stack labels from the pipeline job template (spec 054, req 10, task 3.6). Wire-compat: additive.</summary>
    [Key(45)]
    public IReadOnlyList<string> StackLabels { get; init; } = [];

    /// <summary>Brain group for brain consolidation assignments (spec 054, req 10.2, task 3.6). Wire-compat: additive.</summary>
    [Key(46)]
    public IReadOnlyList<BrainGroupMember>? BrainGroup { get; init; }

    /// <summary>Whether the author of the PR under review is on the repository. Wire-compat: additive; from an older API it reads false.</summary>
    [Key(47)]
    public bool ReviewPrAuthorVerified { get; init; }

    /// <summary>Spec 061 DD6: the agent config of the row's fallback when it can take over inside the pod. Wire-compat: additive; an older API never sends it, an older agent ignores it.</summary>
    [Key(48)]
    public ProviderConfig? FallbackAgentConfig { get; init; }

    /// <summary>Spec 061 DD6: the credential of <see cref="FallbackAgentConfig"/>; null when there is none. Wire-compat: additive; an older API never sends it, an older agent ignores it.</summary>
    [Key(49)]
    public string? FallbackCredential { get; init; }

    /// <summary>For implementation runs: feedback category labels of the project's earlier runs. Wire-compat: additive; an older API never sends it, an older agent ignores it.</summary>
    [Key(50)]
    public FeedbackCategoryLabels? PreviousFeedbackCategories { get; init; }

    /// <summary>For implementation runs: the epic the issue is a part of, with all its parts. Wire-compat: additive; an older API never sends it, an older agent ignores it.</summary>
    [Key(51)]
    public EpicScope? EpicScope { get; init; }

    /// <summary>For triage runs: this is an epic check. Wire-compat: additive; an older API never sends it, an older agent ignores it and runs an ordinary triage.</summary>
    [Key(52)]
    public bool IsEpicCheck { get; init; }
}

/// <summary>
/// Agent → Orchestrator: Completion payload with full results of a pipeline run.
/// </summary>
[MessagePackObject]
public sealed record JobCompletionPayload
{
    [Key(0)]
    public required PipelineStep FinalStep { get; init; }

    [Key(1)]
    public string? FailureReason { get; init; }

    [Key(2)]
    public string? PullRequestUrl { get; init; }

    [Key(3)]
    public string? PullRequestNumber { get; init; }

    [Key(4)]
    public bool IsDraftPr { get; init; }

    [Key(5)]
    public int RetryCount { get; init; }

    [Key(6)]
    public required DateTimeOffset CompletedAt { get; init; }

    [Key(7)]
    public int FilesChangedCount { get; init; }

    [Key(8)]
    public int LinesAdded { get; init; }

    [Key(9)]
    public int LinesRemoved { get; init; }

    [Key(10)]
    public bool BrainUpdatesPushed { get; init; }

    [Key(11)]
    public AnalysisGateResult? AnalysisRecommendation { get; init; }

    [Key(12)]
    // Wire-compat note: previously bool IsRework (Key 12 = fixbool 0xc2/0xc3).
    // bool false (0xc2) → RunMode 0 (New) ✓; bool true (0xc3) → RunMode 1 (Retry) ✗ should be Rework.
    // RunMode.New (0) → bool false ✓; RunMode.Retry (1) → bool true ✓ (accidental); RunMode.Rework (2) → bool true ✓ (accidental).
    // Deployment must be atomic to avoid the bool-true → Retry mismap window.
    public RunMode RunMode { get; init; } = RunMode.New;

    [Key(13)]
    public IReadOnlyList<string> AnalysisConcerns { get; init; } = [];

    [Key(14)]
    public IReadOnlyList<string> AnalysisBlockingIssues { get; init; } = [];

    [Key(15)]
    public IReadOnlyList<string> BlacklistedFilesDetected { get; init; } = [];

    [Key(16)]
    public IReadOnlyList<string> CodeReviewAgentsRun { get; init; } = [];

    [Key(17)]
    public int CodeReviewCriticalCount { get; init; }

    [Key(18)]
    public int CodeReviewWarningCount { get; init; }

    [Key(19)]
    public int CodeReviewSuggestionCount { get; init; }

    [Key(20)]
    public RunFeedback? Feedback { get; init; }

    [Key(21)]
    public long TotalTokens { get; init; }

    [Key(22)]
    public decimal? TotalCost { get; init; }

    [Key(23)]
    public string? FinalLabel { get; init; }

    /// <summary>
    /// Typed failure category for the WorkItem FailureReason enum.
    /// When set, reporters use this instead of defaulting to <see cref="Models.FailureReason.AgentError"/>.
    /// Null means the reporter should apply its own default logic.
    /// </summary>
    [Key(24)]
    public FailureReason? FailureCategory { get; init; }

    /// <summary>
    /// Git commit SHA of the agent container that executed this run.
    /// Sourced from the SERVICE_VERSION env var (injected via BUILD_COMMIT_SHA ARG at image build time).
    /// Null for local/test runs and for agents on images built before this field was introduced.
    /// </summary>
    [Key(25)]
    public string? HarnessVersion { get; init; }

    /// <summary>
    /// Git branch name created during this run. Null for decomposition runs and for runs that
    /// failed before branch creation. Populated from PipelineRun.BranchName via BuildCompletionPayload.
    /// Used by HttpPrimaryCompletionReporter to post a Running+BranchName status update before
    /// reporting terminal status, so WorkItems.BranchName is populated in the DB and
    /// GET /api/pipeline-runs/active-branches can query it instead of relying on in-memory state.
    /// </summary>
    [Key(26)]
    public string? BranchName { get; init; }

    /// <summary>
    /// Per-phase LLM usage breakdown. Keys are normalized phase names (e.g. "analysis", "codegen").
    /// Null or empty when no phase data is available (e.g. old agent versions or failed runs).
    /// Wire-compat: additive field — old agents omit it (null on the orchestrator side).
    /// </summary>
    [Key(27)]
    public IReadOnlyDictionary<string, PhaseUsagePayload>? PhaseBreakdown { get; init; }

    /// <summary>
    /// Latest subscription rate-limit state per window seen during the run (Claude Code only).
    /// Null when the provider reported none. Wire-compat: additive field — old agents omit it.
    /// </summary>
    [Key(28)]
    public IReadOnlyList<AgentRateLimitObservation>? RateLimits { get; init; }

    /// <summary>
    /// Names of the enabled MCP servers configured for the run. Null when none.
    /// Wire-compat: additive field — old agents omit it.
    /// </summary>
    [Key(29)]
    public IReadOnlyList<string>? McpServers { get; init; }

    /// <summary>Skills injection result from the pre-run brain sync. Wire-compat: additive.</summary>
    [Key(30)]
    public string? BrainSkillsResult { get; init; }

    /// <summary>Number of bytes in the injected brain skills text. Wire-compat: additive.</summary>
    [Key(31)]
    public int? BrainSkillsBytes { get; init; }

    /// <summary>Brain commit SHA from which skills were injected. Wire-compat: additive.</summary>
    [Key(32)]
    public string? BrainSkillsCommit { get; init; }

    /// <summary>Relative inbox file path written for this run (e.g. inbox/2026-10-26_run.md). Wire-compat: additive.</summary>
    [Key(33)]
    public string? BrainInboxFile { get; init; }

    /// <summary>True when the brain inbox push was attempted and failed. Null from old agents = unknown. Wire-compat: additive.</summary>
    [Key(34)]
    public bool? BrainPushFailed { get; init; }

    /// <summary>Web link of the commit that added or last rewrote the inbox file (D22). Wire-compat: additive.</summary>
    [Key(35)]
    public string? BrainInboxFileUrl { get; init; }

    /// <summary>
    /// Spec 056: set on a Failed completion when the run stopped because its credential's quota is used up or its
    /// login was rejected. The API then pauses the credential and queues the work again. Wire-compat: additive.
    /// </summary>
    [Key(36)]
    public AgentProviderFailure? ProviderFailure { get; init; }
}

/// <summary>
/// Type of comment to post on the GitHub issue via the orchestrator.
/// </summary>
public enum CommentType
{
    Analysis,
    GateRejection,
    GateWontDo
}

/// <summary>
/// Agent → Orchestrator: Typed comment payload for issue comment posting.
/// Uses typed fields instead of byte[] to avoid double-serialization and enable log inspection.
/// </summary>
[MessagePackObject]
public sealed record CommentPayload
{
    [Key(0)]
    public string? AnalysisMarkdown { get; init; }

    [Key(1)]
    public string? AssessmentJson { get; init; }
}

/// <summary>
/// Orchestrator → Agent: Response to a token refresh request with a new short-lived token.
/// </summary>
[MessagePackObject]
public sealed record TokenRefreshResponse
{
    [Key(0)]
    public required string Token { get; init; }

    [Key(1)]
    public required DateTimeOffset ExpiresAt { get; init; }
}

/// <summary>
/// Orchestrator → Agent: Chat prompt assignment for interactive MCP validation/debugging.
/// Lighter than <see cref="JobAssignmentMessage"/> — no issue, no pipeline steps.
/// </summary>
[MessagePackObject]
public sealed record ChatPromptMessage
{
    /// <summary>Unique session ID for correlating responses back to this chat.</summary>
    [Key(0)]
    public required string SessionId { get; init; }

    /// <summary>The user's prompt text.</summary>
    [Key(1)]
    public required string Prompt { get; init; }

    /// <summary>Whether to use --resume (multi-turn continuation).</summary>
    [Key(2)]
    public bool UseResume { get; init; }

    /// <summary>MCP servers to write to the workspace before execution.</summary>
    [Key(3)]
    public IReadOnlyList<McpServerConfig> McpServers { get; init; } = [];

    /// <summary>
    /// Absolute path where MCP config should be written.
    /// Resolved from the agent provider config's "mcpConfigPath" setting.
    /// Examples: "/home/ubuntu/.kiro/settings/mcp.json" (Kiro CLI global),
    /// "/home/ubuntu/.claude/pipeline-mcp.json" (Claude Code CLI, passed via --mcp-config).
    /// </summary>
    [Key(4)]
    public string McpConfigPath { get; init; } = "/home/ubuntu/.kiro/settings/mcp.json";

    /// <summary>
    /// Stable identifier for the chat window, generated once in StartChat() and included
    /// in every prompt for the lifetime of that window. Used to scope the agent workspace
    /// directory so successive prompts share the same Kiro CLI session state.
    /// Defaults to "" for backward compatibility with SignalR-mode agents that don't send it.
    /// </summary>
    [Key(5)]
    public string ChatWindowId { get; init; } = "";

    /// <summary>
    /// Project-level secrets to inject as process-wide environment variables for the agent CLI invocation.
    /// Only injected on the first prompt (<see cref="UseResume"/> = false). Null = no secrets (no-op).
    /// Same security model as <see cref="JobAssignmentMessage.ProjectSecrets"/>.
    /// </summary>
    [Key(6)]
    public Dictionary<string, string>? ProjectSecrets { get; init; }

    /// <summary>
    /// Project-level steering content (markdown) to write to the workspace before the first prompt.
    /// Only written when <see cref="UseResume"/> = false. Null = no steering (no-op).
    /// </summary>
    [Key(7)]
    public string? ProjectSteeringContent { get; init; }

    /// <summary>
    /// Project ID for telemetry and context correlation. Null = no project selected.
    /// </summary>
    [Key(8)]
    public string? ProjectId { get; init; }

    /// <summary>
    /// Project display name for telemetry and context correlation. Null = no project selected.
    /// </summary>
    [Key(9)]
    public string? ProjectName { get; init; }

    /// <summary>
    /// Credential the Claude Code CLI uses (<see cref="ClaudeCodeAuthModes"/>), resolved from the
    /// agent provider config's "authMode" setting. Null = auto. Ignored by other providers.
    /// </summary>
    [Key(10)]
    public string? AgentAuthMode { get; init; }
}

/// <summary>
/// Agent → Orchestrator: Streamed chat response lines during interactive chat.
/// </summary>
[MessagePackObject]
public sealed record ChatResponseMessage
{
    [Key(0)]
    public required string SessionId { get; init; }

    [Key(1)]
    public required IReadOnlyList<string> Lines { get; init; }
}

/// <summary>
/// Agent → Orchestrator: Signals that the chat prompt execution has completed.
/// </summary>
[MessagePackObject]
public sealed record ChatCompletedMessage
{
    [Key(0)]
    public required string SessionId { get; init; }

    [Key(1)]
    public required int ExitCode { get; init; }

    [Key(2)]
    public string? Error { get; init; }

    /// <summary>
    /// The credential the prompt was billed to (<see cref="AgentCredentials"/>), for <see cref="RateLimits"/>.
    /// Wire-compat: additive field — older agents never send it.
    /// </summary>
    [Key(3)]
    public string? Credential { get; init; }

    /// <summary>The subscription usage the prompt's agent call reported (usage thresholds); null when none.</summary>
    [Key(4)]
    public IReadOnlyList<AgentRateLimitObservation>? RateLimits { get; init; }
}

/// <summary>
/// Orchestrator → Agent: Request to fetch available models from the CLI.
/// </summary>
[MessagePackObject]
public sealed record FetchModelsRequest
{
    [Key(0)]
    public required string RequestId { get; init; }

    /// <summary>
    /// Spec 058 req 2.4, DD5: the tool whose models to list (<c>kiro</c>, <c>claude</c>, <c>opencode</c>); null = kiro
    /// (an API before spec 058).
    /// </summary>
    [Key(1)]
    public string? Tool { get; init; }

    /// <summary>Spec 061 DD11: for Claude Code, <c>subscription</c> or <c>apiKey</c> — whose model list to fetch; null keeps the behaviour of an API before spec 061.</summary>
    [Key(2)]
    public string? AuthMode { get; init; }
}

/// <summary>
/// Agent → Orchestrator: Result of a FetchModels request.
/// </summary>
[MessagePackObject]
public sealed record FetchModelsResponse
{
    [Key(0)]
    public required string RequestId { get; init; }

    [Key(1)]
    public required IReadOnlyList<AgentModelInfo> Models { get; init; }

    [Key(2)]
    public string? Error { get; init; }
}

/// <summary>
/// Describes a single model available from the CLI.
/// </summary>
[MessagePackObject]
public sealed record AgentModelInfo
{
    [Key(0)]
    public string ModelId { get; init; } = "";

    [Key(1)]
    public string Description { get; init; } = "";

    [Key(2)]
    public double RateMultiplier { get; init; } = 1.0;

    /// <summary>
    /// The efforts this model accepts besides <c>auto</c>, when the tool names them per model (OpenCode's variants);
    /// null otherwise. An agent built before this field sends none.
    /// </summary>
    [Key(3)]
    public IReadOnlyList<string>? Efforts { get; init; }
}

/// <summary>
/// Per-phase LLM usage snapshot included in <see cref="JobCompletionPayload.PhaseBreakdown"/>.
/// Wire-serialized as part of the agent→orchestrator completion message.
/// </summary>
[MessagePackObject]
public sealed record PhaseUsagePayload
{
    /// <summary>Total LLM tokens consumed in this phase.</summary>
    [Key(0)]
    public long Tokens { get; init; }

    /// <summary>Total LLM cost in USD for this phase, or null if unavailable.</summary>
    [Key(1)]
    public decimal? Cost { get; init; }

    /// <summary>Number of agent CLI invocations (sessions) in this phase.</summary>
    [Key(2)]
    public int SessionCount { get; init; }

    /// <summary>Total agent execution time in seconds for this phase.</summary>
    [Key(3)]
    public double AgentTimeSeconds { get; init; }

    /// <summary>Normalized provider name (e.g. "kiro", "opencode"), or null if unknown.</summary>
    [Key(4)]
    public string? Provider { get; init; }

    /// <summary>Model name (e.g. "claude-sonnet-4-5"), or null if unknown.</summary>
    [Key(5)]
    public string? Model { get; init; }

    /// <summary>Input tokens (excluding cache reads and writes). Wire-compat: additive, 0 from old agents.</summary>
    [Key(6)]
    public long InputTokens { get; init; }

    /// <summary>Output tokens, excluding reasoning tokens.</summary>
    [Key(7)]
    public long OutputTokens { get; init; }

    /// <summary>Reasoning (thinking) tokens.</summary>
    [Key(8)]
    public long ReasoningTokens { get; init; }

    /// <summary>Tokens read from the prompt cache.</summary>
    [Key(9)]
    public long CacheReadTokens { get; init; }

    /// <summary>Tokens written to the prompt cache.</summary>
    [Key(10)]
    public long CacheWriteTokens { get; init; }

    /// <summary>Agent turns (model round trips), when the provider reports them.</summary>
    [Key(11)]
    public int Turns { get; init; }

    /// <summary>Web search requests the model made, when the provider reports them.</summary>
    [Key(12)]
    public int WebSearchRequests { get; init; }

    /// <summary>How the LLM calls were paid for (<see cref="AgentBillingModes"/>), or null if unknown.</summary>
    [Key(13)]
    public string? BillingMode { get; init; }

    /// <summary>
    /// MCP and web tool calls in this phase, keyed <c>server/tool</c>.
    /// Null when none were recorded. Wire-compat: additive field — old agents omit it.
    /// </summary>
    [Key(14)]
    public IReadOnlyDictionary<string, McpCallCounts>? ToolCalls { get; init; }

    /// <summary>
    /// MCP servers that could not be used in this phase, by name, with a <see cref="McpServerStatuses"/> value.
    /// Null when none. Wire-compat: additive field — old agents omit it.
    /// </summary>
    [Key(15)]
    public IReadOnlyDictionary<string, string>? UnavailableMcpServers { get; init; }

    /// <summary>
    /// Largest context one model call sent in this phase, in tokens, or null when not reported.
    /// Wire-compat: additive field — old agents omit it.
    /// </summary>
    [Key(16)]
    public long? PeakContextTokens { get; init; }

    /// <summary>
    /// Context window of the phase's main model in tokens, or null when not reported.
    /// Wire-compat: additive field — old agents omit it.
    /// </summary>
    [Key(17)]
    public long? ContextWindowTokens { get; init; }
}

/// <summary>
/// Agent → Orchestrator: Reports pipeline run events that should be recorded as metrics in the API.
/// Used for CI re-triggers, CI wait duration, agent stall events, and process timeouts —
/// all of which are recorded by the API (not agent pods) to avoid the first-increment Prometheus gap.
/// </summary>
[MessagePackObject]
public sealed record PipelineRunEventReport
{
    /// <summary>Kind of event being reported (closed set: see <see cref="PipelineRunEventKind"/>).</summary>
    [Key(0)]
    public required PipelineRunEventKind Kind { get; init; }

    /// <summary>
    /// For <see cref="PipelineRunEventKind.CiWait"/>: elapsed seconds from push to CI conclusion.
    /// Not used for other event kinds.
    /// </summary>
    [Key(1)]
    public double? DurationSeconds { get; init; }

    /// <summary>
    /// For <see cref="PipelineRunEventKind.CiWait"/>: CI polling stage (pre_pr or post_pr).
    /// For <see cref="PipelineRunEventKind.AgentStall"/>: stall phase (a PipelineTelemetry.RunPhases value).
    /// Not used for other event kinds.
    /// </summary>
    [Key(2)]
    public string? Stage { get; init; }

    /// <summary>
    /// For <see cref="PipelineRunEventKind.CiWait"/>: CI result (pass or fail).
    /// For <see cref="PipelineRunEventKind.AgentStall"/>: stall kind (stall_kill|process_death|process_timeout).
    /// Not used for other event kinds.
    /// </summary>
    [Key(3)]
    public string? Result { get; init; }

    /// <summary>
    /// For <see cref="PipelineRunEventKind.RateLimitReading"/>: the subscription usage readings of one agent call.
    /// Wire-compat: additive field — older agents never send it.
    /// </summary>
    [Key(4)]
    public IReadOnlyList<AgentRateLimitObservation>? RateLimits { get; init; }

    /// <summary>For <see cref="PipelineRunEventKind.CredentialFallback"/>: the switch. Wire-compat: additive field — older agents never send it.</summary>
    [Key(5)]
    public CredentialFallbackReport? Fallback { get; init; }
}

/// <summary>
/// Discriminator for <see cref="PipelineRunEventReport"/>.
/// </summary>
public enum PipelineRunEventKind
{
    /// <summary>CI re-trigger commit (empty push to restart CI that never started).</summary>
    CiNotStartedRetrigger = 0,

    /// <summary>CI polling concluded — records duration and outcome.</summary>
    CiWait = 1,

    /// <summary>Agent stall event (stall_kill, process_death, or process_timeout).</summary>
    AgentStall = 2,

    /// <summary>
    /// The subscription usage an agent call reported (<see cref="PipelineRunEventReport.RateLimits"/>): the API stores
    /// it and pauses the credential when a window reaches its usage threshold, while the run carries on.
    /// </summary>
    RateLimitReading = 3,

    /// <summary>
    /// Spec 061: a refused agent call switched the run to its same-image fallback
    /// (<see cref="PipelineRunEventReport.Fallback"/>); the run carries on.
    /// </summary>
    CredentialFallback = 4,
}
