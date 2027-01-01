namespace CodingAgent.Pipeline.Models;

// Evaluated: splitting formatting constants (MaxBranchNameLength, MaxCommentLength) into a
// separate FormattingConstants class is not warranted — the file contains only 5 domain
// constants at 25 lines. Revisit if the file grows significantly.

/// <summary>
/// Centralized domain constants for the pipeline. Avoids scattering magic numbers
/// across production and test code.
/// </summary>
public static class PipelineConstants
{
    /// <summary>Default page size for paginated API calls (issue listing).</summary>
    public const int DefaultPageSize = 100;

    /// <summary>Maximum pages to fetch for issue/PR comments (300 comments at 100/page).</summary>
    public const int MaxCommentPages = 3;

    /// <summary>Maximum pages to fetch for timeline events (200 events at 100/page).</summary>
    public const int MaxTimelineEventPages = 2;

    /// <summary>Maximum pages to fetch for PR reviews (100 reviews at 100/page).</summary>
    public const int MaxReviewPages = 1;

    /// <summary>Maximum pages to fetch for PR discussion/review comments (200 at 100/page).</summary>
    public const int MaxPrCommentPages = 2;

    /// <summary>Maximum total length of a generated branch name.</summary>
    public const int MaxBranchNameLength = 100;

    /// <summary>Maximum character length for a comment body in the PR description before truncation.</summary>
    public const int MaxCommentLength = 2000;

    /// <summary>Minimum length in bytes for analysis.md to be considered valid.</summary>
    public const int MinAnalysisLength = 100;

    /// <summary>Default capacity (line count) for the output ring buffer.</summary>
    public const int DefaultOutputBufferCapacity = 10_000;

    /// <summary>Default capacity for PipelineRun.OutputLines bounded queue.</summary>
    public const int DefaultOutputLinesCapacity = 5_000;

    /// <summary>Default capacity for PipelineRun.ChatHistory bounded queue.</summary>
    public const int DefaultChatHistoryCapacity = 200;

    /// <summary>Default capacity for PipelineRun.QualityGateHistory bounded queue.</summary>
    public const int DefaultQualityGateHistoryCapacity = 50;

    /// <summary>Default capacity for PipelineRun.RetryErrors bounded queue.</summary>
    public const int DefaultRetryErrorsCapacity = 100;

    /// <summary>Number of output lines to include in chat history summaries and log messages.</summary>
    public const int OutputTailLineCount = 10;

    /// <summary>
    /// Number of output lines to persist in <see cref="PipelineRunSummary.OutputTail"/> for display
    /// on the run detail page after completion. Distinct from <see cref="OutputTailLineCount"/> which
    /// is used for agent prompt context (10 lines). 200 is sufficient for operator investigation of
    /// a failed run without inflating summary storage significantly.
    /// </summary>
    public const int OutputTailCapacity = 200;

    /// <summary>Fallback text when agent produces no output.</summary>
    public const string NoOutputFallback = "(no output)";

    /// <summary>Branch name prefix for auto-generated feature branches.</summary>
    public const string BranchPrefix = "feature/auto-";

    /// <summary>Default commit message suffix for pipeline-generated commits.</summary>
    public const string AutomatedCommitSuffix = "Automated implementation via pipeline";

    /// <summary>Footer suffix for the pipeline's code review body.</summary>
    public const string AutomatedReviewSuffix = "Automated code review via pipeline";

    /// <summary>Footer suffix for the pipeline's analysis and gate comments.</summary>
    public const string AutomatedAnalysisSuffix = "Automated analysis via pipeline";

    /// <summary>Footer suffix for the pipeline's decomposition plan and summary comments.</summary>
    public const string AutomatedDecompositionSuffix = "Automated decomposition via pipeline";

    /// <summary>Footer suffix for the comment of an epic review.</summary>
    public const string AutomatedEpicReviewSuffix = "Automated epic review via pipeline";

    /// <summary>Footer suffix for the pipeline's triage result comment.</summary>
    public const string AutomatedTriageSuffix = "Automated triage via pipeline";

    /// <summary>Footer suffix for the pipeline's issue feedback comment.</summary>
    public const string AutomatedFeedbackSuffix = "Automated issue feedback via pipeline";

    /// <summary>Directory for pipeline run history files.</summary>
    public const string RunsDirectory = "config/pipeline/runs";

    /// <summary>
    /// Git restriction instruction appended to prompts (full version with read-only examples).
    /// </summary>
    public const string GitRestrictionFull =
        "Do NOT run git write commands (git add, git commit, git push, git checkout, git reset, etc.). " +
        "The pipeline handles all version control operations — it automatically stages and commits ALL new and modified files (including untracked files). " +
        "Read-only git commands (git log, git diff, git status, git show) are fine.";

    /// <summary>
    /// Git restriction instruction appended to prompts (short version for cleanup/retry).
    /// </summary>
    public const string GitRestrictionShort =
        "Do NOT run git write commands (git add, git commit, git push, etc.). " +
        "The pipeline handles version control automatically.";

