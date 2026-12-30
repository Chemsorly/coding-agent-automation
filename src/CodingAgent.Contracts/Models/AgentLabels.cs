namespace CodingAgent.Pipeline.Models;

/// <summary>
/// The labels that drive the pipeline and show its state on issues and pull requests.
/// <c>agent:state:*</c> labels are set by the pipeline and show where the work stands; the other
/// <c>agent:*</c> labels are the ones a person picks to start or approve work. Only one of them all should be
/// present at a time, except <see cref="Generated"/>, which stays next to the others.
/// </summary>
public static class AgentLabels
{
    // Set by a person: each starts or approves work
    public const string Next = "agent:next";
    // On a pull request only: asks an agent to make the changes its comments ask for
    public const string Rework = "agent:rework";

    // Epic decomposition labels
    public const string Epic = "agent:epic";
    public const string EpicApproved = "agent:epic-approved";

    /// <summary>Starts a triage of the issue. Its drafts are approved in the app, never by a label.</summary>
    public const string Triage = "agent:triage";

    // Set by the pipeline: each shows a state
    public const string InProgress = "agent:state:in-progress";

    /// <summary>
    /// On an epic: its sub-issues are being built. When all of them are closed, the epic is reviewed. The pipeline sets it
    /// after a decomposition; a person sets it on an epic they split by hand, or to have an epic reviewed again.
    /// </summary>
    public const string EpicInProgress = "agent:state:epic";

    /// <summary>
    /// The result waits for a person: a decomposition plan to approve, or a root cause analysis with its drafts. The
    /// comment on the issue says which, and what to do next.
    /// </summary>
    public const string Review = "agent:state:review";
    public const string Error = "agent:state:error";
    public const string NeedsRefinement = "agent:state:needs-refinement";
    public const string WontDo = "agent:state:wont-do";
    public const string Cancelled = "agent:state:cancelled";
    public const string Done = "agent:state:done";

    // Consolidation label (applied to auto-generated issues)
    public const string Generated = "agent:generated";

    /// <summary>
    /// All agent labels with their display colors (without '#' prefix) and the description the tracker shows in its
    /// label picker (GitHub allows 100 characters).
    /// </summary>
    public static readonly IReadOnlyList<(string Name, string Color, string Description)> Definitions = new[]
    {
        (Next, "0e8a16", "Add this to start: an agent implements the issue, or reviews the pull request"),
        (Rework, "0e8a16", "Add this to a pull request: an agent makes the changes its comments ask for"),
        (Epic, "7057ff", "Add this to start: an agent plans how to split the epic into issues"),
        (EpicApproved, "0e8a16", "Add this to approve the plan: an agent creates the issues of the epic"),
        (Triage, "0b7285", "Add this to start: an agent looks for the cause of the reported problem"),
        (InProgress, "1d76db", "Set by the pipeline: an agent is working on this"),
        (EpicInProgress, "5319e7", "Set by the pipeline: the epic's issues are being built, a review follows"),
        (Review, "fbca04", "Set by the pipeline: the result waits for a person, see the latest comment"),
        (Error, "d73a4a", "Set by the pipeline: the run failed"),
        (NeedsRefinement, "fbca04", "Set by the pipeline: the issue needs more detail, see the latest comment"),
        (WontDo, "cfd3d7", "Set by the pipeline: no change is needed, or the triage was dismissed"),
        (Cancelled, "c5def5", "Set by the pipeline: the run was cancelled"),
        (Done, "0075ca", "Set by the pipeline: the run finished"),
        (Generated, "bfd4f2", "Set by the pipeline: it created this issue"),
    };

    /// <summary>All agent label names. Membership checks are case-insensitive.</summary>
    public static readonly IReadOnlySet<string> All =
        new HashSet<string>(Definitions.Select(d => d.Name), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Agent label names that are replaced during a status swap.
    /// This is <see cref="All"/> minus <see cref="Generated"/>: <c>agent:generated</c> is a
    /// provenance/kind label that is orthogonal to pipeline status and must survive label swaps
    /// (e.g. swapping a generated issue to <c>agent:state:in-progress</c> must not strip
    /// <c>agent:generated</c>). Only <see cref="AgentLabelOperations.SwapAsync"/> uses this set;
    /// <see cref="AgentLabelOperations.RemoveAllAsync"/> continues to use <see cref="All"/> because
    /// an explicit full-cleanup intentionally removes every agent label including provenance labels.
    /// Membership checks are case-insensitive.
    /// </summary>
    public static readonly IReadOnlySet<string> SwapTargets =
        new HashSet<string>(
            Definitions.Select(d => d.Name).Where(l => !string.Equals(l, Generated, StringComparison.OrdinalIgnoreCase)),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>Labels representing terminal pipeline states — should not be overwritten by recovery services.</summary>
    public static readonly IReadOnlySet<string> TerminalLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Done, Error, NeedsRefinement, WontDo, Cancelled, Review
    };

    /// <summary>
    /// Labels that make an issue ineligible for dispatch: every member of <see cref="TerminalLabels"/>.
    /// Manual dispatch from the issue drawer treats them as a force-requeue: it clears them and sets
    /// <c>agent:next</c> before creating the <c>WorkItem</c>.
    /// <para>
    /// Includes <c>agent:state:done</c> — a completed issue must not be re-dispatched automatically.
    /// Includes <c>agent:state:review</c> — an epic awaiting approval of its plan continues only once a
    /// person sets <c>agent:epic-approved</c> (decisions.md, "Epic decomposition: two-phase with human
    /// gate"), and a triaged issue waits for a person to create its drafts in the app or to request a
    /// re-run. The drawer rejects its manual dispatch instead of force-requeuing it.
    /// <c>agent:state:in-progress</c> is intentionally absent: a second WorkItem for an issue that is
    /// already running is blocked by the partial unique index on <c>WorkItems</c>, not this set.
    /// <c>agent:next</c> is also absent: it is the normal pre-dispatch signal and must not block dispatch.
    /// </para>
    /// </summary>
    public static readonly IReadOnlySet<string> DispatchIneligibleLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Done, Error, NeedsRefinement, WontDo, Cancelled, Review
    };

