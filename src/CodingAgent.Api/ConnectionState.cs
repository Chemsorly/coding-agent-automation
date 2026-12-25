using CodingAgent.Contracts.Auth;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api;

/// <summary>
/// What the rules about connections read (spec 062): every connection of the three kinds, every template and every
/// project. The API's store has no cache, so under the connection lock these rows cannot change before the save.
/// </summary>
internal sealed record ConnectionState(
    IReadOnlyDictionary<string, ProviderConfig> Connections,
    IReadOnlyList<PipelineJobTemplate> Templates,
    IReadOnlyList<PipelineProject> Projects)
{
    public static async Task<ConnectionState> LoadAsync(IConfigurationStore store, CancellationToken ct) => new(
        ConnectionUseRules.ById(
            await store.LoadProviderConfigsAsync(ProviderKind.Issue, ct),
            await store.LoadProviderConfigsAsync(ProviderKind.Repository, ct),
            await store.LoadProviderConfigsAsync(ProviderKind.Pipeline, ct)),
        await store.LoadAllTemplatesAsync(ct),
        await store.LoadProjectsAsync(ct));

    public PipelineProject? Project(string? id) => Projects.FirstOrDefault(p => ConnectionUseRules.SameProject(p.Id, id));

    /// <summary>
    /// The ID as the connection is stored, null for none. Jobs and the scope of a brain review compare IDs as text, so a
    /// template or project must not store another spelling of it.
    /// </summary>
    public string? StoredId(string? id) => string.IsNullOrEmpty(id) ? null : Connections.GetValueOrDefault(id)?.Id ?? id;

    /// <summary>These rows with <paramref name="connection"/> in place of the stored one with its ID.</summary>
    public ConnectionState With(ProviderConfig connection) =>
        this with { Connections = ConnectionUseRules.ById(Connections.Values, [connection]) };

    /// <summary>The project whose template it is; null for a template that is not stored.</summary>
    public PipelineProject? ProjectOf(string templateId) =>
        Projects.FirstOrDefault(p => p.TemplateIds.Contains(templateId, StringComparer.OrdinalIgnoreCase));

    /// <summary>
    /// The project names for a refusal text, only for a global admin. Without them the text does not say that a connection
    /// of another project exists.
    /// </summary>
    public IReadOnlyDictionary<string, string>? NamesFor(Ui.IUserAccess access) =>
        access.IsGlobalAdmin ? Projects.ToDictionary(p => ProjectIds.Normalize(p.Id)!, p => p.Name) : null;
}
