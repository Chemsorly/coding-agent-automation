using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Groups the parameters of <see cref="Services.RunFailure"/>'s terminal helper into a single
/// parameter object to satisfy S107.
/// </summary>
internal sealed record FailPhaseRequest(
    PipelineRun Run,
    string Reason,
    PipelineStep Step,
    IPipelineCallbacks Callbacks,
    CancellationToken Ct)
{
    /// <summary>
    /// The label to record as <see cref="PipelineRun.FinalLabel"/> and the per-caller swap that applies
    /// it. Null leaves FinalLabel untouched and swaps nothing: the provider-unavailable paths pass no
    /// swap because the API turns their category into ProviderUnavailable and re-queues the run.
    /// </summary>
    internal LabelSwap? Swap { get; init; }

    /// <summary>Typed failure category; left untouched when null.</summary>
    internal FailureReason? FailureCategory { get; init; }

    /// <summary>UI line emitted after the run is marked completed; nothing is emitted when null.</summary>
    internal string? OutputLine { get; init; }
}

/// <summary>
/// The label a failure path records and swaps to, paired with the channel that performs the swap so
/// the two cannot drift. The channels are not interchangeable: <see cref="IAgentIssueOperations.SwapLabelAsync"/>
/// always targets the issue, while <see cref="IPipelineCallbacks.SwapAgentLabel"/> also applies the
/// run's label target kind (the pull request for review runs).
/// </summary>
internal sealed record LabelSwap(string Label, Func<CancellationToken, Task> SwapAsync)
{
    /// <summary>Swaps the label through <see cref="IAgentIssueOperations"/> (always the issue).</summary>
    internal static LabelSwap ViaIssueOps(IAgentIssueOperations issueOps, IssueIdentifier issueIdentifier, string label) =>
        new(label, ct => issueOps.SwapLabelAsync(issueIdentifier, label, ct));

    /// <summary>Swaps the label through <see cref="IPipelineCallbacks"/> (applies the run's target kind).</summary>
    internal static LabelSwap ViaCallbacks(IPipelineCallbacks callbacks, IssueIdentifier issueIdentifier, string label) =>
        new(label, ct => callbacks.SwapAgentLabel(issueIdentifier, label, ct));
}
