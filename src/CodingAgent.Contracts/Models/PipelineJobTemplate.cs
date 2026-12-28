using MessagePack;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// A persisted template defining which providers to use when polling a repository
/// for issues and dispatching pipeline jobs. Multiple templates enable round-robin
/// polling across repositories.
/// </summary>
[MessagePackObject]
public sealed record PipelineJobTemplate
{
    /// <summary>Optional brain repository provider config ID.</summary>
    [Key(0)]
    public string? BrainProviderId { get; init; }

    /// <summary>
    /// When true, the brain repository is read-only for this template — context is
    /// injected but no write-back occurs. Default false.
    /// </summary>
    [Key(1)]
    public bool BrainReadOnly { get; init; } = false;

    /// <summary>Whether this template dispatches decomposition jobs from epics. Default false.</summary>
    [Key(2)]
    public bool DecompositionEnabled { get; init; } = false;

    /// <summary>Whether this template is active for round-robin polling. Default true.</summary>
    [Key(3)]
    public bool Enabled { get; init; } = true;

    /// <summary>Unique identifier (GUID), generated on creation.</summary>
    [Key(4)]
    public required string Id { get; init; }

    /// <summary>Whether this template dispatches implementation jobs from issues. Default true.</summary>
    [Key(5)]
    public bool ImplementationEnabled { get; init; } = true;

    /// <summary>Issue provider config ID — used to poll for agent:next issues.</summary>
    [Key(6)]
    public required string IssueProviderId { get; init; }

    /// <summary>Operator-assigned display name (e.g., "DotNet Main Repo").</summary>
    [Key(7)]
    public required string Name { get; init; }

    /// <summary>Optional CI/pipeline provider config ID.</summary>
    [Key(8)]
    public string? PipelineProviderId { get; init; }

    /// <summary>Repository provider config ID — used for cloning and PR creation.</summary>
    [Key(9)]
    public required string RepoProviderId { get; init; }

    /// <summary>Whether this template dispatches PR review jobs. Default true.</summary>
    [Key(10)]
    public bool ReviewEnabled { get; init; } = true;

    // ── Housekeeping settings ─────────────────────────────────────────────

    /// <summary>
    /// When true, the poll cycle automatically triggers server-side branch updates on
    /// agent:state:done PRs that are behind the base branch. Default: false.
    /// Does not carry [ProjectOverridable] — this is tied to a specific repo provider
    /// on the template; project-level override has no meaningful semantics here.
    /// </summary>
    [Key(11)]
    public bool HousekeepingEnabled { get; init; } = false;

    /// <summary>
    /// Per-template override for the concurrency limit on branch update operations.
    /// When null, inherits <see cref="PipelineConfiguration.HousekeepingConcurrencyLimit"/>.
    /// The limit is enforced per repository (RepoProviderId), not per template.
    /// </summary>
    [Key(12)]
    public int? HousekeepingConcurrencyLimit { get; init; } = null;

    /// <summary>
    /// When true, the poll cycle deletes remote agent branches that have no open PR
    /// and whose linked issue is not actively being worked on. Default: false.
    /// Runs at the interval defined by <see cref="PipelineConfiguration.HousekeepingBranchCleanupIntervalMinutes"/>.
    /// </summary>
    [Key(13)]
    public bool HousekeepingBranchCleanupEnabled { get; init; } = false;

    /// <summary>
    /// When true, the loop picks up <c>agent:triage</c> issues in this template's tracker (and, for the
    /// project's first such template by name, in the project's epic tracker) and triages them. A triage
    /// started in the web UI does not need this switch. Default false.
    /// </summary>
    [Key(14)]
    public bool TriageEnabled { get; init; } = false;

    // ── Repository settings (moved from ProviderConfig) ───────────────────

    /// <summary>
    /// The repository's stack labels (spec 053 req 5.1): they pick the quality gate and reviewer configs whose match
    /// labels intersect them; a config without match labels always applies. They pick no agent. Null or empty: only the
    /// configs without match labels apply.
    /// </summary>
    [Key(15)]
    public IReadOnlyList<string>? RequiredLabels { get; init; }

    /// <summary>
    /// Environment secrets injected into setup step processes as environment variables.
    /// Keys are variable names, values are plaintext.
    /// A null or empty value behaves as an unset value.
    /// </summary>
    [Key(16)]
    public Dictionary<string, string>? Secrets { get; init; }

    /// <summary>
    /// Shell commands executed sequentially after clone, before the agent starts.
    /// Commands can reference Secrets via standard shell variable expansion ($KEY).
    /// A null or empty value behaves as an unset value.
    /// </summary>
    [Key(17)]
    public IReadOnlyList<SetupStep>? SetupSteps { get; init; }

    /// <summary>
    /// Optional markdown steering content written to the agent workspace before each run.
    /// A null or empty value behaves as an unset value.
    /// </summary>
    [Key(18)]
    public string? SteeringContent { get; init; }

    /// <summary>
    /// Path prefixes excluded from agent commits for this repository.
    /// Null means fall back to <see cref="PipelineConfiguration.BlacklistedPaths"/> global default.
    /// A null or empty value behaves as an unset value.
    /// </summary>
    [Key(19)]
    public IReadOnlyList<string>? BlacklistedPaths { get; init; }

    /// <summary>
    /// Repository rows (spec 053 req 3.1): routes that replace the global routes for this repository's work, per task
    /// type. There is no repository default row. Null means none stored; in a save body null means "keep the stored
    /// rows", and an empty dictionary clears them.
    /// </summary>
    [Key(20)]
    public IReadOnlyDictionary<WorkItemTaskType, AgentRoute>? AgentRoutes { get; init; }
}
