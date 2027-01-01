using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Stores;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CodingAgent.Infrastructure.UnitTests.Persistence;

/// <summary>
/// Cross-instance tests for <see cref="PostgresConfigurationStore"/>: two stores on one database stand for two
/// API replicas, and each load must return what the other one wrote (issue #3549).
/// Uses InMemory EF Core.
/// </summary>
public sealed class ConfigurationStoreCrossInstanceTests : IDisposable
{
    private readonly DbContextOptions<PipelineDbContext> _dbOptions;

    public ConfigurationStoreCrossInstanceTests()
    {
        var dbName = $"CrossInstanceTests-{Guid.NewGuid()}";
        _dbOptions = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        using var ctx = new CrossInstanceTestPipelineDbContext(_dbOptions);
        ctx.Database.EnsureCreated();
    }

    public void Dispose()
    {
        using var db = new CrossInstanceTestPipelineDbContext(_dbOptions);
        db.Database.EnsureDeleted();
        GC.SuppressFinalize(this);
    }

    private PostgresConfigurationStore CreateStore() =>
        new PostgresConfigurationStore(new CrossInstanceTestDbContextFactory(_dbOptions));

    [Fact]
    public async Task NoCache_TwoStores_Save_PropagatesAcrossInstances()
    {
        // Arrange: two stores sharing the same DB
        var storeA = CreateStore();
        var storeB = CreateStore();

        var initial = new PipelineConfiguration { MaxRetries = 1, WorkspaceBaseDirectory = "/initial" };
        await storeA.SavePipelineConfigAsync(initial, CancellationToken.None);

        // B loads before A writes again, so a value that B kept would show up below
        var warmRead = await storeB.LoadPipelineConfigAsync(CancellationToken.None);
        warmRead.WorkspaceBaseDirectory.Should().Be("/initial");

        // Act: A writes a new value
        var updated = new PipelineConfiguration { MaxRetries = 99, WorkspaceBaseDirectory = "/after-save" };
        await storeA.SavePipelineConfigAsync(updated, CancellationToken.None);

        // B must see the new value
        var secondRead = await storeB.LoadPipelineConfigAsync(CancellationToken.None);

        // Assert
        secondRead.WorkspaceBaseDirectory.Should().Be("/after-save",
            "with caching disabled, B must always read from DB and never return a value pre-dating A's write");
        secondRead.MaxRetries.Should().Be(99);
    }

    [Fact]
    public async Task NoCache_TwoStores_Update_PropagatesAcrossInstances()
    {
        // Arrange: two stores sharing the same DB
        var storeA = CreateStore();
        var storeB = CreateStore();

        var initial = new PipelineConfiguration { MaxRetries = 2, WorkspaceBaseDirectory = "/before-update" };
        await storeA.SavePipelineConfigAsync(initial, CancellationToken.None);

        // B loads before A's update, so a value that B kept would show up below
        var warmRead = await storeB.LoadPipelineConfigAsync(CancellationToken.None);
        warmRead.WorkspaceBaseDirectory.Should().Be("/before-update");

        // Act: A applies an atomic update
        await storeA.UpdatePipelineConfigAsync(
            c => c with { MaxRetries = 77, WorkspaceBaseDirectory = "/after-update" },
            CancellationToken.None);

        // B must see the updated value
        var secondRead = await storeB.LoadPipelineConfigAsync(CancellationToken.None);

        // Assert
        secondRead.WorkspaceBaseDirectory.Should().Be("/after-update",
            "with caching disabled, B must always read from DB and never return a value pre-dating A's update");
        secondRead.MaxRetries.Should().Be(77);
    }
}

file sealed class CrossInstanceTestPipelineDbContext : PipelineDbContext
{
    public CrossInstanceTestPipelineDbContext(DbContextOptions<PipelineDbContext> options) : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        // Strip RowVersion and filtered indexes for InMemory compat
        foreach (var entityType in modelBuilder.Model.GetEntityTypes())
        {
            var rv = entityType.FindProperty("RowVersion");
            if (rv != null)
            {
                rv.IsConcurrencyToken = false;
                rv.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
            }
            foreach (var idx in entityType.GetIndexes().Where(i => i.GetFilter() != null).ToList())
                entityType.RemoveIndex(idx);
        }
    }
}

file sealed class CrossInstanceTestDbContextFactory : IDbContextFactory<PipelineDbContext>
{
    private readonly DbContextOptions<PipelineDbContext> _options;
    public CrossInstanceTestDbContextFactory(DbContextOptions<PipelineDbContext> options) => _options = options;
    public PipelineDbContext CreateDbContext() => new CrossInstanceTestPipelineDbContext(_options);
    public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
        Task.FromResult(CreateDbContext());
}
