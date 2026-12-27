using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR.Client;

namespace CodingAgent.Agent;

/// <summary>
/// Unified executor interface for all work item task types (implementation, review,
/// decomposition, consolidation). Eliminates task-type branching in <see cref="WorkItemAgentService"/>
/// by routing execution through a single interface regardless of <see cref="WorkItemTaskType"/>.
/// </summary>
public interface IWorkItemExecutor
{
    /// <summary>
    /// Executes the work item and returns a completion payload.
    /// Routing to the appropriate internal executor (pipeline or consolidation) is handled
    /// transparently by the implementation.
    /// </summary>
    /// <param name="assignment">The job assignment containing all task context.</param>
    /// <param name="connection">
    ///   Returns the agent's current hub connection. Call it for each hub call instead of keeping the result: the
    ///   agent replaces the connection when it cannot re-register on it.
    /// </param>
    /// <param name="outputBatcher">Output batcher for streaming lines to orchestrator.</param>
    /// <param name="onStepChanged">Callback invoked when the pipeline step changes.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>Completion payload with final step, timing, and result metadata.</returns>
    Task<JobCompletionPayload> ExecuteAsync(
        JobAssignmentMessage assignment,
        Func<HubConnection> connection,
        OutputBatcher outputBatcher,
        Action<PipelineStep?>? onStepChanged,
        CancellationToken ct);
}
