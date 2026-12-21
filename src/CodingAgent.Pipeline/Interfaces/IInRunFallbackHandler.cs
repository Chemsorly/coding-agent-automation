using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Spec 061 DD12: an agent switched a running item to its same-image fallback after a refused call (hub event
/// <see cref="PipelineRunEventKind.CredentialFallback"/>). The run goes on.
/// </summary>
public interface IInRunFallbackHandler
{
    /// <summary>
    /// Pauses the credential that refused the call, moves work item <paramref name="workItemId"/> and its route to the
    /// fallback, and updates the run — only for the agent that runs it (<paramref name="reporter"/>, its agent id)
    /// while it is Dispatched or Running, and only once. Returns false when nothing changed.
    /// </summary>
    Task<bool> SwitchAsync(Guid workItemId, string reporter, CredentialFallbackReport report, CancellationToken ct);
}
