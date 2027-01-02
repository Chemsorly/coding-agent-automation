using System.Collections.Concurrent;
using System.Threading;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Represents a single pipeline run — the unit of work from issue dispatch through PR creation.
/// </summary>
/// <remarks>
/// <para>This is a partial class split by concern:</para>
/// <list type="bullet">
///   <item><c>PipelineRun.cs</c> — properties, computed members, and <see cref="ToSummary"/></item>
///   <item><c>PipelineRun.Factory.cs</c> — static factory methods (<see cref="CreateImplementation"/>, <see cref="CreateReview"/>, <see cref="CreateDecomposition"/>)</item>
///   <item><c>PipelineRun.Lifecycle.cs</c> — state mutation methods (<see cref="MarkCompleted()"/>, <see cref="ResetStartedAt"/>, <see cref="AddCodeReviewCounts"/>, <see cref="SetCodeReviewCounts"/>)</item>
/// </list>
/// <para><b>Thread-safety contract:</b></para>
/// <list type="bullet">
///   <item><b>Volatile fields:</b> <see cref="CurrentStep"/>, <see cref="AgentId"/> — single-word atomic read/write via <see cref="Volatile"/>.</item>
///   <item><b>Interlocked fields:</b> <see cref="StartedAt"/>, <see cref="StartedAtOffset"/>, <see cref="LastStepChangeAt"/>, <see cref="CodeReviewCriticalCount"/>/<see cref="CodeReviewWarningCount"/>/<see cref="CodeReviewSuggestionCount"/> — atomic read/exchange via <see cref="Interlocked"/>.</item>
///   <item><b>Lock-guarded pairs:</b> (<see cref="StartedAt"/>, <see cref="StartedAtOffset"/>) via <c>_startedAtLock</c>; (<see cref="CompletedAt"/>, <see cref="CompletedAtOffset"/>) via <c>_completedAtLock</c>. Both writes in each pair are always committed together under the respective lock.</item>
///   <item><b>Concurrent collections:</b> <see cref="CodeReviewAgentFindings"/>, <see cref="RetryErrors"/>, <see cref="ChatHistory"/>, <see cref="OutputLines"/>, <see cref="QualityGateHistory"/> — thread-safe containers.</item>
///   <item><b>Unprotected mutable properties:</b> everything else — callers must synchronize externally or ensure single-writer semantics.</item>
/// </list>
/// </remarks>
public sealed partial class PipelineRun
{
    public required string RunId { get; init; }
    public required IssueIdentifier IssueIdentifier { get; init; }
    // NOTE: Semantically set-once (populated after construction from fetched issue title). Cannot be init-only without restructuring call sites.
    public required string IssueTitle { get; set; }

    /// <summary>
    /// Whether the author of the run's subject is verified. Agent-local: not in the run's hash. False by default, which
    /// only means the title is normalized for prompts, and that changes only its invisible characters and line breaks.
    /// </summary>
    public bool IsSubjectAuthorVerified { get; set; }

    /// <summary>
    /// Whether the run read text by somebody outside the repository: its issue, a comment on it or a linked issue. Its pull
    /// request then stays a draft until a person marks it ready.
    /// </summary>
    public bool HasOutsideInput { get; set; }

    /// <summary>The title for prompt text. Branch names, PR titles and commit messages use <see cref="IssueTitle"/>.</summary>
    public string GetPromptIssueTitle() =>
        IsSubjectAuthorVerified ? IssueTitle : AgentTextNormalizer.NormalizeTitle(IssueTitle);

    /// <summary>Web URL of the issue on the provider, or null if unknown (populated from the fetched issue).</summary>
    public string? IssueUrl { get; set; }
    /// <summary>
    /// The provider config that holds the run's subject: the tracker for an issue or epic, the repository
    /// for a review's pull request (see <see cref="JobDistributionRequest.IssueProviderConfigId"/>).
    /// </summary>
    public required string IssueProviderConfigId { get; init; }
    public required string RepoProviderConfigId { get; init; }

    /// <summary>
    /// Current pipeline step. Uses a volatile backing field to ensure cross-thread visibility
    /// since this is read and written by SignalR hub methods.
    /// </summary>
    public PipelineStep CurrentStep
    {
        get => (PipelineStep)Volatile.Read(ref _currentStep);
        set => Volatile.Write(ref _currentStep, (int)value);
    }
    private int _currentStep;

    /// <summary>Highest pipeline step ever reached during this run (excludes terminal states). Used by the sidebar to show revisited steps.</summary>
    public PipelineStep HighWaterMark { get; set; }

