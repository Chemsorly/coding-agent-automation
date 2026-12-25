using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// The two writes of connections that <see cref="IProviderConfigStore"/> does not have (spec 062): several rows in one save,
/// and a change of the owner. Callers hold the connection lock and have checked the rules.
/// </summary>
public interface IConnectionStore
{
    /// <summary>
    /// Adds new connections, each with its own owner, and <paramref name="template"/> with them when given, all or nothing.
    /// </summary>
    Task AddAsync(
        IReadOnlyList<ProviderConfig> connections, PipelineJobTemplate? template, string? templateProjectId, CancellationToken ct);

    /// <summary>Gives the connections to a project, or makes them global with null, all or nothing. Changes nothing else.</summary>
    Task SetOwnerAsync(IReadOnlyCollection<string> connectionIds, string? projectId, CancellationToken ct);
}
