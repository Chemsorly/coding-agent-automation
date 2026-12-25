using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>Spec 062 1.5: a backup restores the owner of each connection, so a team's own brain does not become everybody's.</summary>
[Collection(ConnectionsCollection.Name)]
public sealed class ConnectionExportTests(ConnectionsApiFactory api)
{
    private async Task<JsonObject> ExportAsync() =>
        JsonNode.Parse(await api.Admin.GetStringAsync("/api/ui/settings/export"))!.AsObject();

    private async Task ImportAsync(JsonObject bundle)
    {
        using var form = new MultipartFormDataContent { { new ByteArrayContent(Encoding.UTF8.GetBytes(bundle.ToJsonString())), "file", "config.json" } };
        (await api.Admin.PostAsync("/api/ui/settings/import", form)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    private static JsonObject Exported(JsonObject bundle, string id) =>
        bundle["providerConfigs"]!.AsArray().Single(c => (string?)c!["id"] == id)!.AsObject();

    [Fact]
    public async Task AnExportAndImport_KeepsTheOwners()
    {
        var project = await api.ProjectAsync();
        var (owned, global) = (await api.ConnectionAsync(ProviderKind.Repository, project, RepositoryRole.Brain), await api.ConnectionAsync(ProviderKind.Issue));

        var bundle = await ExportAsync();
        await api.Store.DeleteProviderConfigAsync(owned.Id, ProviderKind.Repository, default);
        await ImportAsync(bundle);

        ((string?)Exported(bundle, owned.Id)["projectId"]).Should().Be(project);
        (await api.StoredAsync(owned.Id)).Should().BeEquivalentTo(owned);
        (await api.StoredAsync(global.Id))!.OwnerProjectId.Should().BeNull();
    }

    [Fact]
    public async Task ABundleWithoutOwners_ImportsAsBefore_AndItsConnectionsAreGlobal()
    {
        var project = await api.ProjectAsync();
        var connection = await api.ConnectionAsync(ProviderKind.Repository, project);
        var bundle = await ExportAsync();
        foreach (var exported in bundle["providerConfigs"]!.AsArray())
            exported!.AsObject().Remove("projectId");

        await ImportAsync(bundle);

        (await api.StoredAsync(connection.Id))!.OwnerProjectId.Should().BeNull();
    }
}