    /// <summary>Deprecated UTC timestamp. Use <see cref="StartedAtOffset"/> for timezone-safe comparisons.</summary>
    /// <remarks>Uses Interlocked on ticks for thread-safe reads, matching the pattern used by
    /// <see cref="StartedAtOffset"/> and <see cref="LastStepChangeAt"/>.</remarks>
    [Obsolete("Use StartedAtOffset for timezone-safe comparisons")] // NOSONAR S1133 — kept for stored payloads and the DateTime compatibility path
    public DateTime StartedAt
    {
        get => new DateTime(Interlocked.Read(ref _startedAtTicks), DateTimeKind.Utc);
        internal set => Interlocked.Exchange(ref _startedAtTicks, value.Ticks);
    }
    private long _startedAtTicks;

    [Obsolete("Use CompletedAtOffset for timezone-safe comparisons")] // NOSONAR S1133 — kept for stored payloads and the DateTime compatibility path
    public DateTime? CompletedAt { get; set; }

    /// <summary>Timezone-safe shadow of <see cref="StartedAt"/>. Set alongside the original property.</summary>
    /// <remarks>Uses Interlocked on ticks for thread-safe reads (DateTimeOffset is 12 bytes, not atomic on x64).
    /// Writes to the pair (StartedAt, StartedAtOffset) are guarded by <see cref="_startedAtLock"/> in <see cref="ResetStartedAt"/>.</remarks>
    // TODO: Getter reconstructs DateTimeOffset with TimeSpan.Zero, discarding any non-UTC offset from the original value.
    //       Safe given all current callers pass UTC, but the implicit UTC contract is undocumented on the setter.
    //       Consider adding a Debug.Assert(value.Offset == TimeSpan.Zero) in the setter to prevent future misuse.
    public DateTimeOffset StartedAtOffset
    {
        get => new DateTimeOffset(Interlocked.Read(ref _startedAtOffsetTicks), TimeSpan.Zero);
        internal set => Interlocked.Exchange(ref _startedAtOffsetTicks, value.UtcTicks);
    }
    private long _startedAtOffsetTicks;

    /// <summary>Lock guarding compound writes to the (StartedAt, StartedAtOffset) pair in <see cref="ResetStartedAt"/>.</summary>
    private readonly System.Threading.Lock _startedAtLock = new System.Threading.Lock();

    /// <summary>Lock guarding compound writes to the (CompletedAt, CompletedAtOffset) pair in <see cref="MarkCompleted()"/>, <see cref="MarkCompleted(DateTimeOffset)"/>, and <see cref="SetCompletedAt"/>.</summary>
    private readonly System.Threading.Lock _completedAtLock = new System.Threading.Lock();

    /// <summary>Timezone-safe shadow of <see cref="CompletedAt"/>. Set alongside the original property.</summary>
    public DateTimeOffset? CompletedAtOffset { get; set; }

    /// <summary>
    /// Last time the pipeline step changed (set via ReportStepTransition).
    /// Used to detect stuck-in-Busy agents.
    /// Uses Interlocked on ticks for thread-safe reads/writes (DateTimeOffset is not atomic).
    /// </summary>
    public DateTimeOffset LastStepChangeAt
    {
        get => new DateTimeOffset(Interlocked.Read(ref _lastStepChangeAtTicks), TimeSpan.Zero);
        set => Interlocked.Exchange(ref _lastStepChangeAtTicks, value.UtcTicks);
    }
    private long _lastStepChangeAtTicks;

    public string? WorkspacePath { get; set; }
    public string? BranchName { get; set; }
    public string? FailureReason { get; set; }

    /// <summary>
    /// Typed failure category for the WorkItem FailureReason enum.
    /// Set when the failure mode is known (e.g., ExitCodeFailure, Timeout).
    /// </summary>
    public FailureReason? FailureCategory { get; set; }
    /// <summary>The last lines of the agent pod's own log, captured by the Job Controller when the pod crashed. Null otherwise.</summary>
    public IReadOnlyList<string>? PodLogTail { get; set; }
    /// <summary>The step the run was in when the platform failed it (timeout, lost pod); null when the run already had an end step.</summary>
    public PipelineStep? StoppedAtStep { get; set; }
    public string? PullRequestUrl { get; set; }

    /// <summary>The PR body content as last set. Used by the description generation step to prepend agent summary.</summary>
    public string? PullRequestBody { get; set; }

    /// <summary>Cohesive sub-state group for execution metrics (MAINT-13). Delegating properties below preserve the existing API surface.</summary>
    public RunMetrics Metrics { get; } = new();

    public int RetryCount { get => Metrics.RetryCount; set => Metrics.RetryCount = value; }

    /// <summary>Number of infrastructure CI retries (does not consume agent retry budget).</summary>
    public int InfrastructureRetryCount { get => Metrics.InfrastructureRetryCount; set => Metrics.InfrastructureRetryCount = value; }

    /// <summary>Agent-generated analysis content, populated during AnalyzingCode step.</summary>
    public string? AnalysisContent { get; set; }

    /// <summary>Number of code review iterations completed during the ReviewingCode step.</summary>
    public int CodeReviewIterationsCompleted { get; set; }

    /// <summary>Current code review iteration in progress (1-based), 0 when not reviewing.</summary>
    public int CodeReviewIterationInProgress { get; set; }

