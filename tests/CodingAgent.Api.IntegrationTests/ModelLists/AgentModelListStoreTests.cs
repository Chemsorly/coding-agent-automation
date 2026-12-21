using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Models;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.ModelLists;

/// <summary>
/// Spec 058 DD1, req 1.1, 1.3, D11: <see cref="AgentModelListStore"/> keeps the latest update of each tool's list; a
/// failure keeps the previous list.
/// </summary>
public sealed class AgentModelListStoreTests
{
    private static readonly DateTimeOffset First = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Later = First.AddHours(2);

    private readonly string _db = Guid.NewGuid().ToString();
    private readonly List<LogEvent> _events = [];

    private AgentModelListStore Store() =>
        new(new AgentRoutingTestSupport.InMemoryFactory(_db), AgentRoutingTestSupport.Logger(_events));

    private static AgentModelEntry[] Entries(params string[] names) =>
        names.Select(n => new AgentModelEntry(n, n + " label")).ToArray();

    [Fact]
    public async Task SaveListAsync_ThenLoadAsync_RoundTripsTheList_Req1_1()
    {
        var store = Store();

        await store.SaveListAsync("claude", Entries("sonnet", "claude-sonnet-5-5"), "caa-models-1", First, CancellationToken.None);

        var list = await store.LoadAsync("claude", CancellationToken.None);
        list.Should().NotBeNull();
        list!.Tool.Should().Be("claude");
        list.Entries.Should().Equal(Entries("sonnet", "claude-sonnet-5-5"));
        list.UpdatedAt.Should().Be(First);
        list.JobName.Should().Be("caa-models-1");
        list.LastError.Should().BeNull();
    }

    [Fact]
    public async Task RecordFailureAsync_AfterASuccess_KeepsTheEntriesAndTheUpdateTime_D11()
    {
        var store = Store();
        await store.SaveListAsync("kiro", Entries("claude-sonnet-4.6"), "caa-models-1", First, CancellationToken.None);

        await store.RecordFailureAsync("kiro", "No answer", Later, CancellationToken.None);

        var list = await store.LoadAsync("kiro", CancellationToken.None);
        list!.Entries.Should().Equal(Entries("claude-sonnet-4.6"));
        list.UpdatedAt.Should().Be(First);
        list.JobName.Should().Be("caa-models-1");
        list.LastError.Should().Be("No answer");
        list.LastErrorAt.Should().Be(Later);
    }

    [Fact]
    public async Task SaveListAsync_AfterAFailure_KeepsTheLastError_DD1()
    {
        var store = Store();
        await store.RecordFailureAsync("kiro", "No answer", First, CancellationToken.None);

        await store.SaveListAsync("kiro", Entries("a"), "caa-models-2", Later, CancellationToken.None);

        var list = await store.LoadAsync("kiro", CancellationToken.None);
        list!.Entries.Should().Equal(Entries("a"));
        list.UpdatedAt.Should().Be(Later);
        list.LastError.Should().Be("No answer");
        list.LastErrorAt.Should().Be(First);
    }

    [Fact]
    public async Task RecordFailureAsync_WithoutAList_CreatesOneWithNoEntriesAndNoUpdateTime_DD1()
    {
        var store = Store();

        await store.RecordFailureAsync("opencode", "No OpenCode config in the pod", First, CancellationToken.None);

        var list = await store.LoadAsync("opencode", CancellationToken.None);
        list!.Entries.Should().BeEmpty();
        list.UpdatedAt.Should().BeNull();
        list.JobName.Should().BeNull();
        list.LastError.Should().Be("No OpenCode config in the pod");
    }

    [Fact]
    public async Task AnUnreadableEntry_IsNoList_AndLoggedAtWarning_Req1_3()
    {
        var store = Store();
        await store.SaveListAsync("claude", Entries("sonnet"), "caa-models-1", First, CancellationToken.None);
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db))
        {
            db.KeyValueStore.Add(new KeyValueEntity { Key = AgentModelList.KeyOf("kiro"), Value = "{not json" });
            await db.SaveChangesAsync();
        }

        (await store.LoadAsync("kiro", CancellationToken.None)).Should().BeNull();
        var all = await store.LoadAllAsync(CancellationToken.None);

        all.Select(l => l.Tool).Should().Equal("claude");
        _events.Should().Contain(e => e.Level == LogEventLevel.Warning
            && e.MessageTemplate.Text.StartsWith("Ignored the unreadable model list", StringComparison.Ordinal)
            && e.Properties["Key"].ToString() == "\"agent-models:kiro\"");
    }

    [Fact]
    public async Task LoadAllAsync_IgnoresOtherKeys_DD1()
    {
        AgentRoutingTestSupport.SeedRouting(new AgentRoutingTestSupport.InMemoryFactory(_db));
        var store = Store();
        await store.SaveListAsync("kiro", Entries("a"), "caa-models-1", First, CancellationToken.None);
        await store.SaveListAsync("claude", Entries("b"), "caa-models-2", First, CancellationToken.None);

        var all = await store.LoadAllAsync(CancellationToken.None);

        all.Select(l => l.Tool).Should().BeEquivalentTo(["kiro", "claude"]);
        _events.Should().NotContain(e => e.Level == LogEventLevel.Warning);
    }

    [Fact]
    public async Task SaveListAsync_ForAListKey_StoresTheToolAndTheCredential_Spec061Req6_1()
    {
        var store = Store();

        await store.SaveListAsync("claude-api-key", Entries("a"), "caa-models-1", First, CancellationToken.None);

        var list = await store.LoadAsync("claude-api-key", CancellationToken.None);
        list!.Tool.Should().Be("claude");
        list.Credential.Should().Be("claude-api-key");
        await using var db = AgentRoutingTestSupport.InMemoryFactory.Create(_db);
        db.KeyValueStore.Single(kv => kv.Key == "agent-models:claude-api-key").Should().NotBeNull();
    }

    [Fact]
    public async Task SaveListAsync_ForAToolId_KeepsTheShapeOfBeforeSpec061_Spec061Req6_3()
    {
        var store = Store();

        await store.SaveListAsync("claude", Entries("a"), "caa-models-1", First, CancellationToken.None);

        var list = await store.LoadAsync("claude", CancellationToken.None);
        list!.Tool.Should().Be("claude");
        list.Credential.Should().BeNull();
    }

    [Fact]
    public async Task RecordFailureAsync_ForAListKey_StoresTheToolAndTheCredential_Spec061Req6_1()
    {
        var store = Store();

        await store.RecordFailureAsync("claude-api-key", "No answer", First, CancellationToken.None);

        var list = await store.LoadAsync("claude-api-key", CancellationToken.None);
        list!.Tool.Should().Be("claude");
        list.Credential.Should().Be("claude-api-key");
        list.Entries.Should().BeEmpty();
        list.LastError.Should().Be("No answer");
    }

    [Fact]
    public void Deserialize_AListWithACredentialButNoTool_IsRead_Spec061Req6_1()
    {
        AgentModelListStore.Deserialize("""{"tool":"","entries":[],"credential":"kiro"}""")!.Credential.Should().Be("kiro");
        FluentActions.Invoking(() => AgentModelListStore.Deserialize("""{"tool":"","entries":[]}"""))
            .Should().Throw<JsonException>();
    }
}
