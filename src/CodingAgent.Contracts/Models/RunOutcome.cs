namespace CodingAgent.Pipeline.Models;

/// <summary>
/// How a finished run ended. Decided once by <see cref="RunOutcomeResolver"/> from the run's terminal state.
/// <para>
/// ⚠️ DB CONTRACT: stored as an integer in the PipelineRuns table. Append new members at the end with the next
/// value; never reorder, renumber or reuse a value.
/// </para>
/// </summary>
public enum RunOutcome
{
    /// <summary>The run finished its work without opening a pull request (review, decomposition, consolidation, merged PR).</summary>
    Succeeded = 0,

    /// <summary>The run opened a ready-for-review pull request.</summary>
    PrCreated = 1,

    /// <summary>The run opened a draft pull request.</summary>
    DraftPr = 2,

    /// <summary>The analysis gate decided no code change is needed (<c>agent:state:wont-do</c>).</summary>
    WontDo = 3,

    /// <summary>The analysis gate decided the issue is not ready (<c>agent:state:needs-refinement</c>).</summary>
    NeedsRefinement = 4,

    /// <summary>The run failed.</summary>
    Failed = 5,

    /// <summary>The run failed because it ran out of time.</summary>
    Timeout = 6,

    /// <summary>The run was cancelled, or its pull request was closed without merging.</summary>
    Cancelled = 7,

    /// <summary>The pull request conflicted with the base branch; the issue was re-queued automatically.</summary>
    ConflictRestart = 8,

    /// <summary>The run's credential could not be used; the work was queued again (spec 056).</summary>
    Requeued = 9,
}