    /// <summary>
    /// Labels that require explicit human action to set. Agents may not set these via RequestLabelChange.
    /// Every member of this set must also be present in <see cref="All"/>; labels absent from <c>All</c>
    /// would be rejected by the prior guard and never reach the gated-label check.
    /// Membership checks are case-insensitive.
    /// </summary>
    public static readonly IReadOnlySet<string> DispatchGatedLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        EpicApproved,
        Rework
    };

    /// <summary>
    /// Issue labels that indicate the issue is actively queued or in-progress.
    /// Used by housekeeping collaborators to guard both conflict-rework label swaps and stale
    /// branch deletion. An issue bearing any of these labels must not be re-queued or have its
    /// branch deleted — work is either pending dispatch or currently running.
    /// Membership checks are case-insensitive.
    /// </summary>
    public static readonly IReadOnlySet<string> HousekeepingActiveLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Next,
        InProgress,
        Epic,
        EpicApproved,
        Review,
        EpicInProgress,
    };

    /// <summary>
    /// Issue labels representing an explicit human decision to abandon work.
    /// Conflict rework must not re-queue these issues as <c>agent:next</c>.
    /// Distinct from <see cref="HousekeepingActiveLabels"/> to avoid affecting stale-branch cleanup,
    /// which should still delete branches for these abandoned issues.
    /// <para>
    /// <c>agent:state:done</c> is intentionally <em>excluded</em>: it means the agent completed a run,
    /// but the resulting PR may still be open and conflicted. An open conflicted PR always needs
    /// rework regardless of the issue's current label.
    /// </para>
    /// <para>
    /// <c>agent:state:error</c> and <c>agent:state:needs-refinement</c> are intentionally excluded —
    /// they are human-placed signals that the issue should be re-queued for rework.
    /// </para>
    /// Membership checks are case-insensitive.
    /// </summary>
    public static readonly IReadOnlySet<string> HousekeepingTerminalReworkBlockers = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        WontDo,
        Cancelled,
    };

    /// <summary>
    /// Agent labels that are allowed on newly-created issues.
    /// All other <c>agent:*</c> labels are dropped when an agent requests issue creation.
    /// Membership checks are case-insensitive.
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedOnCreation = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        Next,
        Generated
    };

    /// <summary>
    /// Filters a caller-supplied label list for use in issue creation.
    /// Keeps non-agent labels (anything not in <see cref="All"/>) and labels in
    /// <see cref="AllowedOnCreation"/> (<c>agent:next</c> and <c>agent:generated</c>).
    /// All other <c>agent:*</c> labels are silently dropped; callers that need to log
    /// dropped labels should inspect the return value against the input.
    /// Comparisons are case-insensitive so mixed-case labels (e.g. "Agent:Epic-Approved")
    /// are correctly classified and dropped.
    /// </summary>
    public static IReadOnlyList<string> FilterForIssueCreation(IEnumerable<string> labels)
    {
        ArgumentNullException.ThrowIfNull(labels);
        // TODO: This guard uses string.IsNullOrEmpty while the parallel guard in CreateSubIssuesStep.cs
        // uses string.IsNullOrWhiteSpace. A label consisting only of whitespace (e.g. "   ") passes
        // IsNullOrEmpty, is not found in All, and is forwarded to the provider. Consider switching to
        // IsNullOrWhiteSpace for consistency with the CreateSubIssuesStep path.
        return labels
            .Where(l => !string.IsNullOrEmpty(l) &&
                        (!All.Contains(l) || AllowedOnCreation.Contains(l)))
            .ToList()
            .AsReadOnly();
    }

    /// <summary>
    /// Precedence ordering for resolving dual-label issues (excludes <see cref="Generated"/>,
    /// which is orthogonal and may legitimately coexist with any status label).
    /// When multiple agent:* labels are found on a single issue, the label with the lowest
    /// index in this list is retained and all others are removed.
    /// Terminal/completed states take priority over active states, reflecting the intended
    /// direction of the swap that left the issue in the dual-label state.
    /// </summary>
    public static readonly IReadOnlyList<string> DualLabelResolutionPrecedence = new[]
    {
        Done, Error, NeedsRefinement, WontDo, Cancelled, Review, EpicApproved,
        InProgress, Epic, EpicInProgress, Triage, Rework, Next
    };
}
