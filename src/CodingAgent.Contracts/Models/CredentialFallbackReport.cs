using MessagePack;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Spec 061 DD12: the agent's report that a call was refused (used-up quota or rejected login) and the run switched to
/// its same-image fallback. It names no credential: the API derives both from the work item's payload.
/// </summary>
/// <param name="Failure">The refused call's failure, with the model of that call.</param>
/// <param name="Step">The run phase of the refused call (normalized by the API).</param>
/// <param name="At">When the agent switched.</param>
[MessagePackObject]
public sealed record CredentialFallbackReport(
    [property: Key(0)] AgentProviderFailure Failure,
    [property: Key(1)] string Step,
    [property: Key(2)] DateTimeOffset At);
