using AwesomeAssertions;
using CodingAgent.Api.Client;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Stores;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Services;
using CodingAgent.Api.Client.Stores;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace CodingAgent.Infrastructure.UnitTests.Persistence;

/// <summary>
/// Contract tests for <see cref="IConfigurationStore"/> implementations.
/// Postgres-backed store must satisfy these behavioral contracts.
/// 
/// Derived classes provide a concrete store instance via <see cref="CreateStore"/>.
/// </summary>
public abstract class ConfigurationStoreContractTests : IDisposable
{
    /// <summary>Create a fresh store instance for isolation between tests.</summary>
    protected abstract IConfigurationStore CreateStore();

    /// <summary>Stores a provider config the way the implementation receives one; the API-backed store only reads.</summary>
    protected virtual Task SeedProviderConfigAsync(IConfigurationStore store, ProviderConfig config, CancellationToken ct) =>
        store.SaveProviderConfigAsync(config, ct);

    /// <summary>Cleanup resources after each test.</summary>
    public virtual void Dispose()
    {
        GC.SuppressFinalize(this);
    }

    // ── Pipeline Configuration ──────────────────────────────────────────

    [Fact]
    public virtual async Task PipelineConfig_EmptyStore_ReturnsDefaults()
    {
        var store = CreateStore();

        var config = await store.LoadPipelineConfigAsync(CancellationToken.None);

        config.Should().NotBeNull();
        config.MaxRetries.Should().Be(3);
        config.AgentTimeout.Should().Be(TimeSpan.FromMinutes(30));
    }

    [Fact]
    public virtual async Task PipelineConfig_SaveThenLoad_RoundTrips()
    {
        var store = CreateStore();
        var original = new PipelineConfiguration
        {
            MaxRetries = 7,
            AgentTimeout = TimeSpan.FromMinutes(60),
            WorkspaceBaseDirectory = "/contract-test/workspaces",
            BlacklistedPaths = new[] { ".agent", ".custom" }
        };

        await store.SavePipelineConfigAsync(original, CancellationToken.None);
        var loaded = await store.LoadPipelineConfigAsync(CancellationToken.None);

        loaded.MaxRetries.Should().Be(7);
        loaded.AgentTimeout.Should().Be(TimeSpan.FromMinutes(60));
        loaded.WorkspaceBaseDirectory.Should().Be("/contract-test/workspaces");
        loaded.BlacklistedPaths.Should().BeEquivalentTo(new[] { ".agent", ".custom" });
    }

    [Fact]
    public virtual async Task PipelineConfig_SaveOverwrites_PreviousValue()
    {
        var store = CreateStore();

        await store.SavePipelineConfigAsync(
            new PipelineConfiguration { MaxRetries = 5, WorkspaceBaseDirectory = "/first" },
            CancellationToken.None);

        await store.SavePipelineConfigAsync(
            new PipelineConfiguration { MaxRetries = 10, WorkspaceBaseDirectory = "/second" },
            CancellationToken.None);

        var loaded = await store.LoadPipelineConfigAsync(CancellationToken.None);
        loaded.MaxRetries.Should().Be(10);
        loaded.WorkspaceBaseDirectory.Should().Be("/second");
    }

    [Fact]
    public virtual async Task PipelineConfig_Update_AppliesTransform()
    {
        var store = CreateStore();
        await store.SavePipelineConfigAsync(
            new PipelineConfiguration { MaxRetries = 3, WorkspaceBaseDirectory = "/test" },
            CancellationToken.None);

        await store.UpdatePipelineConfigAsync(
            c => c with { MaxRetries = c.MaxRetries + 2 },
            CancellationToken.None);

        var loaded = await store.LoadPipelineConfigAsync(CancellationToken.None);
        loaded.MaxRetries.Should().Be(5);
    }

    // ── Provider Configurations ─────────────────────────────────────────

