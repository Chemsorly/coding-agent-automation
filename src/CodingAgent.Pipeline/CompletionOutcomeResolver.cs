using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline;

/// <summary>
/// Maps a <see cref="PipelineStep"/> to a terminal <see cref="WorkItemStatus"/> and derives the
/// corresponding error message and <see cref="FailureReason"/> from the completion payload.
/// </summary>
/// <remarks>
/// Shared between <c>CodingAgent.Agent</c> (HTTP primary completion path) and
/// <c>CodingAgent.AgentGateway</c> (SignalR secondary completion path) so that both
/// channels apply identical outcome mapping. Previously lived in
/// <c>CodingAgent.AgentGateway</c> only, which caused <c>ConflictRestart</c> to be
/// recorded as <c>Failed/AgentError</c> on the HTTP path (issue #2956).
/// </remarks>
public static class CompletionOutcomeResolver
{
    /// <summary>
    /// Resolves the terminal outcome for a completed job.
    /// </summary>
    /// <param name="finalStep">The pipeline step reported by the agent.</param>
    /// <param name="failureReason">
    /// The human-readable failure reason string from the run or payload.
    /// Used as the primary error message when the outcome is <see cref="WorkItemStatus.Failed"/>.
    /// </param>
    /// <param name="failureCategory">
    /// The structured failure category from the payload.
    /// Defaults to <see cref="FailureReason.AgentError"/> when null and the outcome is Failed.
    /// </param>
    /// <param name="failureFallback">
    /// Site-specific fallback string used as the error message when <paramref name="failureReason"/> is null
    /// and the outcome is Failed. Each call site passes a distinct string so operators can identify
    /// which code path produced the error.
    /// </param>
    /// <returns>
    /// A tuple of (<see cref="WorkItemStatus"/>, error message or null, <see cref="FailureReason"/> or null).
    /// Error message and failure reason are non-null only when the status is <see cref="WorkItemStatus.Failed"/>.
    /// </returns>
    public static (WorkItemStatus Status, string? ErrorMsg, FailureReason? FailureReason)
        Resolve(PipelineStep finalStep, string? failureReason, FailureReason? failureCategory, string failureFallback)
    {
        // NOTE: [WARNING] failureFallback is non-nullable but has no ArgumentNullException.ThrowIfNull guard.
        // This class was promoted from internal (CodingAgent.AgentGateway) to public (CodingAgent.Pipeline)
        // as part of issue #2956, making it a cross-assembly API. A caller passing null for failureFallback
        // when status == Failed and failureReason is also null produces a null ErrorMessage with no diagnostic.
        // All current call sites pass string literals, so no regression today, but a ThrowIfNull guard on
        // failureFallback should be added as per the documented convention for public method parameters.
        // (Review finding: DotNetSpecialist [WARNING])
        var status = finalStep switch
        {
            PipelineStep.Completed => WorkItemStatus.Succeeded,
            PipelineStep.Cancelled => WorkItemStatus.Cancelled,
            // ConflictRestart is a clean auto-recovery termination, not a failure.
            // The pipeline re-queues the issue via FinalLabel = agent:next; no human action required.
            PipelineStep.ConflictRestart => WorkItemStatus.Succeeded,
            // PrMerged: PR was merged while the run was active — work is done, run ends Succeeded.
            PipelineStep.PrMerged => WorkItemStatus.Succeeded,
            // PrClosed: PR was closed without merge — run ends Cancelled (no label:error).
            PipelineStep.PrClosed => WorkItemStatus.Cancelled,
            _ => WorkItemStatus.Failed
        };

        var errorMsg = status == WorkItemStatus.Failed
            ? failureReason ?? failureFallback
            : null;

        var failureEnum = status == WorkItemStatus.Failed
            ? failureCategory ?? FailureReason.AgentError
            : (FailureReason?)null;

        return (status, errorMsg, failureEnum);
    }

