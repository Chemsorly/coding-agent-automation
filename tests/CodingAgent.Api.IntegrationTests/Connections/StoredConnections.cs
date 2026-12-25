using System.Security.Cryptography;
using System.Text;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Real connections for tests that save templates (spec 062): a template may only name connections that exist and fit
/// their field.
/// </summary>
internal static class StoredConnections
{
    /// <summary>The same GUID for the same name, because connection IDs are GUIDs in the database. A GUID stays as it is.</summary>
    public static string IdOf(string name) =>
        Guid.TryParse(name, out _) ? name : new Guid(MD5.HashData(Encoding.UTF8.GetBytes(name))).ToString();

    /// <summary>Stores a global connection for each binding of <paramref name="template"/> that has none yet.</summary>
    public static async Task StoreForAsync(IServiceProvider services, PipelineJobTemplate template)
    {
        await StoreAsync(services, template.RepoProviderId, ProviderKind.Repository);
        await StoreAsync(services, template.IssueProviderId, ProviderKind.Issue);
        await StoreAsync(services, template.BrainProviderId, ProviderKind.Repository, RepositoryRole.Brain);
        await StoreAsync(services, template.PipelineProviderId, ProviderKind.Pipeline);
    }

    private static async Task StoreAsync(IServiceProvider services, string? id, ProviderKind kind, RepositoryRole role = RepositoryRole.Work)
    {
        var store = services.GetRequiredService<IProviderConfigStore>();
        if (string.IsNullOrEmpty(id) || await store.GetProviderConfigByIdAsync(id, kind, CancellationToken.None) is not null)
            return;
        await store.SaveProviderConfigAsync(new ProviderConfig
        {
            Id = id, Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = $"{kind} {id}", RepositoryRole = role
        }, CancellationToken.None);
    }
}
