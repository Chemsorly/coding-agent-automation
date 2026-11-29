using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Spec 058 DD7: lists the models of the agent tool a model-fetch pod runs (Kiro through <c>kiro-cli</c>, Claude Code
/// through its <c>initialize</c> handshake, OpenCode from its config).
/// </summary>
public interface IAgentModelLister
{
    /// <summary>The tool's models. Throws <see cref="AgentModelListException"/> with a reportable message on failure.</summary>
    Task<IReadOnlyList<AgentModelInfo>> ListModelsAsync(CancellationToken ct);
}

/// <summary>
/// Spec 058 DD7: a model listing failed; <see cref="Exception.Message"/> is what the update reports. It never contains
/// a credential or the tool's configuration.
/// </summary>
public sealed class AgentModelListException(string message) : Exception(message);