    [Fact]
    public async Task ProviderConfig_SaveThenLoadByKind_Returns()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        var config = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Contract Test Repo",
            Settings = new Dictionary<string, string> { ["owner"] = "test-org" }
        };

        await SeedProviderConfigAsync(store, config, CancellationToken.None);
        var loaded = await store.LoadProviderConfigsAsync(ProviderKind.Repository, CancellationToken.None);

        loaded.Should().Contain(c => c.Id == id);
        var match = loaded.First(c => c.Id == id);
        match.ProviderType.Should().Be("GitHub");
        match.DisplayName.Should().Be("Contract Test Repo");
        match.Settings["owner"].Should().Be("test-org");
    }

    [Fact]
    public async Task ProviderConfig_GetById_ReturnsCorrect()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        var config = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string> { ["model"] = "claude-sonnet" }
        };

        await SeedProviderConfigAsync(store, config, CancellationToken.None);
        var loaded = await store.GetProviderConfigByIdAsync(id, ProviderKind.Agent, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Id.Should().Be(id);
        loaded.ProviderType.Should().Be("KiroCli");
    }

    [Fact]
    public async Task ProviderConfig_GetById_NonExistent_ReturnsNull()
    {
        var store = CreateStore();

        var loaded = await store.GetProviderConfigByIdAsync(Guid.NewGuid().ToString(), ProviderKind.Repository, CancellationToken.None);

        loaded.Should().BeNull();
    }

    [Fact]
    public virtual async Task ProviderConfig_Delete_RemovesFromStore()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        var config = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "To Delete",
            Settings = new Dictionary<string, string>()
        };

        await SeedProviderConfigAsync(store, config, CancellationToken.None);
        await store.DeleteProviderConfigAsync(id, ProviderKind.Repository, CancellationToken.None);

        var loaded = await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None);
        loaded.Should().BeNull();
    }

    [Fact]
    public async Task ProviderConfig_LoadByKind_OnlyReturnsThatKind()
    {
        var store = CreateStore();
        var repoId = Guid.NewGuid().ToString();
        var agentId = Guid.NewGuid().ToString();

        await SeedProviderConfigAsync(store, new ProviderConfig
        {
            Id = repoId,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo",
            Settings = new Dictionary<string, string>()
        }, CancellationToken.None);

        await SeedProviderConfigAsync(store, new ProviderConfig
        {
            Id = agentId,
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        }, CancellationToken.None);

        var repos = await store.LoadProviderConfigsAsync(ProviderKind.Repository, CancellationToken.None);
        var agents = await store.LoadProviderConfigsAsync(ProviderKind.Agent, CancellationToken.None);

        repos.Should().Contain(c => c.Id == repoId);
        repos.Should().NotContain(c => c.Id == agentId);
        agents.Should().Contain(c => c.Id == agentId);
        agents.Should().NotContain(c => c.Id == repoId);
    }

    [Fact]
    public async Task ProviderConfig_Save_UpdatesExisting()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        var original = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Original Name",
            Settings = new Dictionary<string, string> { ["owner"] = "org1" }
        };

        await SeedProviderConfigAsync(store, original, CancellationToken.None);

        var updated = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Updated Name",
            Settings = new Dictionary<string, string> { ["owner"] = "org2" }
        };
        await SeedProviderConfigAsync(store, updated, CancellationToken.None);

        var loaded = await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None);
        loaded!.DisplayName.Should().Be("Updated Name");
        loaded.Settings["owner"].Should().Be("org2");
    }

    // ── Owner project of a connection (spec 062) ────────────────────────

    protected const string OwnerId = "0a620000-0000-4000-8000-000000000001";

    protected static ProviderConfig Connection(
        string id, string? owner = null, string name = "Shop repository", ProviderKind kind = ProviderKind.Repository) => new()
        {
            Id = id,
            Kind = kind,
            ProviderType = "GitHub",
            DisplayName = name,
            OwnerProjectId = owner,
            Settings = new Dictionary<string, string> { ["owner"] = "acme" }
        };

    [Fact]
    public virtual async Task ProviderConfig_New_IsStoredWithItsOwner()
    {
        var store = CreateStore();
        var (owned, global) = (Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        await store.SaveProviderConfigAsync(Connection(owned, OwnerId), CancellationToken.None);
        await store.SaveProviderConfigAsync(Connection(global), CancellationToken.None);

        (await store.GetProviderConfigByIdAsync(owned, ProviderKind.Repository, CancellationToken.None))!.OwnerProjectId.Should().Be(OwnerId);
        var loaded = await store.LoadProviderConfigsAsync(ProviderKind.Repository, CancellationToken.None);
        loaded.Single(c => c.Id == owned).OwnerProjectId.Should().Be(OwnerId);
        loaded.Single(c => c.Id == global).OwnerProjectId.Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0a620000-0000-4000-8000-000000000002")]
    public virtual async Task ProviderConfig_SaveOfAStoredOne_KeepsItsOwner(string? ownerInTheSave)
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        await store.SaveProviderConfigAsync(Connection(id, OwnerId), CancellationToken.None);

        await store.SaveProviderConfigAsync(Connection(id, ownerInTheSave, "Renamed"), CancellationToken.None);

        var loaded = await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None);
        loaded!.DisplayName.Should().Be("Renamed");
        loaded.OwnerProjectId.Should().Be(OwnerId);
    }

    [Fact]
    public virtual async Task ProviderConfig_SaveOfAGlobalOneWithAnOwner_StaysGlobal()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        await store.SaveProviderConfigAsync(Connection(id), CancellationToken.None);

        await store.SaveProviderConfigAsync(Connection(id, OwnerId), CancellationToken.None);

        (await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None))!.OwnerProjectId.Should().BeNull();
    }

    [Fact]
    public virtual async Task ProviderConfig_SaveWithAnotherKind_IsRefused_AndKeepsTheStoredOne()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        await store.SaveProviderConfigAsync(Connection(id), CancellationToken.None);

        var save = () => store.SaveProviderConfigAsync(Connection(id, kind: ProviderKind.Pipeline), CancellationToken.None);

        (await save.Should().ThrowAsync<ArgumentException>()).WithMessage("A connection keeps its kind.");
        (await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None)).Should().NotBeNull();
        (await store.GetProviderConfigByIdAsync(id, ProviderKind.Pipeline, CancellationToken.None)).Should().BeNull();
    }

    private const string TargetId = "0a620000-0000-4000-8000-000000000003";

    private static async Task<string?> OwnerOfAsync(IConfigurationStore store, ProviderConfig connection) =>
        (await store.GetProviderConfigByIdAsync(connection.Id, connection.Kind, CancellationToken.None))!.OwnerProjectId;

    /// <summary>A project with a template on its own repository, a global tracker and a brain of a third project.</summary>
    private async Task<(ProviderConfig Repo, ProviderConfig Issues, ProviderConfig Brain, ProviderConfig Unused, string TemplateId)> SeedProjectAsync(
        IConfigurationStore store)
    {
        await store.SaveProjectAsync(new PipelineProject { Id = OwnerId, Name = "Shop" }, CancellationToken.None);
        await store.SaveProjectAsync(new PipelineProject { Id = TargetId, Name = "Payments" }, CancellationToken.None);
        var repo = Connection(Guid.NewGuid().ToString(), OwnerId);
        var issues = Connection(Guid.NewGuid().ToString(), kind: ProviderKind.Issue);
        var brain = Connection(Guid.NewGuid().ToString(), "0a620000-0000-4000-8000-000000000009");
        var unused = Connection(Guid.NewGuid().ToString(), OwnerId);
        foreach (var connection in new[] { repo, issues, brain, unused })
            await store.SaveProviderConfigAsync(connection, CancellationToken.None);
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(),
            Name = "Api",
            RepoProviderId = repo.Id,
            IssueProviderId = issues.Id,
            BrainProviderId = brain.Id
        };
        await store.SaveTemplateAsync(OwnerId, template, CancellationToken.None);
        return (repo, issues, brain, unused, template.Id);
    }

    [Fact]
    public virtual async Task MoveTemplate_TakesTheConnectionsOfItsProjectAlong()
    {
        var store = CreateStore();
        var (repo, issues, brain, unused, templateId) = await SeedProjectAsync(store);

        // The request may name another source; the template's stored project counts.
        await store.MoveTemplateAsync(TargetId, TargetId, templateId, CancellationToken.None);

        (await store.LoadTemplatesForProjectAsync(TargetId, CancellationToken.None)).Should().ContainSingle(t => t.Id == templateId);
        (await OwnerOfAsync(store, repo)).Should().Be(TargetId);
        (await OwnerOfAsync(store, issues)).Should().BeNull("a global connection stays global");
        (await OwnerOfAsync(store, brain)).Should().Be(brain.OwnerProjectId, "it belongs to neither project");
        (await OwnerOfAsync(store, unused)).Should().Be(OwnerId, "the template does not use it");
    }

    [Fact]
    public virtual async Task DeleteProject_GivesItsConnectionsToTheDefaultProject()
    {
        var store = CreateStore();
        var (repo, issues, brain, unused, _) = await SeedProjectAsync(store);

        await store.DeleteProjectAsync(OwnerId, CancellationToken.None);

        (await OwnerOfAsync(store, repo)).Should().Be(WellKnownIds.DefaultProjectId);
        (await OwnerOfAsync(store, unused)).Should().Be(WellKnownIds.DefaultProjectId);
        (await OwnerOfAsync(store, issues)).Should().BeNull();
        (await OwnerOfAsync(store, brain)).Should().Be(brain.OwnerProjectId);
    }
}

