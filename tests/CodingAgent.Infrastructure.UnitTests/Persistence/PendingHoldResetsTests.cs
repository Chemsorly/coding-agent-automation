using AwesomeAssertions;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CodingAgent.Infrastructure.UnitTests.Persistence;

/// <summary>Unit tests for <see cref="PendingHoldResets.ResetJobTemplatesAsync"/> and its use by a credential pause.</summary>
public class PendingHoldResetsTests
{
    [Fact]
    public async Task ResetJobTemplates_WhenAnotherWriterWinsOnce_ResetsTheItemOnTheNextAttempt()
    {
        var options = CreateInMemoryDbOptions();
        var id = await SeedItemOnClaudeAsync(options);

        await using var db = new ConflictingDbContext(options, conflicts: 1);
        var reset = await PendingHoldResets.ResetJobTemplatesAsync(db, onlyWithFallback: false, CancellationToken.None);

        reset.Should().Be(1);
        (await ReadSelectorAsync(options, id)).Should().BeEmpty();
    }

    [Fact]
    public async Task ResetJobTemplates_WhenAnotherWriterWinsEveryTime_Throws()
    {
        var options = CreateInMemoryDbOptions();
        var id = await SeedItemOnClaudeAsync(options);

        await using var db = new ConflictingDbContext(options, conflicts: 3);
        var reset = () => PendingHoldResets.ResetJobTemplatesAsync(db, onlyWithFallback: false, CancellationToken.None);

        await reset.Should().ThrowAsync<DbUpdateConcurrencyException>();
        (await ReadSelectorAsync(options, id)).Should().Be("claude");
    }

    [Fact]
    public async Task ResetJobTemplates_WhenAnotherWriterStartsAnItem_ReadsAgainAndLeavesItAlone()
    {
        var options = CreateInMemoryDbOptions();
        var started = await SeedItemOnClaudeAsync(options);
        var waiting = await SeedItemOnClaudeAsync(options);
        async Task StartItemAsync()
        {
            await using var other = new InMemoryPipelineDbContext(options);
            (await other.WorkItems.SingleAsync(w => w.Id == started)).K8sJobName = "caa-1";
            await other.SaveChangesAsync();
        }

        // Two lost saves: only the last of the three attempts succeeds.
        await using var db = new ConflictingDbContext(options, conflicts: 2, StartItemAsync);
        var reset = await PendingHoldResets.ResetJobTemplatesAsync(db, onlyWithFallback: false, CancellationToken.None);

        reset.Should().Be(1);
        (await ReadSelectorAsync(options, started)).Should().Be("claude");
        (await ReadSelectorAsync(options, waiting)).Should().BeEmpty();
    }

    [Fact]
    public async Task APauseAndItsResume_WhenTheResetFails_CompleteAndLogAWarning()
    {
        var options = CreateInMemoryDbOptions();
        var id = await SeedItemOnClaudeAsync(options, AgentCredentials.ClaudeApiKey);
        var factory = new Mock<IDbContextFactory<PipelineDbContext>>();
        factory.Setup(f => f.CreateDbContextAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new ResetFailingDbContext(options));
        var locks = new Mock<IDistributedLockProvider>();
        locks.Setup(l => l.AcquireAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Mock.Of<IAsyncDisposable>());
        var sink = new CollectingSink();
        var store = new CredentialPauseStore(factory.Object, locks.Object, TimeProvider.System,
            new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger());

        var paused = await store.PauseAsync(
            new AgentCredentialPause(AgentCredentials.Kiro, CredentialPauseReasons.Manual, CredentialPauseSources.Manual,
                DateTimeOffset.UtcNow, Until: null, "note", PausedBy: "alice"),
            CancellationToken.None);
        var resumed = await store.ResumeAsync(AgentCredentials.Kiro, "bob", CancellationToken.None);

        paused.Should().NotBeNull();
        resumed.Should().BeTrue();
        sink.Events.Where(e => e.Level == LogEventLevel.Warning).Select(e => e.MessageTemplate.Text).Should().Equal(
            "Credential {Credential}: the stored job templates of queued work items could not be reset",
            "Credential {Credential}: the stored job templates of queued work items could not be reset");
        (await ReadSelectorAsync(options, id)).Should().Be("claude");
    }