    /// <summary>Total code review iterations configured for this run.</summary>
    public int CodeReviewIterationsTotal { get; set; }

    /// <summary>
    /// Git tree of the working tree when the code review step ended (implementation runs only); null when the review
    /// did not run, every reviewer failed, or the snapshot failed. Worker-only, not stored in Redis.
    /// </summary>
    public string? ReviewedTreeSha { get; set; }

    /// <summary>
    /// Quality-gate fix attempts (part of <see cref="RetryCount"/>) that the review of fixes covered. The PR body names
    /// only the later ones. Worker-only, not stored in Redis.
    /// </summary>
    public int ReviewedFixAttempts { get; set; }

    private int _codeReviewCriticalCount;
    private int _codeReviewWarningCount;
    private int _codeReviewSuggestionCount;

    /// <summary>Number of [CRITICAL] findings detected across all review iterations. Thread-safe read via Volatile.Read.</summary>
    public int CodeReviewCriticalCount => Volatile.Read(ref _codeReviewCriticalCount);

    /// <summary>Number of [WARNING] findings detected across all review iterations. Thread-safe read via Volatile.Read.</summary>
    public int CodeReviewWarningCount => Volatile.Read(ref _codeReviewWarningCount);

    /// <summary>Number of [SUGGESTION] findings detected across all review iterations. Thread-safe read via Volatile.Read.</summary>
    public int CodeReviewSuggestionCount => Volatile.Read(ref _codeReviewSuggestionCount);

    /// <summary>Number of inline comments successfully submitted in this review.</summary>
    public int InlineCommentsPosted { get; set; }

    /// <summary>Whether fallback to body-only occurred (retries exhausted, API rejection, etc.).</summary>
    public bool InlineCommentsDegraded { get; set; }

    /// <summary>Reason for degradation, or null if inline comments posted successfully.</summary>
    public string? InlineCommentsDegradedReason { get; set; }

    /// <summary>Per-agent findings accumulated across all review iterations.</summary>
    public ConcurrentDictionary<string, string> CodeReviewAgentFindings { get; } = new();

    /// <summary>Thread-safe collections — mutated by orchestration service while UI reads via OnChange.</summary>
    public BoundedConcurrentQueue<string> RetryErrors { get; init; } = new(PipelineConstants.DefaultRetryErrorsCapacity);
    public BoundedConcurrentQueue<ChatEntry> ChatHistory { get; init; } = new(PipelineConstants.DefaultChatHistoryCapacity);
    public QualityGateReport? LatestQualityReport { get; set; }
    public BoundedConcurrentQueue<string> OutputLines { get; init; } = new(PipelineConstants.DefaultOutputLinesCapacity);