// ── Postgres-backed implementation (InMemory EF) ────────────────────────────

/// <summary>
/// Runs the contract tests against <see cref="PostgresConfigurationStore"/> using InMemory EF Core.
/// </summary>
public class PostgresConfigurationStoreContractTests : ConfigurationStoreContractTests
{
    private readonly DbContextOptions<PipelineDbContext> _dbOptions;

    public PostgresConfigurationStoreContractTests()
    {
        var dbName = $"ContractTests-{Guid.NewGuid()}";
        _dbOptions = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(dbName)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        using var ctx = new ContractTestPipelineDbContext(_dbOptions);
        ctx.Database.EnsureCreated();
    }

    protected override IConfigurationStore CreateStore()
    {
        var factory = new ContractTestDbContextFactory(_dbOptions);
        return new PostgresConfigurationStore(factory);
    }

    public override void Dispose()
    {
        using var db = new ContractTestPipelineDbContext(_dbOptions);
        db.Database.EnsureDeleted();
        base.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>Helper: InMemory EF context for test isolation.</summary>
file class ContractTestPipelineDbContext : PipelineDbContext
{
    public ContractTestPipelineDbContext(DbContextOptions<PipelineDbContext> options) : base(options) { }
}

/// <summary>Helper: IDbContextFactory for InMemory provider.</summary>
file class ContractTestDbContextFactory : IDbContextFactory<PipelineDbContext>
{
    private readonly DbContextOptions<PipelineDbContext> _options;
    public ContractTestDbContextFactory(DbContextOptions<PipelineDbContext> options) => _options = options;
    public PipelineDbContext CreateDbContext() => new ContractTestPipelineDbContext(_options);
    public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
        => Task.FromResult(CreateDbContext());
}

// ── API-backed implementation ────────────────────────────────────────────────

/// <summary>
/// Runs the contract tests against <see cref="CodingAgent.Api.Client.Stores.ApiConfigurationStore"/>.
///
/// This is the implementation used by the monolith frontend — a hot-path singleton that sits in
/// front of every config read the dispatch loop makes. Each test gets a fresh in-memory mock
/// client so the TTL cache cannot bleed state across tests.
/// </summary>
public sealed class ApiConfigurationStoreContractTests : ConfigurationStoreContractTests
{
    private PipelineConfiguration _pipelineConfig = new();
    private readonly Dictionary<string, ProviderConfig> _providerConfigs = [];
    private Mock<IPipelineApiConfigClient> _client = default!;

    protected override IConfigurationStore CreateStore()
    {
        // Reset per-test state so the contract base's isolation assumption holds
        _pipelineConfig = new PipelineConfiguration();
        _providerConfigs.Clear();
        _client = BuildClient();
        return BuildStore(_client);
    }

    /// <summary>Spec 051: provider configs are written through /api/ui/settings; here they appear on the API side.</summary>
    protected override Task SeedProviderConfigAsync(IConfigurationStore store, ProviderConfig config, CancellationToken ct)
    {
        _providerConfigs[config.Id] = config;
        return Task.CompletedTask;
    }

    /// <summary>The API-backed store only reads: a delete is refused rather than sent with the API key.</summary>
    [Fact]
    public override async Task ProviderConfig_Delete_RemovesFromStore()
    {
        var store = CreateStore();
        var config = new ProviderConfig { Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Kept" };
        await SeedProviderConfigAsync(store, config, CancellationToken.None);

        var delete = () => store.DeleteProviderConfigAsync(config.Id, ProviderKind.Repository, CancellationToken.None);
        var save = () => store.SaveProviderConfigAsync(config, CancellationToken.None);

        await delete.Should().ThrowAsync<NotSupportedException>().WithMessage("*/api/ui/settings*");
        await save.Should().ThrowAsync<NotSupportedException>();
        (await store.GetProviderConfigByIdAsync(config.Id, ProviderKind.Repository, CancellationToken.None)).Should().NotBeNull();
    }

    [Fact]
    public override Task ProviderConfig_New_IsStoredWithItsOwner() => TheOwnerIsRead_AndSavesAreRefusedAsync();

    [Theory]
    [InlineData(null)]
    public override Task ProviderConfig_SaveOfAStoredOne_KeepsItsOwner(string? ownerInTheSave) =>
        TheOwnerIsRead_AndSavesAreRefusedAsync(ownerInTheSave);

    [Fact]
    public override Task ProviderConfig_SaveOfAGlobalOneWithAnOwner_StaysGlobal() => TheOwnerIsRead_AndSavesAreRefusedAsync();

    [Fact]
    public override Task ProviderConfig_SaveWithAnotherKind_IsRefused_AndKeepsTheStoredOne() => TheOwnerIsRead_AndSavesAreRefusedAsync();

    [Fact]
    public override Task MoveTemplate_TakesTheConnectionsOfItsProjectAlong() => ProjectWritesAreRefusedAsync();

    [Fact]
    public override Task DeleteProject_GivesItsConnectionsToTheDefaultProject() => ProjectWritesAreRefusedAsync();

    private async Task ProjectWritesAreRefusedAsync()
    {
        var store = CreateStore();

        await store.Invoking(s => s.MoveTemplateAsync(OwnerId, OwnerId, Guid.NewGuid().ToString(), CancellationToken.None))
            .Should().ThrowAsync<NotSupportedException>();
        await store.Invoking(s => s.DeleteProjectAsync(OwnerId, CancellationToken.None)).Should().ThrowAsync<NotSupportedException>();
    }

    private async Task TheOwnerIsRead_AndSavesAreRefusedAsync(string? ownerInTheSave = null)
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        await SeedProviderConfigAsync(store, Connection(id, OwnerId), CancellationToken.None);

        var save = () => store.SaveProviderConfigAsync(Connection(id, ownerInTheSave), CancellationToken.None);

        await save.Should().ThrowAsync<NotSupportedException>();
        (await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None))!.OwnerProjectId.Should().Be(OwnerId);
    }

    /// <summary>Spec 052 Req 14.10: the API-backed store does not write the pipeline configuration.</summary>
    [Fact]
    public override async Task PipelineConfig_SaveThenLoad_RoundTrips()
    {
        var store = CreateStore();
        var save = () => store.SavePipelineConfigAsync(new PipelineConfiguration { MaxRetries = 7 }, CancellationToken.None);

        await save.Should().ThrowAsync<NotSupportedException>().WithMessage("*/api/ui/settings*");
        (await store.LoadPipelineConfigAsync(CancellationToken.None)).MaxRetries.Should().Be(3, "nothing was written");
    }

    /// <summary>Covered by <see cref="PipelineConfig_SaveThenLoad_RoundTrips"/>: every save is refused.</summary>
    [Fact]
    public override async Task PipelineConfig_SaveOverwrites_PreviousValue() =>
        await PipelineConfig_SaveThenLoad_RoundTrips();

    [Fact]
    public override async Task PipelineConfig_Update_AppliesTransform()
    {
        var store = CreateStore();
        var update = () => store.UpdatePipelineConfigAsync(c => c with { MaxRetries = 7 }, CancellationToken.None);

        await update.Should().ThrowAsync<NotSupportedException>().WithMessage("*/api/ui/settings*");
    }

    // ── Mock client that simulates real in-memory persistence ────────────────

    private Mock<IPipelineApiConfigClient> BuildClient()
    {
        var mock = new Mock<IPipelineApiConfigClient>();

        // Pipeline config — read only
        mock.Setup(c => c.GetPipelineConfigAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _pipelineConfig);

        // Provider configs — store by composite key (id+kind)
        mock.Setup(c => c.GetProviderConfigsWithSecretsAsync(It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderKind kind, CancellationToken _) =>
                (IReadOnlyList<ProviderConfig>)_providerConfigs.Values.Where(p => p.Kind == kind).ToList());

        // Stubs for the other sub-interfaces the composite store wraps
        mock.Setup(c => c.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<QualityGateConfiguration>());
        mock.Setup(c => c.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<ReviewerConfiguration>());
        mock.Setup(c => c.GetProjectsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineProject>());
        mock.Setup(c => c.GetAllTemplatesAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineJobTemplate>());

        return mock;
    }

    private static CodingAgent.Api.Client.Stores.ApiConfigurationStore BuildStore(Mock<IPipelineApiConfigClient> client)
    {
        // CacheTtlSeconds = 0 disables the TTL cache so each call goes through to the mock,
        // letting the contract tests observe real-time state changes without delay.
        var pipeline = new CodingAgent.Api.Client.Stores.ApiPipelineConfigStore(client.Object) { CacheTtlSeconds = 0 };
        var providers = new CodingAgent.Api.Client.Stores.ApiProviderConfigStore(client.Object) { CacheTtlSeconds = 0 };
        var projects = new CodingAgent.Api.Client.Stores.ApiProjectStore(client.Object) { CacheTtlSeconds = 0 };
        return new CodingAgent.Api.Client.Stores.ApiConfigurationStore(client.Object, pipeline, providers, projects)
        { CacheTtlSeconds = 0 };
    }
}

// ── InMemoryConfigurationStore (TestUtilities) ───────────────────────────────

/// <summary>
/// Targeted behavioral tests for <see cref="InMemoryConfigurationStore"/>.
///
/// Unlike <c>ConfigurationStoreContractTests</c> (which checks production defaults),
/// this class tests behaviors relevant to how the in-memory store is used in unit tests:
/// save/load round-trips, kind filtering, and delete. The "empty defaults" contract
/// asserts a 2-minute test timeout rather than the 30-minute production default because
/// InMemoryConfigurationStore is a pre-seeded test double, not a clean-slate store.
/// </summary>
public sealed class InMemoryConfigurationStoreBehaviorTests
{
    private static CodingAgent.Web.TestUtilities.InMemoryConfigurationStore CreateStore()
        => new();