    [Fact]
    public async Task ResetJobTemplates_OnlyWithFallback_LeavesAnItemWithoutOne()
    {
        var options = CreateInMemoryDbOptions();
        var id = await SeedItemOnClaudeAsync(options);
        await using var db = new InMemoryPipelineDbContext(options);

        (await PendingHoldResets.ResetJobTemplatesAsync(db, onlyWithFallback: true, CancellationToken.None))
            .Should().Be(0);
        (await ReadSelectorAsync(options, id)).Should().Be("claude");

        (await PendingHoldResets.ResetJobTemplatesAsync(db, onlyWithFallback: false, CancellationToken.None))
            .Should().Be(1);
        (await ReadSelectorAsync(options, id)).Should().BeEmpty();
    }

    // Issue #5014: the queries that find held items by their stored credential need both after a reset.
    [Fact]
    public async Task ResetJobTemplates_KeepsTheStoredCredentialAndFallbackCredential()
    {
        var options = CreateInMemoryDbOptions();
        var id = await SeedItemOnClaudeAsync(options, AgentCredentials.ClaudeApiKey, AgentCredentials.Kiro);
        await using var db = new InMemoryPipelineDbContext(options);

        (await PendingHoldResets.ResetJobTemplatesAsync(db, onlyWithFallback: false, CancellationToken.None))
            .Should().Be(1);

        await using var read = new InMemoryPipelineDbContext(options);
        var item = await read.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id);
        item.AgentSelector.Should().BeEmpty();
        item.Credential.Should().Be(AgentCredentials.Kiro);
        item.FallbackCredential.Should().Be(AgentCredentials.ClaudeApiKey);
    }

    // ── Test Infrastructure ─────────────────────────────────────────────

    /// <summary>Stores a Pending item on the <c>claude</c> job template.</summary>
    private static async Task<Guid> SeedItemOnClaudeAsync(
        DbContextOptions<PipelineDbContext> options, string? fallbackCredential = null, string? credential = null)
    {
        var item = new WorkItemEntity
        {
            Id = Guid.NewGuid(),
            Status = WorkItemStatus.Pending,
            AgentSelector = "claude",
            Credential = credential,
            FallbackCredential = fallbackCredential,
            IssueIdentifier = "owner/repo#1",
            IssueProviderConfigId = "ip-1",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await using var db = new InMemoryPipelineDbContext(options);
        db.WorkItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private static async Task<string> ReadSelectorAsync(DbContextOptions<PipelineDbContext> options, Guid id)
    {
        await using var db = new InMemoryPipelineDbContext(options);
        return (await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id)).AgentSelector;
    }

    private static DbContextOptions<PipelineDbContext> CreateInMemoryDbOptions()
        => new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase(databaseName: $"PendingHoldResetsTests-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private class InMemoryPipelineDbContext : PipelineDbContext
    {
        public InMemoryPipelineDbContext(DbContextOptions<PipelineDbContext> options)
            : base(options) { }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var rowVersionProp = entityType.FindProperty("RowVersion");
                if (rowVersionProp != null)
                {
                    rowVersionProp.IsConcurrencyToken = false;
                    rowVersionProp.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }

            foreach (var entityType in modelBuilder.Model.GetEntityTypes())
            {
                var indexesToRemove = entityType.GetIndexes()
                    .Where(i => i.GetFilter() != null)
                    .ToList();
                foreach (var index in indexesToRemove)
                {
                    entityType.RemoveIndex(index);
                }
            }
        }
    }

    /// <summary>
    /// Loses the concurrency check on its first <paramref name="conflicts"/> saves; <paramref name="otherWriter"/> writes
    /// at each lost save.
    /// </summary>
    private sealed class ConflictingDbContext(
        DbContextOptions<PipelineDbContext> options, int conflicts, Func<Task>? otherWriter = null)
        : InMemoryPipelineDbContext(options)
    {
        private int _conflictsLeft = conflicts;

        public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (_conflictsLeft-- <= 0)
                return await base.SaveChangesAsync(cancellationToken);
            if (otherWriter is not null)
                await otherWriter();
            throw new DbUpdateConcurrencyException("Simulated concurrency conflict");
        }
    }

    /// <summary>Fails every save that changes a stored job template; all other saves work.</summary>
    private sealed class ResetFailingDbContext(DbContextOptions<PipelineDbContext> options)
        : InMemoryPipelineDbContext(options)
    {
        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default) =>
            ChangeTracker.Entries<WorkItemEntity>().Any(e => e.Property(w => w.AgentSelector).IsModified)
                ? Task.FromException<int>(new InvalidOperationException("Simulated database failure"))
                : base.SaveChangesAsync(cancellationToken);
    }

    private sealed class CollectingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }
}
