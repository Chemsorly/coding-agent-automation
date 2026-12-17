using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api.IntegrationTests.Notifications;

/// <summary>Spec 059: <see cref="NotificationTemplateStore"/> keeps the global template overrides in one key-value entry.</summary>
public sealed class NotificationTemplateStoreTests
{
    private static Dictionary<string, NotificationTemplate> Templates(string title, string body) => new(StringComparer.Ordinal)
    {
        ["run.failed"] = new NotificationTemplate(title, body),
    };

    [Fact]
    public async Task GetAsync_NoRow_ReturnsEmpty()
    {
        var store = new NotificationTemplateStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));

        var templates = await store.GetAsync(CancellationToken.None);

        templates.Should().BeEmpty();
    }

    [Fact]
    public async Task SaveAsync_ThenGetAsync_RoundTrips()
    {
        var store = new NotificationTemplateStore(new AgentRoutingTestSupport.InMemoryFactory(Guid.NewGuid().ToString()));
        var saved = Templates("Run failed", "Failed for {{project}}");

        await store.SaveAsync(saved, CancellationToken.None);
        var loaded = await store.GetAsync(CancellationToken.None);

        loaded.Should().ContainKey("run.failed");
        loaded["run.failed"].Should().Be(new NotificationTemplate("Run failed", "Failed for {{project}}"));
    }

    [Fact]
    public async Task SaveAsync_Twice_KeepsOneRow()
    {
        var name = Guid.NewGuid().ToString();
        var store = new NotificationTemplateStore(new AgentRoutingTestSupport.InMemoryFactory(name));

        await store.SaveAsync(Templates("First", "Body one"), CancellationToken.None);
        await store.SaveAsync(Templates("Second", "Body two"), CancellationToken.None);

        var loaded = await store.GetAsync(CancellationToken.None);
        loaded["run.failed"].Should().Be(new NotificationTemplate("Second", "Body two"));
        await using var db = AgentRoutingTestSupport.InMemoryFactory.Create(name);
        (await db.KeyValueStore.CountAsync(kv => kv.Key == NotificationTemplateStore.StorageKey)).Should().Be(1);
    }

    [Fact]
    public void Serialize_WritesTemplatesObjectKeyedByKind()
    {
        var json = NotificationTemplateStore.Serialize(Templates("Run failed", "Failed for {{project}}"));

        using var document = JsonDocument.Parse(json);
        var templates = document.RootElement.GetProperty("templates");
        var runFailed = templates.GetProperty("run.failed");
        runFailed.GetProperty("title").GetString().Should().Be("Run failed");
        runFailed.GetProperty("body").GetString().Should().Be("Failed for {{project}}");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Deserialize_Blank_IsNull(string? json)
    {
        NotificationTemplateStore.Deserialize(json).Should().BeNull();
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"templates\":null}")]
    [InlineData("null")]
    public void Deserialize_WithoutTemplates_IsEmpty(string json)
    {
        NotificationTemplateStore.Deserialize(json).Should().BeEmpty();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task GetAsync_BlankValue_ReturnsEmpty(string? value)
    {
        var name = Guid.NewGuid().ToString();
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(name))
        {
            db.KeyValueStore.Add(new KeyValueEntity
            {
                Key = NotificationTemplateStore.StorageKey,
                Value = value,
            });
            await db.SaveChangesAsync();
        }

        var store = new NotificationTemplateStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        var templates = await store.GetAsync(CancellationToken.None);

        templates.Should().BeEmpty();
    }

    [Fact]
    public async Task StageAsync_DoesNotSaveUntilCallerSaves()
    {
        var name = Guid.NewGuid().ToString();
        await using (var db = AgentRoutingTestSupport.InMemoryFactory.Create(name))
        {
            await NotificationTemplateStore.StageAsync(db, Templates("Staged", "Body"), CancellationToken.None);
            await using (var other = AgentRoutingTestSupport.InMemoryFactory.Create(name))
            {
                (await other.KeyValueStore.CountAsync()).Should().Be(0);
            }

            await db.SaveChangesAsync(CancellationToken.None);
        }

        var store = new NotificationTemplateStore(new AgentRoutingTestSupport.InMemoryFactory(name));
        var loaded = await store.GetAsync(CancellationToken.None);
        loaded["run.failed"].Should().Be(new NotificationTemplate("Staged", "Body"));
    }
}