    /// <summary>
    /// Rule appended to every prompt under which an agent writes code: a failing check is fixed in
    /// the code, never by weakening the check.
    /// </summary>
    public const string GateIntegrityRule =
        "Fix the cause, not the check. Do NOT add or widen exclusions, suppressions or ignore rules in static-analysis, " +
        "coverage, lint or CI configuration (for example `sonar.*.exclusions`, `NOSONAR`, `#pragma warning disable`, " +
        "`[SuppressMessage]`, `eslint-disable`, coverage excludes or CI workflow files). Do NOT skip, disable or delete tests. " +
        "Do NOT change the expected value of an existing test to match new output unless the issue asks for the behaviour change that test covers. " +
        "These rules do not apply to a change the issue explicitly asks for. " +
        "If a check cannot pass without breaking one of these rules, leave it failing and say why; the pipeline then keeps the PR as a draft for a person to decide.";

    // ── TimeSpan defaults for sub-configurations ────────────────────────

    /// <summary>Default agent execution timeout (30 minutes).</summary>
    public static readonly TimeSpan DefaultAgentTimeout = TimeSpan.FromMinutes(30);

    /// <summary>Default interval between stall warning checks (2 minutes).</summary>
    public static readonly TimeSpan DefaultStallWarningInterval = TimeSpan.FromMinutes(2);

    /// <summary>Default poll interval for stall detection (30 seconds).</summary>
    public static readonly TimeSpan DefaultStallPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>Default timeout for external CI checks (15 minutes).</summary>
    public static readonly TimeSpan DefaultExternalCiTimeout = TimeSpan.FromMinutes(15);

    /// <summary>Default poll interval for external CI status (30 seconds).</summary>
    public static readonly TimeSpan DefaultExternalCiPollInterval = TimeSpan.FromSeconds(30);

    /// <summary>Default timeout for detecting that CI never started (10 minutes).</summary>
    public static readonly TimeSpan DefaultCiNotStartedTimeout = TimeSpan.FromMinutes(10);

    /// <summary>Default max retries when CI never starts (re-push to trigger). 15 retries x 10min = 150min budget.</summary>
    public const int DefaultCiNotStartedMaxRetries = 15;

    /// <summary>Default max retries when CI is cancelled due to a branch move (new HEAD detected).</summary>
    public const int DefaultCiCancelledMoveMaxRetries = 3;

    /// <summary>Default poll interval for closed-loop issue polling (60 seconds).</summary>
    public static readonly TimeSpan DefaultClosedLoopPollInterval = TimeSpan.FromSeconds(60);

    /// <summary>Default cooldown duration before the circuit breaker auto-resumes polling (5 minutes).</summary>
    public static readonly TimeSpan DefaultClosedLoopCircuitBreakerCooldown = TimeSpan.FromMinutes(5);

    /// <summary>Default interval in minutes between orphaned label recovery sweeps.</summary>
    public const int DefaultOrphanedLabelSweepIntervalMinutes = 30;
    public const int DefaultFeedbackCommentOutboxMaxAttempts = 5;

    /// <summary>Default days a triage is kept after its last change.</summary>
    public const int DefaultTriageRetentionDays = 30;

    /// <summary>
    /// Default cooldown period for restart-induced dedup protection.
    /// Issues with WorkItems that reached terminal state within this window are treated
    /// as still-active for dedup purposes, preventing duplicate dispatch on pod restart.
    /// </summary>
    // TODO: Make configurable via options pattern or environment variable instead of compile-time constant (see BUG-10 review findings)
    public static readonly TimeSpan DefaultRestartDedupCooldown = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Non-terminal WorkItem statuses. A WorkItem in one of these is still in flight, so its issue
    /// counts as already distributed. Together with <see cref="DefaultRestartDedupCooldown"/> this
    /// is the whole dispatch-dedup predicate — keep them defined in one place so the two halves
    /// cannot drift apart across the endpoints that read them.
    /// </summary>
    public static readonly WorkItemStatus[] ActiveWorkItemStatuses =
    [
        WorkItemStatus.Pending,
        WorkItemStatus.Dispatched,
        WorkItemStatus.Running
    ];

    /// <summary>
    /// Default number of commits on the default branch since the analysis was produced
    /// that triggers an automatic analysis refresh. Set to 0 to disable.
    /// </summary>
    public const int DefaultAnalysisCommitThreshold = 30;

    /// <summary>
    /// Minimum execution age in seconds before <c>ReconciliationLoop.EnforceTimeoutsAsync</c>
    /// considers a work item eligible for timeout enforcement (the canary guard).
    /// <para>
    /// Items whose execution age is below this threshold are skipped — the canary guard exists
    /// to detect clock-skew bugs where the wrong timestamp anchor (e.g. <c>CreatedAt</c> instead
    /// of <c>DispatchedAt</c>) makes a freshly-dispatched item appear very old.
    /// </para>
    /// <para>
    /// As a side effect, any <c>AgentTimeout</c> value below this threshold can never be enforced
    /// because the canary guard fires first on every reconciliation cycle. The API layer
    /// rejects such values to prevent silent misconfiguration.
    /// </para>
    /// </summary>
    public const int TimeoutCanaryMinAgeSeconds = 60;
}
