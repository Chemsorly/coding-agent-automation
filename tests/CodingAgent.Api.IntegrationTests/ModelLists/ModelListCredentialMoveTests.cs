using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Infrastructure;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.ModelLists;

/// <summary>Spec 061 req 6.3: the one-time move of model lists to their credential keys.</summary>
public sealed class ModelListCredentialMoveTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
    private readonly string _db = Guid.NewGuid().ToString();
    private readonly List<LogEvent> _events = [];

    private static string Json(string tool, string entry, string? credential = null) =>
        AgentModelListStore.Serialize(new AgentModelList(tool, [new AgentModelEntry(entry, null)], At, "caa-models-1", null, null, credential));

    [Fact]
    public async Task TheClaudeList_MovesToTheSubscriptionKey_Spec061Req6_3()
    {
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentModelList.KeyOf("claude"), Value = Json("claude", "sonnet") });
            await db.SaveChangesAsync();
        }

        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
            (await ModelListCredentialMove.RunAsync(db, AgentRoutingTestSupport.Logger(_events), CancellationToken.None)).Should().Be(1);

        await using var check = AgentRoutingTestSupport.InMemoryFactory.Create(_db);
        (await check.KeyValueStore.AnyAsync(kv => kv.Key == AgentModelList.KeyOf("claude"))).Should().BeFalse();
        var row = await check.KeyValueStore.SingleAsync(kv => kv.Key == "agent-models:claude-subscription");
        var list = AgentModelListStore.Deserialize(row.Value);
        list!.Tool.Should().Be("claude");
        list.Credential.Should().Be("claude-subscription");
        list.Entries.Select(e => e.Name).Should().Equal("sonnet");
        _events.Should().ContainSingle(e => e.Level == LogEventLevel.Information
            && e.MessageTemplate.Text == "Model list move: {OldKey} → {NewKey} (credential {Credential})");
    }

    [Fact]
    public async Task KiroAndOpenCodeLists_KeepTheirKey_AndGetTheirCredential_Spec061Req6_3()
    {
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentModelList.KeyOf("kiro"), Value = Json("kiro", "a") });
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentModelList.KeyOf("opencode"), Value = Json("opencode", "b") });
            await db.SaveChangesAsync();
        }

        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
            (await ModelListCredentialMove.RunAsync(db, AgentRoutingTestSupport.Logger(_events), CancellationToken.None)).Should().Be(2);

        await using var check = AgentRoutingTestSupport.InMemoryFactory.Create(_db);
        AgentModelListStore.Deserialize(check.KeyValueStore.Single(kv => kv.Key == "agent-models:kiro").Value)!.Credential.Should().Be("kiro");
        AgentModelListStore.Deserialize(check.KeyValueStore.Single(kv => kv.Key == "agent-models:opencode").Value)!.Credential.Should().Be("opencode");
        check.KeyValueStore.Select(kv => kv.Key).OrderBy(k => k).Should().Equal("agent-models:kiro", "agent-models:opencode");
    }

    [Fact]
    public async Task ASecondRun_ChangesNothing_Spec061Req6_3()
    {
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentModelList.KeyOf("claude"), Value = Json("claude", "sonnet") });
            await db.SaveChangesAsync();
        }

        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
            (await ModelListCredentialMove.RunAsync(db, AgentRoutingTestSupport.Logger(_events), CancellationToken.None)).Should().Be(1);

        var logged = _events.Count;
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
            (await ModelListCredentialMove.RunAsync(db, AgentRoutingTestSupport.Logger(_events), CancellationToken.None)).Should().Be(0);

        _events.Should().HaveCount(logged);
    }

    [Fact]
    public async Task AnExistingSubscriptionList_Wins_AndTheOldClaudeEntryGoes_Spec061Req6_3()
    {
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentModelList.KeyOf("claude"), Value = Json("claude", "old") });
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = "agent-models:claude-subscription",
                Value = Json("claude", "new", "claude-subscription"),
            });
            await db.SaveChangesAsync();
        }

        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
            await ModelListCredentialMove.RunAsync(db, AgentRoutingTestSupport.Logger(_events), CancellationToken.None);

        await using var check = AgentRoutingTestSupport.InMemoryFactory.Create(_db);
        var rows = await check.KeyValueStore.Where(kv => kv.Key.StartsWith(AgentModelList.KeyPrefix)).ToListAsync();
        rows.Should().ContainSingle();
        rows[0].Key.Should().Be("agent-models:claude-subscription");
        AgentModelListStore.Deserialize(rows[0].Value)!.Entries.Select(e => e.Name).Should().Equal("new");
    }

    [Fact]
    public async Task AnUnreadableList_IsLeftAsItIs_Spec061Req6_3()
    {
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentModelList.KeyOf("kiro"), Value = "{not json" });
            await db.SaveChangesAsync();
        }

        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
            (await ModelListCredentialMove.RunAsync(db, AgentRoutingTestSupport.Logger(_events), CancellationToken.None)).Should().Be(0);

        await using var check = AgentRoutingTestSupport.InMemoryFactory.Create(_db);
        check.KeyValueStore.Single(kv => kv.Key == "agent-models:kiro").Value.Should().Be("{not json");
    }
}