    [Fact]
    public async Task PipelineConfig_EmptyStore_ReturnsSeedDefaults()
    {
        var store = CreateStore();
        var config = await store.LoadPipelineConfigAsync(CancellationToken.None);

        config.Should().NotBeNull();
        config.MaxRetries.Should().Be(3);
        config.AgentTimeout.Should().Be(TimeSpan.FromMinutes(2),
            "InMemoryConfigurationStore is pre-seeded with a 2-minute test timeout (not the 30-min production default)");
    }

    [Fact]
    public async Task PipelineConfig_SaveThenLoad_RoundTrips()
    {
        var store = CreateStore();
        var original = new PipelineConfiguration
        {
            MaxRetries = 7,
            AgentTimeout = TimeSpan.FromMinutes(60),
            WorkspaceBaseDirectory = "/test/workspaces"
        };

        await store.SavePipelineConfigAsync(original, CancellationToken.None);
        var loaded = await store.LoadPipelineConfigAsync(CancellationToken.None);

        loaded.MaxRetries.Should().Be(7);
        loaded.AgentTimeout.Should().Be(TimeSpan.FromMinutes(60));
        loaded.WorkspaceBaseDirectory.Should().Be("/test/workspaces");
    }

    [Fact]
    public async Task ProviderConfig_SaveThenLoadByKind_Returns()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        var config = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string> { ["owner"] = "test-org" }
        };

