using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Infrastructure;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Xunit;
using RoutingTable = CodingAgent.Pipeline.Models.AgentRouting;

namespace CodingAgent.Api.IntegrationTests.AgentRouting;

public sealed class RoutingSwitchesMoveTests
{
    private const string GlobalLightModel =
        """{"default":{"profileId":"p","model":"auto","effort":"auto","lightModel":"claude-haiku-5-5"}}""";

    [Fact]
    public async Task AGlobalLightModel_TurnsLightModelsOn_Spec061Req1_3()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        using (var db = factory.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = RoutingTable.StorageKey, Value = GlobalLightModel });
            await db.SaveChangesAsync();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        }

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored.Should().NotBeNull();
        stored!.LightEnabled.Should().BeTrue();
        stored.FallbackEnabled.Should().BeFalse();
        stored.Default!.LightModel.Should().Be("claude-haiku-5-5");
    }

    [Fact]
    public async Task ARepositoryLightEffort_TurnsLightModelsOn_Spec061Req1_3()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        var template = new PipelineJobTemplate
        {
            Id = "t",
            Name = "api",
            IssueProviderId = "ip",
            RepoProviderId = "rp",
            AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Implementation] = new AgentRoute("p", "auto", "auto", LightEffort: "low"),
            },
        };
        using (var db = factory.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = RoutingTable.StorageKey,
                Value = """{"default":{"profileId":"p","model":"auto","effort":"auto"},"byTaskType":{}}""",
            });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity
            {
                Id = Guid.NewGuid(),
                ProjectId = Guid.NewGuid(),
                Name = "api",
                Configuration = JsonSerializer.Serialize(template, PipelineJsonOptions.Default),
            });
            await db.SaveChangesAsync();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        }

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored!.LightEnabled.Should().BeTrue();
        stored.FallbackEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task AByTaskTypeLightEffort_TurnsLightModelsOn_Spec061Req1_3()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        await SeedRoutingAsync(factory,
            """{"default":{"profileId":"p","model":"auto","effort":"auto"},"byTaskType":{"Implementation":{"profileId":"p","model":"auto","effort":"auto","lightEffort":"low"}}}""");

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        }

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored!.LightEnabled.Should().BeTrue();
        stored.FallbackEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task ARepositoryTemplateWithoutLightFields_LeavesLightModelsOff_Spec061Req1_3()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        await SeedRoutingAsync(factory,
            """{"default":{"profileId":"p","model":"auto","effort":"auto"},"byTaskType":{}}""",
            Template(new AgentRoute("p", "auto", "auto")));

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        }

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored!.LightEnabled.Should().BeFalse();
        stored.FallbackEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task RepositoryTemplates_ScanPastNonLightTemplate_Spec061Req1_3()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        await SeedRoutingAsync(factory,
            """{"default":{"profileId":"p","model":"auto","effort":"auto"},"byTaskType":{}}""",
            Template(new AgentRoute("p", "auto", "auto")),
            Template(new AgentRoute("p", "auto", "auto", LightEffort: "low")));

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        }

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored!.LightEnabled.Should().BeTrue();
        stored.FallbackEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task NoLightFields_LeavesLightModelsOff_Spec061Req1_3()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        using (var db = factory.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = RoutingTable.StorageKey,
                Value = """{"default":{"profileId":"p","model":"auto","effort":"auto"},"byTaskType":{}}""",
            });
            await db.SaveChangesAsync();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
            var row = await db.KeyValueStore.SingleAsync(kv => kv.Key == RoutingTable.StorageKey);
            row.Value.Should().Contain("\"lightEnabled\"");
        }

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored!.LightEnabled.Should().BeFalse();
        stored.FallbackEnabled.Should().BeFalse();
    }

    [Fact]
    public async Task ATableWithSwitches_IsNotChanged_Spec061Req1_3()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        const string original =
            """{"default":{"profileId":"p","model":"auto","effort":"auto","lightModel":"x"},"lightEnabled":false}""";
        using (var db = factory.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = RoutingTable.StorageKey, Value = original });
            await db.SaveChangesAsync();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeFalse();
        }

        using var check = factory.CreateDbContext();
        var row = await check.KeyValueStore.SingleAsync(kv => kv.Key == RoutingTable.StorageKey);
        row.Value.Should().Be(original);
    }

    [Fact]
    public async Task RunningTwice_ChangesNothingTheSecondTime()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        using (var db = factory.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = RoutingTable.StorageKey, Value = GlobalLightModel });
            await db.SaveChangesAsync();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeFalse();
        }
    }

    [Fact]
    public async Task NoRoutingRow_DoesNothing()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeFalse();
        }

        using var check = factory.CreateDbContext();
        (await check.KeyValueStore.AnyAsync(kv => kv.Key == RoutingTable.StorageKey)).Should().BeFalse();
    }

    [Fact]
    public async Task AnUnreadableTable_IsNotChanged()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        using (var db = factory.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = RoutingTable.StorageKey, Value = "{not json" });
            await db.SaveChangesAsync();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeFalse();
        }

        using var check = factory.CreateDbContext();
        var row = await check.KeyValueStore.SingleAsync(kv => kv.Key == RoutingTable.StorageKey);
        row.Value.Should().Be("{not json");
    }

    [Theory]
    [InlineData("   ")]
    [InlineData("null")]
    public async Task ABlankOrNullTable_IsNotChanged(string value)
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        await SeedRoutingAsync(factory, value);

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeFalse();
        }

        using var check = factory.CreateDbContext();
        (await check.KeyValueStore.SingleAsync(kv => kv.Key == RoutingTable.StorageKey)).Value.Should().Be(value);
    }

    [Fact]
    public async Task RunWithLockAsync_AcquiresTheMigrationLock_AndAppliesTheMove()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        await SeedRoutingAsync(factory, GlobalLightModel);
        var locks = new RecordingLockProvider();

        (await RoutingSwitchesMove.RunWithLockAsync(
            factory, locks, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        locks.Acquired.Should().Equal(DatabaseStartupService.MigrationLockKey);

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored!.LightEnabled.Should().BeTrue();
    }

    [Fact]
    public async Task TemplatesWithoutReadableConfiguration_AreSkipped()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        using (var db = factory.CreateDbContext())
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = RoutingTable.StorageKey,
                Value = """{"default":{"profileId":"p","model":"auto","effort":"auto"},"byTaskType":{}}""",
            });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity
            {
                Id = Guid.NewGuid(),
                ProjectId = Guid.NewGuid(),
                Name = "blank",
                Configuration = "   ",
            });
            db.PipelineJobTemplates.Add(new PipelineJobTemplateEntity
            {
                Id = Guid.NewGuid(),
                ProjectId = Guid.NewGuid(),
                Name = "bad",
                Configuration = "{not json",
            });
            await db.SaveChangesAsync();
        }

        using (var db = factory.CreateDbContext())
        {
            (await RoutingSwitchesMove.RunAsync(db, Serilog.Core.Logger.None, CancellationToken.None)).Should().BeTrue();
        }

        using var check = factory.CreateDbContext();
        var stored = await AgentRoutingStore.LoadAsync(check, CancellationToken.None);
        stored!.LightEnabled.Should().BeFalse();
    }

    [Fact]
    public void HasSwitches_AndWithoutSwitches_ReadTheRawJson()
    {
        RoutingSwitchesMove.HasSwitches("""{"LightEnabled":true}""").Should().BeTrue();
        RoutingSwitchesMove.HasSwitches("{}").Should().BeFalse();
        RoutingSwitchesMove.HasSwitches(null).Should().BeFalse();
        RoutingSwitchesMove.HasSwitches("{not json").Should().BeFalse();
        RoutingSwitchesMove.HasSwitches("[]").Should().BeFalse();

        var stripped = RoutingSwitchesMove.WithoutSwitches(
            """{"default":null,"lightEnabled":false,"fallbackEnabled":false}""");
        stripped.Should().NotContain("lightEnabled").And.NotContain("fallbackEnabled").And.Contain("default");

        RoutingSwitchesMove.WithoutSwitches("{not json").Should().Be("{not json");
        RoutingSwitchesMove.WithoutSwitches("[]").Should().Be("[]");
    }

    [Fact]
    public async Task NullArguments_AreRejected()
    {
        var factory = new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString());
        using var db = factory.CreateDbContext();
        await FluentActions.Awaiting(() => RoutingSwitchesMove.RunAsync(null!, Serilog.Core.Logger.None, CancellationToken.None))
            .Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() => RoutingSwitchesMove.RunAsync(db, null!, CancellationToken.None))
            .Should().ThrowAsync<ArgumentNullException>();
        await FluentActions.Awaiting(() =>
                RoutingSwitchesMove.RunWithLockAsync(null!, new AgentRoutingTestSupport.SemaphoreLockProvider(),
                    Serilog.Core.Logger.None, CancellationToken.None))
            .Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public void WithoutSwitches_Null_IsRejected()
    {
        FluentActions.Invoking(() => RoutingSwitchesMove.WithoutSwitches(null!))
            .Should().Throw<ArgumentNullException>();
    }

    private static async Task SeedRoutingAsync(
        AgentRoutingTestSupport.InMemoryFactory factory,
        string value,
        params PipelineJobTemplateEntity[] templates)
    {
        using var db = factory.CreateDbContext();
        db.KeyValueStore.Add(new KeyValueEntity { Key = RoutingTable.StorageKey, Value = value });
        db.PipelineJobTemplates.AddRange(templates);
        await db.SaveChangesAsync();
    }

    private static PipelineJobTemplateEntity Template(AgentRoute route) => new()
    {
        Id = Guid.NewGuid(),
        ProjectId = Guid.NewGuid(),
        Name = "api",
        Configuration = JsonSerializer.Serialize(new PipelineJobTemplate
        {
            Id = "t",
            Name = "api",
            IssueProviderId = "ip",
            RepoProviderId = "rp",
            AgentRoutes = new Dictionary<WorkItemTaskType, AgentRoute>
            {
                [WorkItemTaskType.Implementation] = route,
            },
        }, PipelineJsonOptions.Default),
    };

    private sealed class RecordingLockProvider : IDistributedLockProvider
    {
        public List<string> Acquired { get; } = [];

        public Task<IAsyncDisposable> AcquireAsync(string lockName, CancellationToken ct = default)
        {
            Acquired.Add(lockName);
            return Task.FromResult<IAsyncDisposable>(new Release());
        }

        private sealed class Release : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
