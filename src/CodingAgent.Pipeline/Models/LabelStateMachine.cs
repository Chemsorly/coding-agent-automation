using Serilog;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Defines the valid label transitions for the agent pipeline lifecycle.
/// This is the single authoritative source of truth for which label transitions are allowed.
/// Validation is observational only — invalid transitions log a warning but do NOT block execution.
/// </summary>
/// <remarks>
/// The valid transition map is documented in <c>docs/pipeline-orchestration.md</c> (Label Transitions).
/// Human-initiated transitions (re-labeling in GitHub UI) bypass this system and are not validated.
/// The <c>agent:generated</c> label is orthogonal (can coexist with any state) and is excluded.
/// </remarks>
public static class LabelStateMachine
{
    // TODO: Static ILogger captures Log.ForContext at class-load time. If Serilog is not yet
    //       configured (e.g., during unit test startup), this becomes a silent no-op and
    //       ValidateTransition warnings are lost. Consider a lazy pattern or ILogger parameter
    //       if log verification in tests becomes a requirement.
    private static readonly ILogger Logger = Log.ForContext(typeof(LabelStateMachine));

    /// <summary>
    /// The complete map of valid label transitions.
    /// Key = current label, Value = set of valid target labels.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> ValidTransitions =
        new Dictionary<string, IReadOnlySet<string>>
        {
            // Implementation flow
            [AgentLabels.Next] = new HashSet<string> { AgentLabels.InProgress },

            // PR rework flow (the label is on the pull request)
            [AgentLabels.Rework] = new HashSet<string> { AgentLabels.InProgress },

            [AgentLabels.InProgress] = new HashSet<string>
            {
                AgentLabels.Next,  // conflict-restart: auto re-queue via agent:next
                AgentLabels.Done,
                AgentLabels.Error,
                AgentLabels.Cancelled,
                AgentLabels.NeedsRefinement,
                AgentLabels.WontDo,
                AgentLabels.Review,
                AgentLabels.Triage,  // a failed triage dispatch reverts to agent:triage
                AgentLabels.Rework,  // a rework whose dispatch failed or whose credential is paused
                AgentLabels.EpicInProgress  // the sub-issues were created, or the dispatch of an epic review failed
            },

            // Recovery transitions (human re-labels for retry)
            [AgentLabels.Error] = new HashSet<string> { AgentLabels.Next, AgentLabels.InProgress, AgentLabels.Triage, AgentLabels.EpicInProgress },
            [AgentLabels.NeedsRefinement] = new HashSet<string> { AgentLabels.Next, AgentLabels.InProgress },
            [AgentLabels.Cancelled] = new HashSet<string> { AgentLabels.Next, AgentLabels.InProgress },
            // agent:state:done is a terminal state that can be force-requeued by manual dispatch.
            // IssueDrawerService.DispatchIssueAsync explicitly handles this transition via
            // AgentLabelOperations.SwapAsync, so it is a valid programmatic recovery path.
            [AgentLabels.Done] = new HashSet<string> { AgentLabels.Next, AgentLabels.InProgress },

            // Epic decomposition flow
            [AgentLabels.Epic] = new HashSet<string> { AgentLabels.InProgress },
            // A plan is approved (agent:epic-approved) or requested again (agent:epic). The other targets belong to a
            // triage: drafts are created or dismissed in the app, which ends it; a re-run (from the app or by a
            // person) sets agent:triage again.
            [AgentLabels.Review] = new HashSet<string>
            {
                AgentLabels.EpicApproved, AgentLabels.Epic, AgentLabels.Cancelled,
                AgentLabels.Triage, AgentLabels.EpicInProgress, AgentLabels.Done, AgentLabels.WontDo
            },
            [AgentLabels.EpicApproved] = new HashSet<string> { AgentLabels.InProgress },
            [AgentLabels.EpicInProgress] = new HashSet<string> { AgentLabels.InProgress },

            // Triage flow
            [AgentLabels.Triage] = new HashSet<string> { AgentLabels.InProgress },
        };

    /// <summary>
    /// Checks whether a transition from <paramref name="currentLabel"/> to <paramref name="targetLabel"/> is valid.
    /// </summary>
    /// <param name="currentLabel">The current agent label on the issue/PR, or null if none is present.</param>
    /// <param name="targetLabel">The target label to transition to.</param>
    /// <returns>True if the transition is valid or if no current label is set; false otherwise.</returns>
    public static bool IsValidTransition(string? currentLabel, string targetLabel)
    {
        // No current label — any target is valid (initial labeling)
        if (currentLabel is null)
            return true;

        // Empty target means "remove all labels" — always valid
        if (string.IsNullOrEmpty(targetLabel))
            return true;

        return ValidTransitions.TryGetValue(currentLabel, out var allowed)
            && allowed.Contains(targetLabel);
    }

    /// <summary>
    /// Validates a label transition and logs a warning if invalid.
    /// Does NOT block execution — this is observational only (fail-open).
    /// </summary>
    /// <param name="currentLabel">The current agent label, or null if none is present.</param>
    /// <param name="targetLabel">The target label to transition to.</param>
    /// <param name="identifier">The issue/PR identifier for log context.</param>
    /// <returns>True if the transition is valid; false if invalid (warning logged).</returns>
    public static bool ValidateTransition(string? currentLabel, string targetLabel, string? identifier = null)
    {
        if (IsValidTransition(currentLabel, targetLabel))
            return true;

        Logger.Warning(
            "Invalid label transition detected: {CurrentLabel} → {TargetLabel} on {Identifier}. " +
            "This may indicate a bug in the pipeline orchestration logic.",
            currentLabel, targetLabel, identifier ?? "(unknown)");

        return false;
    }
}