    /// <summary>Issue labels, populated when the issue is fetched.</summary>
    public IReadOnlyList<string> IssueLabels { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Conventional commit type for this run's PR title and commit messages, resolved when the issue
    /// is fetched.
    /// </summary>
    public string CommitType { get; set; } = ConventionalCommitTypes.Feature;

    /// <summary>History of quality gate reports across retry attempts.</summary>
    public BoundedConcurrentQueue<QualityGateReport> QualityGateHistory { get; init; } = new(PipelineConstants.DefaultQualityGateHistoryCapacity);

    /// <summary>Whether the baseline health check passed (null if step was skipped/disabled).</summary>
    public bool? BaselineHealthPassed { get; set; }

    /// <summary>Failure lines of the workspace baseline, set by AwaitBaselineStep; empty or null when it passed or could not run. Agent process only.</summary>
    public IReadOnlyList<string>? BaselineFailureDetails { get; set; }

    /// <summary>Whether existing analysis was reused (skipped agent analysis).</summary>
    public bool AnalysisSkipped { get; set; }

    /// <summary>Analysis gate recommendation, or null if no assessment was produced.</summary>
    public AnalysisGateResult? AnalysisRecommendation { get; set; }

    /// <summary>Structured acceptance criteria compliance report, or null if not produced/disabled.</summary>
    public AcceptanceCriteriaReport? AcceptanceCriteriaReport { get; set; }

    /// <summary>The authoritative label the agent applied for this run's terminal state (e.g. "agent:state:needs-refinement", "agent:state:wont-do"). Null if not explicitly set.</summary>
    public string? FinalLabel { get; set; }

    /// <summary>Non-blocking concerns from the analysis assessment.</summary>
    public IReadOnlyList<string> AnalysisConcerns { get; set; } = Array.Empty<string>();

    /// <summary>Hard blockers from the analysis assessment.</summary>
    public IReadOnlyList<string> AnalysisBlockingIssues { get; set; } = Array.Empty<string>();

    /// <summary>Whether the PR is a draft (quality gates failed after max retries).</summary>
    public bool IsDraftPr { get; set; }

    /// <summary>Repository display name (owner/repo).</summary>
    public string? RepositoryName { get; set; }

    /// <summary>
    /// The repository's base branch (provider setting <c>baseBranch</c>). Implementation runs diff against
    /// <c>origin/{BaseBranch}</c>; review runs use <see cref="ReviewPrTargetBranch"/> instead.
    /// </summary>
    public string BaseBranch { get; set; } = ProviderSettingKeys.DefaultBaseBranch;

    /// <summary>Session ID captured from the code generation agent, used for --resume-id in fix prompts.</summary>
    public string? CodegenSessionId { get; set; }

    /// <summary>
    /// True once an agent outside the code generation session (the warnings-only review fix) may have
    /// changed the branch. Quality gate retries resume the codegen session, so they add a hint to read
    /// the full diff. Agent-local: not part of the run hash, payloads or summaries.
    /// </summary>
    public bool ChangedBySeparateAgent { get; set; }

    /// <summary>Number of files changed during code generation, updated after agent execution.</summary>
    public int FilesChangedCount { get => Metrics.FilesChangedCount; set => Metrics.FilesChangedCount = value; }

    /// <summary>Lines added during code generation.</summary>
    public int LinesAdded { get => Metrics.LinesAdded; set => Metrics.LinesAdded = value; }

    /// <summary>Lines removed during code generation.</summary>
    public int LinesRemoved { get => Metrics.LinesRemoved; set => Metrics.LinesRemoved = value; }

    /// <summary>PR number extracted from the PR URL (e.g. "47").</summary>
    public string? PullRequestNumber { get; set; }

    /// <summary>Files excluded from the commit due to blacklist rules (from GIT-04).</summary>
    // NOTE: [ARC-10] Setter allows mutable List<string> assignment behind IReadOnlyList interface — deferred to separate issue
    public IReadOnlyList<string> BlacklistedFilesDetected { get; set; } = Array.Empty<string>();

    /// <summary>Model configured for the agent provider used in this run (e.g. "auto", "claude-sonnet-4.6").</summary>
    public string? ModelName { get; set; }

    /// <summary>Id of the agent profile the run's route named (spec 053 req 8.1); null for runs recorded before.</summary>
    public string? AgentProfileId { get; set; }

    /// <summary>Display name of that agent profile when the run was created; null for runs recorded before.</summary>
    public string? AgentProfileName { get; set; }

    /// <summary>Effort of the run's route (<c>auto</c> is the tool's default); null for runs recorded before.</summary>
    public string? AgentEffort { get; set; }

    /// <summary>Names of review agents that were executed during this run.</summary>
    public IReadOnlyList<string> CodeReviewAgentsRun { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Why the review step ran no reviewers, when it ran none; a PR review posts this as its skip comment.
    /// Null when reviewers ran, or when the step never started.
    /// </summary>
    public string? CodeReviewSkipReason { get; set; }

    /// <summary>True when every review agent of the last review iteration failed, so no review was produced.</summary>
    public bool CodeReviewAllAgentsFailed { get; set; }

    private AgentResult? _providerAbortResult;

    /// <summary>
    /// The first agent call of this run that failed because the credential's quota is used up or its login was
    /// rejected (Spec 056 DD14); null when no call did. Every later call fails the same way, so the run must end
    /// Failed before its PR is marked ready, and the API then pauses the credential and queues the work again.
    /// </summary>
    public AgentResult? ProviderAbortResult => Volatile.Read(ref _providerAbortResult);

    /// <summary>Keeps <paramref name="result"/> when it is the run's first quota or login failure. Thread-safe: review agents run in parallel.</summary>
    public void RecordProviderAbort(AgentResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        if (!result.Success && result.ErrorCategory is AgentErrorCategory.ProviderQuotaExhausted or AgentErrorCategory.PermanentAuthFailure)
            Interlocked.CompareExchange(ref _providerAbortResult, result, null);
    }

    /// <summary>AI-generated summary of what the PR changed (2-3 sentences), or null if generation failed/skipped.</summary>
    public string? CodeReviewChangeSummary { get; set; }

    /// <summary>AI-generated review verdict synthesizing findings (1-2 sentences), or null if generation failed/skipped.</summary>
    public string? CodeReviewVerdictSummary { get; set; }

    /// <summary>Brain repository provider config ID, or null if no brain repo selected.</summary>
    public string? BrainProviderConfigId { get; init; }

    /// <summary>Pipeline provider config ID, or null if no pipeline provider configured.</summary>
    public string? PipelineProviderConfigId { get; set; }

    /// <summary>Whether brain context was successfully loaded during pre-run sync.</summary>
    public bool BrainContextLoaded { get; set; }

    /// <summary>Number of knowledge files available in the .brain/ directory after sync.</summary>
    public int BrainKnowledgeFileCount { get; set; }

    /// <summary>Whether post-run brain updates were pushed successfully.</summary>
    public bool BrainUpdatesPushed { get; set; }

    // ── Brain v2 run-record fields (spec 054, req 8.1) ────────────────
    // These travel via the completion payload (keys 30-35) and are copied to PipelineRunSummary.

    /// <summary>Skills injection result (injected/empty/truncated/skipped_invalid/no_brain).</summary>
    public string? BrainSkillsResult { get; set; }

    /// <summary>Number of bytes in the injected brain skills text.</summary>
    public int? BrainSkillsBytes { get; set; }

    /// <summary>Brain commit SHA from which skills were injected.</summary>
    public string? BrainSkillsCommit { get; set; }

    /// <summary>Relative inbox file path written for this run.</summary>
    public string? BrainInboxFile { get; set; }

    /// <summary>True when the brain inbox push was attempted and failed.</summary>
    public bool? BrainPushFailed { get; set; }

    /// <summary>Web link of the commit that added or last rewrote the inbox file (D22).</summary>
    public string? BrainInboxFileUrl { get; set; }

    // ── Brain v2 agent-only fields (spec 054, DD4, T3) ────────────────
    // These are set only in the agent process and are never serialised to Redis or the API.

    /// <summary>The inbox text last composed for this run. A rewrite composes from it, never from the workspace. Agent-only — never leaves the pod.</summary>
    public string? BrainInboxText { get; set; }

    /// <summary>Brain evidence accumulated during the run. Agent-only — never leaves the pod.</summary>
    public CodingAgent.Pipeline.Brain.BrainEvidence? BrainEvidence { get; set; }

    /// <summary>Brain skills injected into this run. Agent-only — Text never leaves the pod.</summary>
    public CodingAgent.Pipeline.Brain.BrainSkillsInjection? BrainSkills { get; set; }

    /// <summary>Stack labels from the pipeline job template. Agent-only — set from the assignment.</summary>
    public IReadOnlyList<string> StackLabels { get; set; } = [];

    /// <summary>Feedback category labels of the project's earlier runs. Agent-only — set from the assignment.</summary>
    public FeedbackCategoryLabels? PreviousFeedbackCategories { get; set; }

    /// <summary>
    /// For implementation runs: the epic the run's issue is a part of, with all its parts. For an epic review: the
    /// epic itself, with its parts and their descriptions. Agent-only — set from the assignment.
    /// </summary>
    public EpicScope? EpicScope { get; set; }

    /// <summary>
    /// UTC timestamp recorded immediately after <c>UpdatePullRequestAsync(markReady: true)</c>
    /// completes successfully. Set independently of whether subsequent steps within the same
    /// <c>FinalizePullRequest</c> invocation (brain sync, reflection, PR description generation) succeed.
    /// Used by <see cref="CodingAgent.Pipeline.Services.CiPollingCoordinator.WaitForPostPrCiAsync"/>
    /// as the <c>notBefore</c> anchor to filter out push-event CI runs that completed before mark-ready,
    /// ensuring the post-PR CI check targets only the pull_request-event CI triggered by mark-ready.
    /// Null when the mark-ready call was skipped (draft PRs, invalid PR number, or API error).
    /// </summary>
    public DateTime? PrMarkedReadyAt { get; set; }

    /// <summary>Linked agent PR detected during rework mode, or null for new-issue runs.</summary>
    public LinkedPullRequest? LinkedPullRequest { get; set; }

    /// <summary>HEAD before the agent changed the pull request. Agent-only — never leaves the pod.</summary>
    public string? ReworkStartSha { get; set; }

    /// <summary>Whether this run pushed the branch. Agent-only — never leaves the pod.</summary>
    public bool HasPushedCommits { get; set; }

    /// <summary>Files with conflicts from rebase onto base branch, empty if no conflicts.</summary>
    public IReadOnlyList<string> MergeConflictFiles { get; set; } = Array.Empty<string>();

    /// <summary>Whether merge conflicts were force-resolved keeping main's version (main wins).</summary>
    public bool MergeForceResolved { get; set; }

    /// <summary>
    /// Per-file set of C# type and member names the branch had added in force-resolved conflict files
    /// (extracted from ForceResolvedContext.BranchChange diffs at CreateBranchStep time).
    /// Populated only when MergeForceResolved is true. Used post-codegen to detect re-applied vs dropped changes.
    /// Note: not persisted in Redis — silently defaults to empty after a Redis-restored run (acceptable corner case).
    /// </summary>
    // TODO: Public setter on both DroppedIdentifiersByFile and NotReappliedIdentifiersByFile misrepresents
    // the one-writer/many-readers contract: DroppedIdentifiersByFile is written only by CreateBranchStep,
    // NotReappliedIdentifiersByFile only by CheckDroppedIdentifiersStep. Consider restricting to init-only
    // setters or dedicated Set methods to make the ownership explicit and prevent accidental overwrites.
    public IReadOnlyDictionary<string, IReadOnlyList<string>> DroppedIdentifiersByFile { get; set; }
        = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>
    /// Per-file identifiers from DroppedIdentifiersByFile that were absent from the working tree
    /// after code generation completed. Populated by CheckDroppedIdentifiersStep.
    /// A file with an empty list is missing as a whole.
    /// Empty until that step runs; empty dict = nothing to report.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> NotReappliedIdentifiersByFile { get; set; }
        = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>How this run was initiated: "manual" or "loop".</summary>
    public string InitiatedBy { get; init; } = "manual";

    /// <summary>
    /// What the pipeline did with the branch when this run started.
    /// Set by <c>DetectReworkStep</c> after querying for existing agent PRs.
    /// Defaults to <see cref="RunMode.New"/> until DetectReworkStep runs.
    /// </summary>
    public RunMode RunMode { get; set; } = RunMode.New;

    /// <summary>Discriminates implementation vs review runs.</summary>
    public PipelineRunType RunType { get; init; } = PipelineRunType.Implementation;

    /// <summary>
    /// Computes the <see cref="LabelTargetKind"/> from <see cref="RunType"/>.
    /// Review and rework runs target pull requests; all other run types target issues.
    /// </summary>
    // TODO: Add unit tests verifying all PipelineRunType values (Implementation, Review, DecompositionAnalysis, Decomposition) produce the expected LabelTargetKind.
    public LabelTargetKind LabelTargetKind => RunType.IsPullRequestRun()
        ? LabelTargetKind.PullRequest
        : LabelTargetKind.Issue;

    /// <summary>
    /// Resolves the provider config ID for label operations based on <see cref="LabelTargetKind"/>.
    /// Review and rework runs target pull requests via <see cref="RepoProviderConfigId"/>;
    /// all other run types target issues via <see cref="IssueProviderConfigId"/>.
    /// </summary>
    public string ProviderConfigIdForLabel => LabelTargetKind == LabelTargetKind.PullRequest
        ? RepoProviderConfigId
        : IssueProviderConfigId;

    /// <summary>PR branch name for review and rework runs.</summary>
    public string? ReviewPrBranchName { get; init; }

    /// <summary>PR target branch for review and rework runs (e.g., "main", "develop"). Used for diff computation.</summary>
    public string? ReviewPrTargetBranch { get; init; }

    /// <summary>PR URL for review and rework runs.</summary>
    public string? ReviewPrUrl { get; init; }

    /// <summary>PR body/description for review and rework runs.</summary>
    public string? ReviewPrDescription { get; init; }

    /// <summary>PR author username for review and rework runs (used for [HUMAN/AUTHOR] attribution).</summary>
    public string? ReviewPrAuthor { get; init; }

    /// <summary>Whether the PR's author is on the repository.</summary>
    public bool ReviewPrAuthorVerified { get; init; }

    /// <summary>Pre-fetched linked issue details for review, rework and implementation runs.</summary>
    public IReadOnlyList<LinkedIssueContext>? LinkedIssueContexts { get; init; }

    /// <summary>
    /// Whether the PR conversation has a comment by a verified author, a bot's included. Agent-local: not in the
    /// run's hash. Set from the comment list, never from the conversation file, whose text comment authors control.
    /// </summary>
    public bool HasVerifiedPrComments { get; set; }

    /// <summary>
    /// Which agent is executing this run, or null for test runs.
    /// Uses <see cref="Volatile"/> read/write to ensure cross-thread visibility since this is
    /// written by the dispatch path (<c>RunLifecycleManager.AgentAcceptedRunAsync</c>) and read
    /// by the hub's run-status queries on other threads.
    /// </summary>
    public string? AgentId
    {
        get => Volatile.Read(ref _agentId);
        set => Volatile.Write(ref _agentId, value);
    }
    private string? _agentId;

    /// <summary>Agent provider config ID used for this run, or null for test runs.</summary>
    public string? AgentProviderConfigId { get; init; }

    /// <summary>
    /// Git commit SHA of the agent container that executed this run, or null for test/local runs.
    /// Populated from the SERVICE_VERSION env var (injected at image build time via BUILD_COMMIT_SHA ARG).
    /// Null for runs recorded before this field was introduced.
    /// </summary>
    public string? HarnessVersion { get; set; }

    /// <summary>Names of the enabled MCP servers configured for this run; null when none.</summary>
    public IReadOnlyList<string>? McpServers { get; set; }

    /// <summary>Project ID that owned the dispatching template at dispatch time.</summary>
    public string? ProjectId { get; set; }

    /// <summary>Project display name for UI rendering without reverse-lookup.</summary>
    public string? ProjectName { get; set; }

    /// <summary>
    /// For decomposition runs: whether the epic was polled from the project-level
    /// EpicIssueProviderId ("project-level") or the template's own IssueProviderId ("template-level").
    /// Null for non-decomposition runs.
    /// </summary>
    public string? DecompositionSource { get; init; }

    /// <summary>Agent Profile Id that was resolved at dispatch time.</summary>
    public string? ResolvedProfileId { get; set; }

    /// <summary>Ids of all Quality Gate Configuration entities resolved for this job.</summary>
    public IReadOnlyList<string> ResolvedQualityGateConfigIds { get; set; } = Array.Empty<string>();

    /// <summary>Ids of all Reviewer Configuration entities resolved for this job.</summary>
    public IReadOnlyList<string> ResolvedReviewerConfigIds { get; set; } = Array.Empty<string>();

    /// <summary>Structured feedback collected from the agent after this run completes.</summary>
    public RunFeedback? Feedback { get; set; }

    /// <summary>Accumulated total tokens across all agent invocations in this run.</summary>
    public long TotalTokens { get => Metrics.TotalTokens; set => Metrics.TotalTokens = value; }

    /// <summary>Accumulated total cost (USD, decimal) across all agent invocations, or null if no cost data available.</summary>
    public decimal? TotalCost { get => Metrics.TotalCost; set => Metrics.TotalCost = value; }

    /// <summary>Accumulated tokens served from prompt cache across all agent invocations in this run.</summary>
    public long CacheReadTokens { get => Metrics.CacheReadTokens; set => Metrics.CacheReadTokens = value; }

    /// <summary>Accumulated tokens written to prompt cache across all agent invocations in this run.</summary>
    public long CacheWriteTokens { get => Metrics.CacheWriteTokens; set => Metrics.CacheWriteTokens = value; }

    /// <summary>Number of sub-issues successfully created during the Decomposition phase.</summary>
    public int DecompositionSubIssuesCreated { get; set; }

    /// <summary>Total number of sub-issues attempted during the Decomposition phase.</summary>
    public int DecompositionSubIssuesAttempted { get; set; }

    /// <summary>Results of individual sub-issue creation attempts during the Decomposition phase.</summary>
    public IReadOnlyList<SubIssueCreationResult> SubIssueResults { get; set; } = [];

    /// <summary>Number of issues, open and recently closed, downloaded as context for a decomposition or triage.</summary>
    public int OpenIssuesDownloaded { get; set; }

    /// <summary>Consolidation run type (brain, refactoring, harness). Null for non-consolidation runs.</summary>
    public ConsolidationRunType? ConsolidationType { get; set; }

    /// <summary>Consolidation template ID, or null for global scope (harness suggestions).</summary>
    public string? ConsolidationTemplateId { get; set; }

    /// <summary>Human-readable result summary from the consolidation agent. Null until the run completes.</summary>
    public string? ConsolidationResultSummary { get; set; }

    /// <summary>Display name of the consolidation template, or null for global scope (harness suggestions).</summary>
    public string? ConsolidationTemplateName { get; set; }

    /// <summary>Outcome of the refactoring scan, or null for non-refactoring runs.</summary>
    public RefactoringScanOutcome? RefactoringScanOutcome { get; set; }

    /// <summary>Outcome of the brain consolidation, or null for non-brain-consolidation runs.</summary>
    public BrainConsolidationOutcome? BrainConsolidationOutcome { get; set; }

    /// <summary>Creates a <see cref="PipelineRunSummary"/> from this run's current state.</summary>
    /// <param name="finalStepOverride">If non-null, used as <see cref="PipelineRunSummary.FinalStep"/> instead of <see cref="CurrentStep"/>.</param>
    // NOTE: [ARC-10] FinalStep = CurrentStep without terminal state guard — edge case if called before TransitionTo completes
#pragma warning disable CS0618 // Obsolete members used intentionally for backward-compat serialization
    public PipelineRunSummary ToSummary(PipelineStep? finalStepOverride = null) => new()
    {
        RunId = RunId,
        IssueIdentifier = IssueIdentifier,
        IssueTitle = IssueTitle,
        IssueUrl = IssueUrl,
        QualityGateOutcomes = LatestQualityReport is { } qgReport ? FlattenQualityGates(qgReport) : null,
        FinalStep = finalStepOverride ?? CurrentStep,
        LastActiveStep = HighWaterMark,
        StartedAt = StartedAt,
        CompletedAt = CompletedAt,
        StartedAtOffset = StartedAtOffset,
        CompletedAtOffset = CompletedAtOffset,
        RetryCount = RetryCount,
        PullRequestUrl = PullRequestUrl,
        RunType = RunType,
        ReviewPrUrl = ReviewPrUrl,
        CodeReviewAgentsRun = CodeReviewAgentsRun,
        CodeReviewCriticalCount = CodeReviewCriticalCount,
        CodeReviewWarningCount = CodeReviewWarningCount,
        CodeReviewSuggestionCount = CodeReviewSuggestionCount,
        ModelName = ModelName,
        AgentProfileId = AgentProfileId,
        AgentProfileName = AgentProfileName,
        AgentEffort = AgentEffort,
        BrainRepoUsed = BrainProviderConfigId != null,
        BrainUpdatesPushed = BrainUpdatesPushed,
        BrainContextLoaded = BrainContextLoaded,
        BrainKnowledgeFileCount = BrainKnowledgeFileCount,
        // Brain v2 (spec 054)
        BrainSkillsResult = BrainSkillsResult,
        BrainSkillsBytes = BrainSkillsBytes,
        BrainSkillsCommit = BrainSkillsCommit,
        BrainInboxFile = BrainInboxFile,
        BrainPushFailed = BrainPushFailed,
        BrainInboxFileUrl = BrainInboxFileUrl,
        AgentId = AgentId,
        InitiatedBy = InitiatedBy,
        AnalysisRecommendation = AnalysisRecommendation,
        RunMode = RunMode,
        FailureReason = FailureReason,
        FailureCategory = FailureCategory,
        Outcome = ResolveOutcome(finalStepOverride ?? CurrentStep),
        Feedback = Feedback,
        TotalTokens = TotalTokens,
        TotalCost = TotalCost,
        CacheReadTokens = CacheReadTokens,
        CacheWriteTokens = CacheWriteTokens,
        PhaseBreakdown = Metrics.PhaseBreakdown.Count > 0
            ? Metrics.PhaseBreakdown.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
            : null,
        DecompositionSubIssuesCreated = DecompositionSubIssuesCreated,
        DecompositionSubIssuesAttempted = DecompositionSubIssuesAttempted,
        ProjectId = ProjectId,
        ProjectName = ProjectName,
        DecompositionSource = DecompositionSource,
        AgentProviderConfigId = AgentProviderConfigId,
        BranchName = BranchName,
        FilesChangedCount = FilesChangedCount,
        LinesAdded = LinesAdded,
        LinesRemoved = LinesRemoved,
        HarnessVersion = HarnessVersion,
        McpServers = McpServers,
        OutputTail = OutputLines.IsEmpty ? null : OutputLines.TakeLast(PipelineConstants.OutputTailCapacity).ToList(),
        PodLogTail = PodLogTail,
        StoppedAtStep = StoppedAtStep,
        IssueProviderConfigId = IssueProviderConfigId,
        RepoProviderConfigId = RepoProviderConfigId,
        BrainProviderConfigId = BrainProviderConfigId,
        PipelineProviderConfigId = PipelineProviderConfigId,
        ConsolidationType = ConsolidationType,
        ConsolidationTemplateId = ConsolidationTemplateId,
        ConsolidationResultSummary = ConsolidationResultSummary,
        ConsolidationTemplateName = ConsolidationTemplateName,
        RefactoringScanOutcome = RefactoringScanOutcome,
        BrainConsolidationOutcome = BrainConsolidationOutcome,
        // For new runs, RunId == WorkItemId (same GUID by contract in CreateFromWorkItem).
        // For consolidation runs the WorkItemId may differ from RunId (backfilled rows from the
        // ConsolidationRuns table may have a separate WorkItemId in the JSONB blob), so we expose
        // it via Guid.TryParse on RunId as the best approximation for in-memory runs.
        // Backfilled PipelineRunSummary rows have WorkItemId set directly in the constructor.
        WorkItemId = Guid.TryParse(RunId, out var wiGuid) ? wiGuid : null
    };
#pragma warning restore CS0618

    /// <summary>
    /// The outcome the run history stores for this run at its current step, or null while the step is not terminal.
    /// Spec 059 uses it to pick the notification of a finished run.
    /// </summary>
    public RunOutcome? ResolveTerminalOutcome() => ResolveOutcome(CurrentStep);

    /// <summary>The run's outcome for <paramref name="finalStep"/>, or null when that step is not terminal.</summary>
    private RunOutcome? ResolveOutcome(PipelineStep finalStep)
    {
        if (!finalStep.IsTerminal())
            return null;

        var status = CompletionOutcomeResolver.Resolve(finalStep, failureReason: null, failureCategory: null, failureFallback: string.Empty).Status;
        return RunOutcomeResolver.Resolve(status, finalStep, AnalysisRecommendation, FailureCategory, PullRequestUrl, IsDraftPr);
    }

    /// <summary>Flattens a quality-gate report into slim per-gate (name, passed) outcomes for the summary.</summary>
    private static List<GateOutcome> FlattenQualityGates(QualityGateReport report)
    {
        var outcomes = new List<GateOutcome>();
        if (report.QgcResults.Count > 0)
        {
            // Quality-gate-command mode: each configured command is its own named gate.
            foreach (var qgc in report.QgcResults)
                outcomes.Add(new GateOutcome(qgc.DisplayName, qgc.Passed));
        }
        else
        {
            // Legacy mode: Compilation is always present; Tests is included when populated.
            outcomes.Add(new GateOutcome(report.Compilation.GateName, report.Compilation.Passed));
            if (report.Tests is not null)
                outcomes.Add(new GateOutcome(report.Tests.GateName, report.Tests.Passed));
        }
        if (report.ExternalCi is { } externalCi) outcomes.Add(new GateOutcome(externalCi.GateName, externalCi.Passed));
        return outcomes;
    }
}
