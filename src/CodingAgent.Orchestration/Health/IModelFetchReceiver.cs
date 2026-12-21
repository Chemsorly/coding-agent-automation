using CodingAgent.Pipeline.Models;

namespace CodingAgent.Orchestration.Health;

/// <summary>
/// Abstraction over the "wait for a specific fetch-job agent and request models" path.
/// Extracted to allow <c>ModelFetchJobService</c> to be unit-tested without a live
/// SignalR hub or real agent registry.
/// </summary>
public interface IModelFetchReceiver
{
    /// <summary>
    /// Waits for an agent whose ID starts with <paramref name="agentIdPrefix"/> to appear
    /// in the registry, sends it a <c>RequestFetchModels</c> for <paramref name="tool"/>, and returns the result.
    /// </summary>
    Task<ModelFetchReceiveResult> WaitAndFetchAsync(
        string agentIdPrefix,
        string tool,
        int timeoutSeconds,
        int pollIntervalMs,
        CancellationToken ct);

    /// <summary>Same as the other overload; the request names the Claude auth mode of the list (spec 061).</summary>
    Task<ModelFetchReceiveResult> WaitAndFetchAsync(
        string agentIdPrefix,
        string tool,
        string? authMode,
        int timeoutSeconds,
        int pollIntervalMs,
        CancellationToken ct);
}

/// <summary>Spec 058 DD6: the outcome of <see cref="IModelFetchReceiver.WaitAndFetchAsync(string, string, int, int, CancellationToken)"/>.</summary>
/// <param name="Models">The reported models; empty on failure.</param>
/// <param name="Error">The reason of a failure; null on success.</param>
/// <param name="Failure">What failed, so callers never match error texts.</param>
public sealed record ModelFetchReceiveResult(IReadOnlyList<AgentModelInfo> Models, string? Error, ModelFetchFailure Failure)
{
    /// <summary>A successful fetch.</summary>
    public static ModelFetchReceiveResult Success(IReadOnlyList<AgentModelInfo> models) => new(models, null, ModelFetchFailure.None);

    /// <summary>A failed fetch.</summary>
    public static ModelFetchReceiveResult Failed(ModelFetchFailure failure, string error) => new([], error, failure);
}

/// <summary>Spec 058 DD6, review-1 S2: why a model fetch failed.</summary>
public enum ModelFetchFailure
{
    /// <summary>No failure.</summary>
    None,

    /// <summary>The fetch agent did not appear in the registry in time.</summary>
    NotConnected,

    /// <summary>The request was sent, but no response arrived in time.</summary>
    NoAnswer,

    /// <summary>The agent answered with an error.</summary>
    ToolError,

    /// <summary>The caller's token was cancelled.</summary>
    Cancelled,
}
