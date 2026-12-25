using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence.Stores;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.IntegrationTests.Persistence;

/// <summary>
/// Spec 062: the owner project of a connection on a real PostgreSQL, where a save is one transaction and the column has
/// its own type.
/// </summary>
[Trait("Category", "Integration")]
public sealed class ConnectionOwnerPostgresTests(WorkItemPostgresFixture fixture) : IClassFixture<WorkItemPostgresFixture>
{
    private PostgresConfigurationStore Store() => new(fixture.CreateReplica().Factory, TimeSpan.Zero);

    private static ProviderConfig Connection(Guid id, Guid? owner, string name = "Shop", ProviderKind kind = ProviderKind.Repository) => new()
    {
        Id = id.ToString(), Kind = kind, ProviderType = ProviderTypes.GitHub, DisplayName = name, OwnerProjectId = owner?.ToString()
    };

    /// <summary>The save of an API replica of the previous release: it writes the row without knowing the column.</summary>
    [Fact]
    public async Task ASaveByCodeThatDoesNotKnowTheOwner_KeepsIt()
    {
        if (fixture.IsDockerUnavailable) return;
        fixture.InitializationException.Should().BeNull("the container must start and all migrations must apply");
        var (id, owner) = (Guid.NewGuid(), Guid.NewGuid());
        await Store().SaveProviderConfigAsync(Connection(id, owner), CancellationToken.None);

        await using (var db = fixture.CreateDbContext())
        {
            await db.Database.ExecuteSqlAsync(
                $"""UPDATE "ProviderConfigs" SET "DisplayName" = 'Renamed', "Configuration" = jsonb_set("Configuration", ARRAY['displayName'], '"Renamed"') WHERE "Id" = {id}""");
        }

        var stored = await Store().GetProviderConfigByIdAsync(id.ToString(), ProviderKind.Repository, CancellationToken.None);
        stored!.DisplayName.Should().Be("Renamed");
        stored.OwnerProjectId.Should().Be(owner.ToString());
    }

    [Fact]
    public async Task ANewConnectionWithTheIdOfAStoredOneOfAnotherKind_IsRefused()
    {
        if (fixture.IsDockerUnavailable) return;
        var id = Guid.NewGuid();
        await Store().SaveProviderConfigAsync(Connection(id, null, "Global brain"), CancellationToken.None);

        var save = () => Store().SaveProviderConfigAsync(Connection(id, Guid.NewGuid(), "Mine", ProviderKind.Issue), CancellationToken.None);

        await save.Should().ThrowAsync<ArgumentException>();
        var stored = await Store().GetProviderConfigByIdAsync(id.ToString(), ProviderKind.Repository, CancellationToken.None);
        stored!.DisplayName.Should().Be("Global brain");
        stored.OwnerProjectId.Should().BeNull();
    }

    [Fact]
    public async Task TheOwner_IsInTheColumn_AndNotInTheJson()
    {
        if (fixture.IsDockerUnavailable) return;
        var (id, owner) = (Guid.NewGuid(), Guid.NewGuid());
        await Store().SaveProviderConfigAsync(Connection(id, owner), CancellationToken.None);

        await using var db = fixture.CreateDbContext();
        var row = await db.ProviderConfigs.AsNoTracking().SingleAsync(c => c.Id == id);
        row.ProjectId.Should().Be(owner);
        row.Configuration.Should().NotContainEquivalentOf("ownerProjectId");
    }
}
