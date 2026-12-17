using System.Diagnostics.Metrics;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Pipeline.Telemetry;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;

namespace CodingAgent.Api.IntegrationTests.Notifications;

/// <summary>Spec 059: <see cref="NotificationDeliveryStatusStore"/> keeps one key-value entry per destination.</summary>
public sealed class NotificationDeliveryStatusStoreTests
{
    private static NotificationDeliveryResult Result(
        string key,
        string outcome,
        int? statusCode = null,
        string? error = null,
        DateTimeOffset? attemptedAt = null) =>
        new(key, attemptedAt ?? new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero), outcome, statusCode, error);

    [Fact]
    public async Task UpsertAsync_Delivered_SetsLastDeliveredAt()
    {
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        var result = Result(NotificationDeliveryKeys.Global("ops"), NotificationOutcomes.Delivered, 204);

        await store.UpsertAsync(result, CancellationToken.None);
        var records = await store.GetAsync([result.Key], CancellationToken.None);

        records.Should().ContainSingle();
        records[0].Key.Should().Be(result.Key);
        records[0].Outcome.Should().Be(NotificationOutcomes.Delivered);
        records[0].AttemptedAt.Should().Be(result.AttemptedAt);
        records[0].LastDeliveredAt.Should().Be(result.AttemptedAt);
    }

    [Fact]
    public async Task UpsertAsync_FailedAfterDelivered_KeepsLastDeliveredAt()
    {
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        var key = NotificationDeliveryKeys.Global("ops");
        var deliveredAt = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero);
        var failedAt = deliveredAt.AddMinutes(5);

        await store.UpsertAsync(Result(key, NotificationOutcomes.Delivered, 204, attemptedAt: deliveredAt), CancellationToken.None);
        await store.UpsertAsync(Result(key, NotificationOutcomes.Failed, 500, "boom", failedAt), CancellationToken.None);
        var records = await store.GetAsync([key], CancellationToken.None);

        records.Should().ContainSingle();
        records[0].Outcome.Should().Be(NotificationOutcomes.Failed);
        records[0].AttemptedAt.Should().Be(failedAt);
        records[0].LastDeliveredAt.Should().Be(deliveredAt);
    }

    [Fact]
    public async Task UpsertAsync_LongError_IsCutTo300()
    {
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        var key = NotificationDeliveryKeys.Global("ops");

        await store.UpsertAsync(Result(key, NotificationOutcomes.Failed, 500, new string('x', 400)), CancellationToken.None);
        var records = await store.GetAsync([key], CancellationToken.None);

        records.Should().ContainSingle();
        records[0].Error.Should().NotBeNull();
        records[0].Error!.Length.Should().Be(NotificationDeliveryStatusStore.MaxErrorLength);
        records[0].Error.Should().EndWith("…");
    }

    [Fact]
    public async Task UpsertAsync_WritesOneRowWithThePrefixedKey()
    {
        var name = Guid.NewGuid().ToString();
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        var result = Result(NotificationDeliveryKeys.Global("ops"), NotificationOutcomes.Delivered, 404, "not found");

        await store.UpsertAsync(result, CancellationToken.None);

        await using var db = AgentRoutingTestSupport.InMemoryFactory.Create(name);
        var rows = await db.KeyValueStore.ToListAsync();
        rows.Should().ContainSingle();
        rows[0].Key.Should().Be("notification-delivery:global:ops");
        using var document = JsonDocument.Parse(rows[0].Value!);
        document.RootElement.TryGetProperty("attemptedAt", out _).Should().BeTrue();
        document.RootElement.TryGetProperty("outcome", out _).Should().BeTrue();
        document.RootElement.TryGetProperty("statusCode", out _).Should().BeTrue();
        document.RootElement.TryGetProperty("error", out _).Should().BeTrue();
        document.RootElement.TryGetProperty("lastDeliveredAt", out _).Should().BeTrue();
        document.RootElement.GetProperty("outcome").GetString().Should().Be(NotificationOutcomes.Delivered);
        document.RootElement.GetProperty("statusCode").GetInt32().Should().Be(404);
    }

    [Fact]
    public async Task UpsertAsync_Twice_KeepsOneRow()
    {
        var name = Guid.NewGuid().ToString();
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        var key = NotificationDeliveryKeys.Global("ops");

        await store.UpsertAsync(Result(key, NotificationOutcomes.Delivered, 204), CancellationToken.None);
        await store.UpsertAsync(Result(key, NotificationOutcomes.Failed, 500, "boom"), CancellationToken.None);

        await using var db = AgentRoutingTestSupport.InMemoryFactory.Create(name);
        (await db.KeyValueStore.CountAsync()).Should().Be(1);
        var records = await store.GetAsync([key], CancellationToken.None);
        records.Should().ContainSingle();
        records[0].Outcome.Should().Be(NotificationOutcomes.Failed);
    }

    [Fact]
    public async Task UpsertAsync_UnreadableStoredValue_IsOverwritten()
    {
        var name = Guid.NewGuid().ToString();
        var key = NotificationDeliveryKeys.Global("ops");
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(name))
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = NotificationDeliveryStatusStore.StorageKeyOf(key),
                Value = "{not json",
            });
            await db.SaveChangesAsync();
        }

        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        await store.UpsertAsync(Result(key, NotificationOutcomes.Delivered, 204), CancellationToken.None);

        var records = await store.GetAsync([key], CancellationToken.None);
        records.Should().ContainSingle();
        records[0].Outcome.Should().Be(NotificationOutcomes.Delivered);
        await using var verify = AgentRoutingTestSupport.InMemoryFactory.Create(name);
        var row = await verify.KeyValueStore.SingleAsync();
        var act = () => JsonDocument.Parse(row.Value!).Dispose();
        act.Should().NotThrow();
    }

    [Fact]
    public async Task GetAsync_ReturnsOnlyTheRequestedKeys()
    {
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        var first = NotificationDeliveryKeys.Global("ops");
        var second = NotificationDeliveryKeys.Global("oncall");
        var third = NotificationDeliveryKeys.Project(Guid.NewGuid(), Guid.NewGuid());

        await store.UpsertAsync(Result(first, NotificationOutcomes.Delivered, 204), CancellationToken.None);
        await store.UpsertAsync(Result(second, NotificationOutcomes.Failed, 500), CancellationToken.None);
        await store.UpsertAsync(Result(third, NotificationOutcomes.Delivered, 204), CancellationToken.None);

        var records = await store.GetAsync([first, third], CancellationToken.None);

        records.Should().HaveCount(2);
        records.Select(r => r.Key).Should().BeEquivalentTo(new[] { first, third });
    }

    [Fact]
    public async Task GetAsync_NoKeys_ReturnsEmpty()
    {
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));

        var records = await store.GetAsync([], CancellationToken.None);

        records.Should().BeEmpty();
    }

    [Fact]
    public async Task GetAsync_UnreadableValue_IsLeftOut()
    {
        var name = Guid.NewGuid().ToString();
        var good = NotificationDeliveryKeys.Global("ops");
        var bad = NotificationDeliveryKeys.Global("bad");
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(name))
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = NotificationDeliveryStatusStore.StorageKeyOf(bad),
                Value = "{not json",
            });
            await db.SaveChangesAsync();
        }

        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        await store.UpsertAsync(Result(good, NotificationOutcomes.Delivered, 204), CancellationToken.None);

        var records = await store.GetAsync([good, bad], CancellationToken.None);

        records.Should().ContainSingle();
        records[0].Key.Should().Be(good);
    }

    [Fact]
    public async Task ProjectKeyPrefix_CoversOnlyThatProjectsKeys()
    {
        var project = Guid.NewGuid();
        var otherProject = Guid.NewGuid();
        var destination = Guid.NewGuid();

        var projectKey = NotificationDeliveryStatusStore.StorageKeyOf(NotificationDeliveryKeys.Project(project, destination));
        var globalKey = NotificationDeliveryStatusStore.StorageKeyOf(NotificationDeliveryKeys.Global("ops"));

        projectKey.StartsWith(NotificationDeliveryStatusStore.ProjectKeyPrefix(project), StringComparison.Ordinal).Should().BeTrue();
        projectKey.StartsWith(NotificationDeliveryStatusStore.ProjectKeyPrefix(otherProject), StringComparison.Ordinal).Should().BeFalse();
        globalKey.StartsWith(NotificationDeliveryStatusStore.ProjectKeyPrefix(project), StringComparison.Ordinal).Should().BeFalse();
        globalKey.StartsWith(NotificationDeliveryStatusStore.ProjectKeyPrefix(otherProject), StringComparison.Ordinal).Should().BeFalse();
    }

    [Fact]
    public async Task GetAsync_MapsStatusCodeAndShortError()
    {
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        var key = NotificationDeliveryKeys.Global("ops");

        await store.UpsertAsync(Result(key, NotificationOutcomes.Rejected, 404, "boom"), CancellationToken.None);
        var records = await store.GetAsync([key], CancellationToken.None);

        records.Should().ContainSingle();
        records[0].StatusCode.Should().Be(404);
        records[0].Error.Should().Be("boom");
    }

    [Fact]
    public async Task UpsertAsync_FailedFirst_LeavesLastDeliveredAtNull()
    {
        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        var key = NotificationDeliveryKeys.Global("ops");

        await store.UpsertAsync(Result(key, NotificationOutcomes.Failed, 500, "boom"), CancellationToken.None);
        var records = await store.GetAsync([key], CancellationToken.None);

        records.Should().ContainSingle();
        records[0].Outcome.Should().Be(NotificationOutcomes.Failed);
        records[0].LastDeliveredAt.Should().BeNull();
    }

    [Fact]
    public async Task GetAsync_BlankValue_IsLeftOut()
    {
        var name = Guid.NewGuid().ToString();
        var good = NotificationDeliveryKeys.Global("ops");
        var blank = NotificationDeliveryKeys.Global("blank");
        var nullValue = NotificationDeliveryKeys.Global("null");
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(name))
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = NotificationDeliveryStatusStore.StorageKeyOf(blank),
                Value = "   ",
            });
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = NotificationDeliveryStatusStore.StorageKeyOf(nullValue),
                Value = null,
            });
            await db.SaveChangesAsync();
        }

        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        await store.UpsertAsync(Result(good, NotificationOutcomes.Delivered, 204), CancellationToken.None);

        var records = await store.GetAsync([good, blank, nullValue], CancellationToken.None);

        records.Should().ContainSingle();
        records[0].Key.Should().Be(good);
    }

    [Fact]
    public async Task UpsertAsync_BlankStoredValue_IsOverwritten()
    {
        var name = Guid.NewGuid().ToString();
        var key = NotificationDeliveryKeys.Global("ops");
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(name))
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = NotificationDeliveryStatusStore.StorageKeyOf(key),
                Value = "   ",
            });
            await db.SaveChangesAsync();
        }

        var store = new NotificationDeliveryStatusStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        await store.UpsertAsync(Result(key, NotificationOutcomes.Delivered, 204), CancellationToken.None);

        var records = await store.GetAsync([key], CancellationToken.None);
        records.Should().ContainSingle();
        records[0].Outcome.Should().Be(NotificationOutcomes.Delivered);
    }

    [Fact]
    public async Task UpsertAsync_ConcurrencyConflictOnFirstAttempt_RetriesAndSaves()
    {
        var name = Guid.NewGuid().ToString();
        var key = NotificationDeliveryKeys.Global("ops");
        var store = new NotificationDeliveryStatusStore(new FailingFirstSaveFactory(name, failFirstAttempts: 1));

        await store.UpsertAsync(Result(key, NotificationOutcomes.Delivered, 204), CancellationToken.None);

        var records = await store.GetAsync([key], CancellationToken.None);
        records.Should().ContainSingle();
        records[0].Outcome.Should().Be(NotificationOutcomes.Delivered);
    }

    [Fact]
    public async Task UpsertAsync_ConcurrencyConflictOnSecondAttempt_Propagates()
    {
        var key = NotificationDeliveryKeys.Global("ops");
        var store = new NotificationDeliveryStatusStore(
            new FailingFirstSaveFactory(Guid.NewGuid().ToString(), failFirstAttempts: 2));

        var act = () => store.UpsertAsync(Result(key, NotificationOutcomes.Delivered, 204), CancellationToken.None);

        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    /// <summary>An InMemory factory whose first <paramref name="failFirstAttempts"/> contexts throw on SaveChangesAsync.</summary>
    private sealed class FailingFirstSaveFactory(string name, int failFirstAttempts) : IDbContextFactory<PipelineDbContext>
    {
        private int _created;

        public PipelineDbContext CreateDbContext()
        {
            var call = Interlocked.Increment(ref _created);
            var options = new DbContextOptionsBuilder<PipelineDbContext>()
                .UseInMemoryDatabase(name)
                .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
                .Options;
            return new FailingSaveDbContext(options, call <= failFirstAttempts);
        }

        private sealed class FailingSaveDbContext(DbContextOptions<PipelineDbContext> options, bool failFirstSave)
            : PipelineDbContext(options)
        {
            public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
            {
                if (failFirstSave)
                    throw new DbUpdateConcurrencyException("Simulated concurrent write");
                return await base.SaveChangesAsync(cancellationToken);
            }

            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                foreach (var entityType in modelBuilder.Model.GetEntityTypes())
                {
                    if (entityType.FindProperty("RowVersion") is { } rowVersion)
                    {
                        rowVersion.IsConcurrencyToken = false;
                        rowVersion.ValueGenerated = ValueGenerated.Never;
                    }
                    foreach (var index in entityType.GetIndexes().Where(i => i.GetFilter() != null).ToList())
                        entityType.RemoveIndex(index);
                }
            }
        }
    }
}

