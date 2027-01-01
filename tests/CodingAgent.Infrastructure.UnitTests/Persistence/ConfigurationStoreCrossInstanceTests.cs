using AwesomeAssertions;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Stores;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace CodingAgent.Infrastructure.UnitTests.Persistence;

/// <summary>
/// Two <see cref="PostgresConfigurationStore"/> instances over one database, as with two API replicas:
/// each load must return what the other instance wrote. Uses InMemory EF Core.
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
        using var ctx = new CrossInstancePipelineDbContext(_dbOptions);
        ctx.Database.EnsureCreated();
    }

    public void Dispose()
    {
        using var db = new CrossInstancePipelineDbContext(_dbOptions);
        db.Database.EnsureDeleted();
        GC.SuppressFinalize(this);
    }

    private PostgresConfigurationStore CreateStore() =>
        new PostgresConfigurationStore(new CrossInstanceDbContextFactory(_dbOptions));

    // ── Two stores: cross-instance propagation ────────────────────────────
    // These tests guard against the bug from issue #3549: a store instance must not return a value
    // it loaded before another instance wrote to the DB.

    // TODO: These tests use EF in-memory (single in-process DB) and cannot prove the regression
    // for out-of-process replicas sharing a real Postgres instance. They validate that a store
    // keeps no loaded value, but they cannot simulate actual network-level read isolation between
    // processes. Consider adding an integration test using a real Postgres container to cover the
    // true multi-replica scenario.

    [Fact]
    public async Task NoCache_TwoStores_Save_PropagatesAcrossInstances()
    {
        // Arrange: two stores sharing the same DB (as with two API replicas)
        var storeA = CreateStore();
        var storeB = CreateStore();

        var initial = new PipelineConfiguration { MaxRetries = 1, WorkspaceBaseDirectory = "/initial" };
        await storeA.SavePipelineConfigAsync(initial, CancellationToken.None);

        // B reads before A writes again, so a value kept in B would show up below
        // TODO: This is a setup assertion (confirming the warm-up read succeeded), not a behavior
        // assertion. If SavePipelineConfigAsync on storeA silently wrote nothing, this assertion
        // would fail with a misleading message. Consider wrapping the initial save in a separate
        // setup step with its own explicit verification.
        var warmRead = await storeB.LoadPipelineConfigAsync(CancellationToken.None);
        warmRead.WorkspaceBaseDirectory.Should().Be("/initial");

        // Act: A writes a new value
        var updated = new PipelineConfiguration { MaxRetries = 99, WorkspaceBaseDirectory = "/after-save" };
        await storeA.SavePipelineConfigAsync(updated, CancellationToken.None);

        // B must see the new value, not the one it read before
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

        // B reads before A updates, so a value kept in B would show up below
        // TODO: This is a setup assertion (confirming the warm-up read succeeded), not a behavior
        // assertion. See the equivalent comment in NoCache_TwoStores_Save_PropagatesAcrossInstances.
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

    // ── Two stores: the list loads ────────────────────────────────────────

    [Fact]
    public async Task TwoStores_ProviderConfigs_LoadReturnsOtherStoresEdit()
    {
        var id = Guid.NewGuid().ToString();

        await AssertLoadReturnsOtherStoresEditAsync(
            (store, name) => store.SaveProviderConfigAsync(
                new ProviderConfig { Id = id, Kind = ProviderKind.Issue, ProviderType = "GitHub", DisplayName = name },
                CancellationToken.None),
            async store => (await store.LoadProviderConfigsAsync(ProviderKind.Issue, CancellationToken.None))
                .Select(c => c.DisplayName));
    }

    [Fact]
    public async Task TwoStores_AgentProfiles_LoadReturnsOtherStoresEdit()
    {
        var id = Guid.NewGuid().ToString();

        await AssertLoadReturnsOtherStoresEditAsync(
            (store, name) => store.SaveAgentProfileAsync(
                new AgentProfile { Id = id, DisplayName = name }, CancellationToken.None),
            async store => (await store.LoadAgentProfilesAsync(CancellationToken.None))
                .Select(p => p.DisplayName));
    }

    [Fact]
    public async Task TwoStores_QualityGateConfigs_LoadReturnsOtherStoresEdit()
    {
        var id = Guid.NewGuid().ToString();

        await AssertLoadReturnsOtherStoresEditAsync(
            (store, name) => store.SaveQualityGateConfigAsync(
                new QualityGateConfiguration { Id = id, DisplayName = name }, CancellationToken.None),
            async store => (await store.LoadQualityGateConfigsAsync(CancellationToken.None))
                .Select(c => c.DisplayName));
    }

    [Fact]
    public async Task TwoStores_ReviewerConfigs_LoadReturnsOtherStoresEdit()
    {
        var id = Guid.NewGuid().ToString();

        await AssertLoadReturnsOtherStoresEditAsync(
            (store, name) => store.SaveReviewerConfigAsync(
                new ReviewerConfiguration { Id = id, DisplayName = name, Agents = [] }, CancellationToken.None),
            async store => (await store.LoadReviewerConfigsAsync(CancellationToken.None))
                .Select(c => c.DisplayName));
    }

    [Fact]
    public async Task TwoStores_Projects_LoadReturnsOtherStoresEdit()
    {
        var id = Guid.NewGuid().ToString();

        await AssertLoadReturnsOtherStoresEditAsync(
            (store, name) => store.SaveProjectAsync(
                new PipelineProject { Id = id, Name = name }, CancellationToken.None),
            async store => (await store.LoadProjectsAsync(CancellationToken.None))
                .Select(p => p.Name));
    }

    [Fact]
    public async Task TwoStores_AllTemplates_LoadReturnsOtherStoresEdit()
    {
        var projectId = Guid.NewGuid().ToString();
        var templateId = Guid.NewGuid().ToString();
        await CreateStore().SaveProjectAsync(
            new PipelineProject { Id = projectId, Name = "Project" }, CancellationToken.None);

        await AssertLoadReturnsOtherStoresEditAsync(
            (store, name) => store.SaveTemplateAsync(
                projectId,
                new PipelineJobTemplate { Id = templateId, Name = name, IssueProviderId = "issue-1", RepoProviderId = "repo-1" },
                CancellationToken.None),
            async store => (await store.LoadAllTemplatesAsync(CancellationToken.None))
                .Select(t => t.Name));
    }

    /// <summary>
    /// Store A saves, store B loads, store A edits the same row: B's next load must return the edit.
    /// </summary>
    private async Task AssertLoadReturnsOtherStoresEditAsync(
        Func<PostgresConfigurationStore, string, Task> save,
        Func<PostgresConfigurationStore, Task<IEnumerable<string>>> loadNames)
    {
        var storeA = CreateStore();
        var storeB = CreateStore();

        await save(storeA, "before");
        (await loadNames(storeB)).Should().Equal("before");

        await save(storeA, "after");
        (await loadNames(storeB)).Should().Equal("after");
    }
}

file sealed class CrossInstancePipelineDbContext : PipelineDbContext
{
    public CrossInstancePipelineDbContext(DbContextOptions<PipelineDbContext> options) : base(options) { }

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

file sealed class CrossInstanceDbContextFactory : IDbContextFactory<PipelineDbContext>
{
    private readonly DbContextOptions<PipelineDbContext> _options;
    public CrossInstanceDbContextFactory(DbContextOptions<PipelineDbContext> options) => _options = options;
    public PipelineDbContext CreateDbContext() => new CrossInstancePipelineDbContext(_options);
    public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default) =>
        Task.FromResult(CreateDbContext());
}
