using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// The single terminal sequence every pipeline path uses to end a run:
/// set the failure fields → mark completed → swap the label → emit the output line → transition →
/// record the run in history. Formerly the private <c>AgentPhaseExecutor.FailPhaseAsync</c>, plus four
/// copies in the step and quality-gate paths; they all go through here now.
/// </summary>
internal static class RunFailure
{
    /// <summary>
    /// Ends the run described by <paramref name="request"/>. Always returns <c>false</c> so a phase can
    /// write <c>return await RunFailure.FailAsync(request);</c> when the pipeline must stop.
    /// </summary>
    /// <remarks>
    /// There is deliberately no catch around <see cref="IPipelineCallbacks.AddRunToHistoryAsync"/>: a
    /// history-write exception propagates to the caller, as it did in every copy this replaces.
    /// </remarks>
    internal static async Task<bool> FailAsync(FailPhaseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var run = request.Run;
        var swap = request.Swap;

        run.FailureReason = request.Reason;
        if (request.FailureCategory is { } failureCategory)
            run.FailureCategory = failureCategory;
        if (swap is not null)
            run.FinalLabel = swap.Label;
        run.MarkCompleted();
        if (swap is not null)
            await swap.SwapAsync(request.Ct);
        if (request.OutputLine is { } outputLine)
            request.Callbacks.EmitOutputLine(outputLine);
        request.Callbacks.TransitionTo(request.Step);
        await request.Callbacks.AddRunToHistoryAsync(run);
        return false;
    }
}