/// <summary>Spec 059: the notification telemetry helpers record their tagged counters.</summary>
public sealed class NotificationTelemetryTests
{
    [Fact]
    public void RecordNotificationDelivery_AddsDeliveryMeasurement()
    {
        var measurements = Measure("pipeline.notifications.deliveries",
            () => PipelineTelemetry.RecordNotificationDelivery(
                "run.failed", "discord", NotificationScopes.Global, NotificationOutcomes.Delivered));

        measurements.Should().ContainSingle();
        measurements[0].Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["event"] = "run.failed",
            ["target"] = "discord",
            ["scope"] = "global",
            ["outcome"] = "delivered",
        });
    }

    [Fact]
    public void RecordNotificationDropped_AddsDroppedMeasurement()
    {
        var measurements = Measure("pipeline.notifications.dropped",
            () => PipelineTelemetry.RecordNotificationDropped("run.failed", "queue_full"));

        measurements.Should().ContainSingle();
        measurements[0].Should().BeEquivalentTo(new Dictionary<string, object?>
        {
            ["event"] = "run.failed",
            ["reason"] = "queue_full",
        });
    }

    private static List<Dictionary<string, object?>> Measure(string instrumentName, Action record)
    {
        var measurements = new List<Dictionary<string, object?>>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == PipelineTelemetry.SourceName && instrument.Name == instrumentName)
                meterListener.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
        {
            if (measurement != 1)
                return;
            var copy = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var tag in tags)
                copy[tag.Key] = tag.Value;
            lock (measurements)
                measurements.Add(copy);
        });
        listener.Start();
        record();
        return measurements;
    }
}