    /// <summary>
    /// Determines whether <paramref name="label"/> may be used as the final agent label for a
    /// terminal run.
    /// </summary>
    /// <remarks>
    /// The allow-list is <see cref="AgentLabels.SwapTargets"/>, not <see cref="AgentLabels.All"/>.
    /// <c>agent:generated</c> is a provenance/kind label that is orthogonal to pipeline status.
    /// Applying it as a status label would strip every real status label while adding the
    /// provenance label, leaving the issue with no status. Only this helper should decide whether
    /// an agent-supplied FinalLabel may be honoured.
    /// <para>
    /// <see cref="AgentLabels.DispatchGatedLabels"/> (<c>agent:epic-approved</c>, <c>agent:rework</c>) are refused in any
    /// casing: they record a person's decision, and a completion payload comes from the agent, so every
    /// completion path falls back to the outcome label instead, as <c>RequestLabelChange</c> refuses them.
    /// </para>
    /// </remarks>
    /// <param name="label">The candidate label from an agent or pipeline completion payload.</param>
    /// <returns><c>true</c> when the label is a swap-target agent label that needs no person; otherwise <c>false</c>.</returns>
    public static bool IsApplicableFinalLabel(string? label) =>
        label is not null
        && AgentLabels.SwapTargets.Contains(label)
        && !AgentLabels.DispatchGatedLabels.Contains(label);

    /// <summary>
    /// Resolves the agent label for a terminal run outcome.
    /// </summary>
    /// <remarks>
    /// Returns <paramref name="finalLabel"/> when <see cref="IsApplicableFinalLabel"/> accepts it
    /// (it is a member of <see cref="AgentLabels.SwapTargets"/>); otherwise falls back to the
    /// outcome-based mapping:
    /// <list type="bullet">
    ///   <item><see cref="WorkItemStatus.Succeeded"/> → <see cref="AgentLabels.Done"/></item>
    ///   <item><see cref="WorkItemStatus.Failed"/> → <see cref="AgentLabels.Error"/></item>
    ///   <item><see cref="WorkItemStatus.Cancelled"/> → <see cref="AgentLabels.Cancelled"/></item>
    /// </list>
    /// Returns <c>null</c> for any other status value.
    /// <para>
    /// This centralises the "honour FinalLabel iff it is a swap-target agent label, else map the
    /// terminal outcome to Done/Error/Cancelled" pattern that was previously duplicated across
    /// <c>RunLifecycleManager.FailRunCoreAsync</c>, <c>RunLifecycleManager.CompleteRunAsync</c>,
    /// and <c>AgentJobLifecycleService.SwapLabelAndPostCommentAsync</c> (issue #3261).
    /// </para>
    /// <para>
    /// <see cref="AgentLabels.SwapTargets"/> is used rather than <see cref="AgentLabels.All"/>
    /// because <c>agent:generated</c> is a provenance/kind label: it is orthogonal to pipeline
    /// status and must never be written as an issue's status label (issue #4542).
    /// </para>
    /// </remarks>
    /// <param name="terminalStatus">The terminal <see cref="WorkItemStatus"/> for the run.</param>
    /// <param name="finalLabel">
    /// An optional label override set by the agent or pipeline (e.g. <c>agent:state:needs-refinement</c>).
    /// Honoured only when <see cref="IsApplicableFinalLabel"/> accepts it (it is a member of
    /// <see cref="AgentLabels.SwapTargets"/> and not of <see cref="AgentLabels.DispatchGatedLabels"/>);
    /// <c>agent:generated</c>, <c>agent:epic-approved</c> and <c>agent:rework</c> are rejected.
    /// </param>
    /// <returns>The resolved agent label string, or <c>null</c> when <paramref name="terminalStatus"/> is unrecognised.</returns>
    public static string? ResolveAgentLabel(WorkItemStatus terminalStatus, string? finalLabel)
    {
        if (IsApplicableFinalLabel(finalLabel))
            return finalLabel;

        return terminalStatus switch
        {
            WorkItemStatus.Succeeded => AgentLabels.Done,
            WorkItemStatus.Failed => AgentLabels.Error,
            WorkItemStatus.Cancelled => AgentLabels.Cancelled,
            _ => null
        };
    }
}