        await store.SaveProviderConfigAsync(config, CancellationToken.None);
        var loaded = await store.LoadProviderConfigsAsync(ProviderKind.Repository, CancellationToken.None);

        loaded.Should().Contain(c => c.Id == id);
        var match = loaded.First(c => c.Id == id);
        match.Settings["owner"].Should().Be("test-org");
    }

    [Fact]
    public async Task ProviderConfig_Delete_RemovesFromStore()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();

        await store.SaveProviderConfigAsync(new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "ToDelete",
            Settings = new Dictionary<string, string>()
        }, CancellationToken.None);

        await store.DeleteProviderConfigAsync(id, ProviderKind.Repository, CancellationToken.None);
        var loaded = await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None);

        loaded.Should().BeNull();
    }

    [Fact]
    public async Task ProviderConfig_LoadByKind_OnlyReturnsThatKind()
    {
        var store = CreateStore();
        var repoId = Guid.NewGuid().ToString();
        var agentId = Guid.NewGuid().ToString();

        await store.SaveProviderConfigAsync(new ProviderConfig
        {
            Id = repoId,
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo",
            Settings = new Dictionary<string, string>()
        }, CancellationToken.None);

        await store.SaveProviderConfigAsync(new ProviderConfig
        {
            Id = agentId,
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        }, CancellationToken.None);

        var repos = await store.LoadProviderConfigsAsync(ProviderKind.Repository, CancellationToken.None);
        var agents = await store.LoadProviderConfigsAsync(ProviderKind.Agent, CancellationToken.None);

        repos.Should().Contain(c => c.Id == repoId);
        repos.Should().NotContain(c => c.Id == agentId);
        agents.Should().Contain(c => c.Id == agentId);
        agents.Should().NotContain(c => c.Id == repoId);
    }
}

