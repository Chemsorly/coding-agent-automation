using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Tests for AgentHubFacade.TouchLastProgressAsync — throttled DB writes for progress-aware timeout.
/// Validates:
/// - First call writes LastProgressAt to DB
/// - Subsequent calls within throttle window (5 min) are skipped
/// - Calls after throttle window expires write again
/// - Invalid jobId (non-GUID) is no-op
/// - Missing work item is no-op
/// </summary>
public sealed class AgentHubFacadeProgressTrackingTests : IDisposable
{
    private readonly DbContextOptions<PipelineDbContext> _dbOptions;
    private readonly TestDbContextFactory _dbFactory;
    private readonly AgentHubFacade _facade;

    public AgentHubFacadeProgressTrackingTests()
    {
        _dbOptions = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(databaseName: $"ProgressTrackingTests-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        using (var ctx = new TestPipelineDbContext(_dbOptions))
            ctx.Database.EnsureCreated();

        _dbFactory = new TestDbContextFactory(_dbOptions);
        var transitionService = new WorkItemTransitionService(_dbFactory, NullLogger<WorkItemTransitionService>.Instance);

        var mockSerilogLogger = new Mock<ILogger>();
        var registry = new AgentRegistryService(mockSerilogLogger.Object);
        var runService = new OrchestratorRunService(mockSerilogLogger.Object);

        _facade = new AgentHubFacade(new AgentHubFacadeDependencies(
            registry,
            runService,
            Mock.Of<IPipelineRunHistoryService>(),
            Mock.Of<IConfigurationStore>(),
            Mock.Of<IProviderFactory>(),
            NullLogger<AgentHubFacadeDependencies>.Instance,
            TransitionStore: new PostgresWorkItemTransitionStore(_dbFactory, transitionService)));
    }

    public void Dispose()
    {
        using var db = new TestPipelineDbContext(_dbOptions);
        db.Database.EnsureDeleted();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task TouchLastProgressAsync_FirstCall_WritesToDb()
    {
        var workItemId = Guid.NewGuid();
        await InsertWorkItem(workItemId);

        var now = DateTimeOffset.UtcNow;
        await _facade.TouchLastProgressAsync(new JobId(workItemId.ToString()), now, CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(workItemId);
        item!.LastProgressAt.Should().NotBeNull();
        item.LastProgressAt!.Value.Should().BeCloseTo(now, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task TouchLastProgressAsync_WithinThrottleWindow_DoesNotWrite()
    {
        var workItemId = Guid.NewGuid();
        var recentProgress = DateTimeOffset.UtcNow.AddMinutes(-2); // 2 min ago — within 5 min throttle
        await InsertWorkItem(workItemId, lastProgressAt: recentProgress);

        var newTimestamp = DateTimeOffset.UtcNow;
        await _facade.TouchLastProgressAsync(new JobId(workItemId.ToString()), newTimestamp, CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(workItemId);
        // Should NOT have been updated — still the old value
        item!.LastProgressAt.Should().BeCloseTo(recentProgress, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task TouchLastProgressAsync_BeyondThrottleWindow_Writes()
    {
        var workItemId = Guid.NewGuid();
        var staleProgress = DateTimeOffset.UtcNow.AddMinutes(-6); // 6 min ago — beyond 5 min throttle
        await InsertWorkItem(workItemId, lastProgressAt: staleProgress);

        var newTimestamp = DateTimeOffset.UtcNow;
        await _facade.TouchLastProgressAsync(new JobId(workItemId.ToString()), newTimestamp, CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(workItemId);
        item!.LastProgressAt.Should().BeCloseTo(newTimestamp, TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task TouchLastProgressAsync_InvalidJobId_NoOp()
    {
        var exception = await Record.ExceptionAsync(async () =>
            await _facade.TouchLastProgressAsync(new JobId("not-a-guid"), DateTimeOffset.UtcNow, CancellationToken.None));

        exception.Should().BeNull();

        // DB remains empty — no work item was created or modified
        await using var db = _dbFactory.CreateDbContext();
        var count = await db.WorkItems.CountAsync();
        count.Should().Be(0);
    }

    [Fact]
    public async Task TouchLastProgressAsync_NonexistentWorkItem_NoOp()
    {
        var nonexistent = Guid.NewGuid();

        var exception = await Record.ExceptionAsync(async () =>
            await _facade.TouchLastProgressAsync(new JobId(nonexistent.ToString()), DateTimeOffset.UtcNow, CancellationToken.None));

        exception.Should().BeNull();

        // DB remains empty — no phantom row was inserted
        await using var db = _dbFactory.CreateDbContext();
        var count = await db.WorkItems.CountAsync();
        count.Should().Be(0);
    }

    [Fact]
    public async Task TouchLastProgressAsync_NullLastProgressAt_AlwaysWrites()
    {
        var workItemId = Guid.NewGuid();
        await InsertWorkItem(workItemId, lastProgressAt: null); // No previous progress

        var now = DateTimeOffset.UtcNow;
        await _facade.TouchLastProgressAsync(new JobId(workItemId.ToString()), now, CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(workItemId);
        item!.LastProgressAt.Should().NotBeNull();
        item.LastProgressAt!.Value.Should().BeCloseTo(now, TimeSpan.FromSeconds(2));
    }

    // ── RecordBranchNameAsync ─────────────────────────────────────────

    /// <summary>
    /// Issue #3109: housekeeping skips the PR branches of active runs by reading
    /// WorkItems.BranchName. The branch must be stored while the run is still active, not only
    /// at completion, or housekeeping merges main into the branch under a running pipeline.
    /// </summary>
    [Fact]
    public async Task RecordBranchNameAsync_RunningItemWithoutBranch_StoresBranch()
    {
        var workItemId = Guid.NewGuid();
        await InsertWorkItem(workItemId);

        await _facade.RecordBranchNameAsync(
            new JobId(workItemId.ToString()), "feature/auto-3109-keyboard-75e8ebe9", CancellationToken.None);

        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(workItemId);
        item!.BranchName.Should().Be("feature/auto-3109-keyboard-75e8ebe9");
    }

    [Fact]
    public async Task RecordBranchNameAsync_InvalidJobId_NoOp()
    {
        var exception = await Record.ExceptionAsync(async () =>
            await _facade.RecordBranchNameAsync(new JobId("not-a-guid"), "feature/x", CancellationToken.None));

        exception.Should().BeNull();
    }

    [Fact]
    public async Task RecordBranchNameAsync_NonexistentWorkItem_NoOp()
    {
        var exception = await Record.ExceptionAsync(async () =>
            await _facade.RecordBranchNameAsync(new JobId(Guid.NewGuid().ToString()), "feature/x", CancellationToken.None));

        exception.Should().BeNull();

        await using var db = _dbFactory.CreateDbContext();
        (await db.WorkItems.CountAsync()).Should().Be(0);
    }

    /// <summary>
    /// Issue #4890: the progress write of the same step change hits the same row, so the branch write
    /// can lose the version check. It must read the row again instead of dropping the branch.
    /// </summary>
    [Fact]
    public async Task RecordBranchNameAsync_AnotherWriteCameFirst_StoresTheBranchOnTheNextAttempt()
    {
        var workItemId = Guid.NewGuid();
        await InsertWorkItem(workItemId);
        var factory = new ConflictingDbContextFactory(_dbOptions, conflicts: 1);
        var store = new PostgresWorkItemTransitionStore(
            factory, new WorkItemTransitionService(factory, NullLogger<WorkItemTransitionService>.Instance));

        var exception = await Record.ExceptionAsync(async () =>
            await store.RecordBranchNameAsync(workItemId, "feature/auto-4890-retry", CancellationToken.None));

        exception.Should().BeNull();
        await using var db = _dbFactory.CreateDbContext();
        var item = await db.WorkItems.FindAsync(workItemId);
        item!.BranchName.Should().Be("feature/auto-4890-retry");
    }

    [Fact]
    public async Task RecordBranchNameAsync_ConflictEveryTime_GivesUpAfterThreeAttempts()
    {
        var workItemId = Guid.NewGuid();
        await InsertWorkItem(workItemId);
        var factory = new ConflictingDbContextFactory(_dbOptions, conflicts: 10);
        var store = new PostgresWorkItemTransitionStore(
            factory, new WorkItemTransitionService(factory, NullLogger<WorkItemTransitionService>.Instance));

        var exception = await Record.ExceptionAsync(async () =>
            await store.RecordBranchNameAsync(workItemId, "feature/auto-4890-retry", CancellationToken.None));

        exception.Should().BeOfType<DbUpdateConcurrencyException>();
        factory.SaveCount.Should().Be(3);
    }

    // ── GetWorkItemIssueMetadataAsync ─────────────────────────────────

    [Fact]
    public async Task GetWorkItemIssueMetadataAsync_InvalidGuid_ReturnsNull()
    {
        var result = await _facade.GetWorkItemIssueMetadataAsync(new JobId("not-a-guid"), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemIssueMetadataAsync_ItemNotFound_ReturnsNull()
    {
        var result = await _facade.GetWorkItemIssueMetadataAsync(
            new JobId(Guid.NewGuid().ToString()), CancellationToken.None);
        result.Should().BeNull();
    }

    [Fact]
    public async Task GetWorkItemIssueMetadataAsync_WithValidItem_ReturnsMetadata()
    {
        var workItemId = Guid.NewGuid();
        await InsertWorkItemWithIssueIdentifier(workItemId, "owner/repo#42", "ip-provider-1");

        var result = await _facade.GetWorkItemIssueMetadataAsync(new JobId(workItemId.ToString()), CancellationToken.None);

        result.Should().NotBeNull();
        result!.Value.IssueIdentifier.Should().Be("owner/repo#42");
        result.Value.IssueProviderConfigId.Should().Be("ip-provider-1");
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private async Task InsertWorkItem(Guid id, DateTimeOffset? lastProgressAt = null)
    {
        await using var db = _dbFactory.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = id,
            IssueIdentifier = "owner/repo#1",
            IssueProviderConfigId = "provider-1",
            Status = WorkItemStatus.Running,
            AgentSelector = "kiro,dotnet",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            DispatchedAt = DateTimeOffset.UtcNow.AddHours(-1),
            TimeoutSeconds = 7200,
            LastProgressAt = lastProgressAt,
            Payload = "{}"
        });
        await db.SaveChangesAsync();
    }

    private async Task InsertWorkItemWithIssueIdentifier(Guid id, string issueIdentifier, string issueProviderConfigId)
    {
        await using var db = _dbFactory.CreateDbContext();
        db.WorkItems.Add(new WorkItemEntity
        {
            Id = id,
            IssueIdentifier = issueIdentifier,
            IssueProviderConfigId = issueProviderConfigId,
            Status = WorkItemStatus.Running,
            AgentSelector = "kiro,dotnet",
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            DispatchedAt = DateTimeOffset.UtcNow.AddHours(-1),
            TimeoutSeconds = 7200,
            Payload = "{}"
        });
        await db.SaveChangesAsync();
    }

    // ── Test Infrastructure ─────────────────────────────────────────────

    private class TestPipelineDbContext : PipelineDbContext
    {
        public TestPipelineDbContext(DbContextOptions<PipelineDbContext> options) : base(options) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var rowVersion = entityType.FindProperty("RowVersion");
                if (rowVersion != null)
                {
                    rowVersion.IsConcurrencyToken = false;
                    rowVersion.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }
            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                foreach (var index in entityType.GetIndexes().Where(i => i.GetFilter() != null).ToList())
                    entityType.RemoveIndex(index);
            }
        }
    }

    private sealed class TestDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options;
        public TestDbContextFactory(DbContextOptions<PipelineDbContext> options) => _options = options;
        public PipelineDbContext CreateDbContext() => new TestPipelineDbContext(_options);
        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());
    }

    /// <summary>
    /// The in-memory database never reports a version conflict, so the first <c>conflicts</c> saves
    /// across all contexts of this factory throw one.
    /// </summary>
    private sealed class ConflictingDbContextFactory : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options;
        private readonly int _conflicts;

        public ConflictingDbContextFactory(DbContextOptions<PipelineDbContext> options, int conflicts)
        {
            _options = options;
            _conflicts = conflicts;
        }

        public int SaveCount { get; private set; }

        public PipelineDbContext CreateDbContext() => new ConflictingDbContext(_options, this);
        public Task<PipelineDbContext> CreateDbContextAsync(CancellationToken ct = default)
            => Task.FromResult(CreateDbContext());

        private sealed class ConflictingDbContext : TestPipelineDbContext
        {
            private readonly ConflictingDbContextFactory _factory;

            public ConflictingDbContext(DbContextOptions<PipelineDbContext> options, ConflictingDbContextFactory factory)
                : base(options) => _factory = factory;

            public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            {
                _factory.SaveCount++;
                if (_factory.SaveCount <= _factory._conflicts)
                    throw new DbUpdateConcurrencyException("The row was changed");

                return base.SaveChangesAsync(cancellationToken);
            }
        }
    }
}