// ── InMemoryConfigurationStore — 3 missing property invariants ───────────────

/// <summary>
/// Adds the three property invariants that <c>PostgresConfigurationStorePropertyTests</c>
/// covers (P3 idempotent-save, P5 GetById, P1-UpdateAsync) but that were absent from
/// <c>InMemoryConfigurationStoreBehaviorTests</c>.
/// Inherits nothing — standalone Facts to avoid the xUnit1024 duplicate-name restriction.
/// </summary>
public sealed class InMemoryConfigurationStorePropertyInvariantTests
{
    private static CodingAgent.Web.TestUtilities.InMemoryConfigurationStore CreateStore()
        => new();

    /// <summary>
    /// P3 equivalent: saving PipelineConfiguration twice does not create duplicates —
    /// the second save wins (upsert semantics).
    /// </summary>
    [Fact]
    public async Task PipelineConfig_SaveTwice_IsIdempotent()
    {
        var store = CreateStore();

        await store.SavePipelineConfigAsync(
            new PipelineConfiguration { MaxRetries = 5 }, CancellationToken.None);
        await store.SavePipelineConfigAsync(
            new PipelineConfiguration { MaxRetries = 99 }, CancellationToken.None);

        var loaded = await store.LoadPipelineConfigAsync(CancellationToken.None);
        loaded.MaxRetries.Should().Be(99, "second save must overwrite the first (idempotent upsert)");
    }

    /// <summary>
    /// P5 equivalent: GetProviderConfigByIdAsync returns the exact config that was saved.
    /// </summary>
    [Fact]
    public async Task ProviderConfig_GetById_ReturnsSavedConfig()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();
        var original = new ProviderConfig
        {
            Id = id,
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "GetById Test Agent",
            Settings = new Dictionary<string, string> { ["model"] = "claude-sonnet" }
        };

        await store.SaveProviderConfigAsync(original, CancellationToken.None);
        var loaded = await store.GetProviderConfigByIdAsync(id, ProviderKind.Agent, CancellationToken.None);

        loaded.Should().NotBeNull();
        loaded!.Id.Should().Be(id);
        loaded.DisplayName.Should().Be("GetById Test Agent");
        loaded.Settings["model"].Should().Be("claude-sonnet");
    }

    /// <summary>
    /// P3a: GetProviderConfigByIdAsync returns null for a non-existent ID.
    /// </summary>
    [Fact]
    public async Task ProviderConfig_GetById_NonExistentId_ReturnsNull()
    {
        var store = CreateStore();
        var loaded = await store.GetProviderConfigByIdAsync(
            Guid.NewGuid().ToString(), ProviderKind.Repository, CancellationToken.None);

        loaded.Should().BeNull();
    }

    /// <summary>
    /// UpdateAsync equivalent: UpdatePipelineConfigAsync applies the transform function.
    /// </summary>
    [Fact]
    public async Task PipelineConfig_Update_AppliesTransform()
    {
        var store = CreateStore();
        await store.SavePipelineConfigAsync(
            new PipelineConfiguration { MaxRetries = 3, WorkspaceBaseDirectory = "/test" },
            CancellationToken.None);

        await store.UpdatePipelineConfigAsync(
            c => c with { MaxRetries = c.MaxRetries + 2 },
            CancellationToken.None);

        var loaded = await store.LoadPipelineConfigAsync(CancellationToken.None);
        loaded.MaxRetries.Should().Be(5, "transform MaxRetries += 2 must be applied");
        loaded.WorkspaceBaseDirectory.Should().Be("/test", "other fields must be preserved by the transform");
    }

    /// <summary>
    /// Save existing ID with different DisplayName updates it (not creates duplicate).
    /// </summary>
    [Fact]
    public async Task ProviderConfig_SaveExistingId_UpdatesDisplayName()
    {
        var store = CreateStore();
        var id = Guid.NewGuid().ToString();

        await store.SaveProviderConfigAsync(
            new ProviderConfig
            {
                Id = id,
                Kind = ProviderKind.Repository,
                ProviderType = "GitHub",
                DisplayName = "Original",
                Settings = new Dictionary<string, string> { ["owner"] = "org1" }
            }, CancellationToken.None);

        await store.SaveProviderConfigAsync(
            new ProviderConfig
            {
                Id = id,
                Kind = ProviderKind.Repository,
                ProviderType = "GitHub",
                DisplayName = "Updated",
                Settings = new Dictionary<string, string> { ["owner"] = "org2" }
            }, CancellationToken.None);

        var loaded = await store.GetProviderConfigByIdAsync(id, ProviderKind.Repository, CancellationToken.None);
        loaded!.DisplayName.Should().Be("Updated");
        loaded.Settings["owner"].Should().Be("org2");

        // Confirm no duplicate was created
        var all = await store.LoadProviderConfigsAsync(ProviderKind.Repository, CancellationToken.None);
        all.Count(c => c.Id == id).Should().Be(1, "upsert must not create a duplicate");
    }
}

// ── InMemoryConfigurationStore — shared contract runner ─────────────────────

/// <summary>
/// Runs all <see cref="ConfigurationStoreContractTests"/> against
/// <see cref="CodingAgent.Web.TestUtilities.InMemoryConfigurationStore"/>.
///
/// InMemoryConfigurationStore is a test double — if it drifts from the IConfigurationStore
/// interface contract, tests that use it as a substitute for real implementations will
/// produce false confidence.
///
/// The one intentional deviation: empty-store AgentTimeout is 2 minutes (pre-seeded for
/// test speed), not the 30-minute production default. The base test is overridden below.
/// </summary>
public sealed class InMemoryConfigurationStoreContractTests : ConfigurationStoreContractTests
{
    protected override IConfigurationStore CreateStore()
        => new CodingAgent.Web.TestUtilities.InMemoryConfigurationStore();

    /// <summary>
    /// InMemoryConfigurationStore is pre-seeded with a 2-minute test timeout rather than
    /// the 30-minute production default (intentional — see InMemoryConfigurationStoreBehaviorTests).
    /// All other contract invariants (save/load round-trip, update, delete, kind filtering) hold.
    /// </summary>
    [Fact]
    public override async Task PipelineConfig_EmptyStore_ReturnsDefaults()
    {
        var store = CreateStore();

        var config = await store.LoadPipelineConfigAsync(CancellationToken.None);

        config.Should().NotBeNull();
        config.MaxRetries.Should().Be(3);
        config.AgentTimeout.Should().Be(TimeSpan.FromMinutes(2),
            "InMemoryConfigurationStore is pre-seeded with a 2-minute test timeout, not the 30-min production default");
    }
}
