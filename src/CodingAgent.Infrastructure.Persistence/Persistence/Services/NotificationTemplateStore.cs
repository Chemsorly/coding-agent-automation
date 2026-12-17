using System.Text.Json;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.Persistence.Services;

/// <summary>
/// Spec 059: the global notification template overrides, stored as one JSON entry
/// (<see cref="StorageKey"/>) in the <c>KeyValueStore</c> table. Only the settings endpoint and a config import
/// write it; saves replace all overrides (last write wins). Every read goes to the database (no cache), so a
/// save applies at the next delivery on every API replica.
/// </summary>
public sealed class NotificationTemplateStore(IDbContextFactory<PipelineDbContext> dbFactory) : INotificationTemplateStore
{
    /// <summary>The KeyValueStore key of the global template overrides.</summary>
    public const string StorageKey = "notification-templates";

    /// <summary>The stored document of global template overrides.</summary>
    public sealed record Document(IReadOnlyDictionary<string, NotificationTemplate> Templates);

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, NotificationTemplate>> GetAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await LoadAsync(db, ct);
    }

    /// <inheritdoc/>
    public async Task SaveAsync(IReadOnlyDictionary<string, NotificationTemplate> templates, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(templates);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await StageAsync(db, templates, ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>The template overrides stored in <paramref name="db"/>; empty when none are stored.</summary>
    public static async Task<IReadOnlyDictionary<string, NotificationTemplate>> LoadAsync(PipelineDbContext db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var entity = await db.KeyValueStore.AsNoTracking()
            .FirstOrDefaultAsync(kv => kv.Key == StorageKey, ct);
        return Deserialize(entity?.Value) ?? new Dictionary<string, NotificationTemplate>();
    }

    /// <summary>
    /// Adds or updates the entry on <paramref name="db"/> without saving, for callers that write inside their own
    /// transaction (a config import).
    /// </summary>
    public static async Task StageAsync(PipelineDbContext db, IReadOnlyDictionary<string, NotificationTemplate> templates, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(templates);
        var json = Serialize(templates);
        var entity = await db.KeyValueStore.FirstOrDefaultAsync(kv => kv.Key == StorageKey, ct);
        if (entity is null)
            db.KeyValueStore.Add(new KeyValueEntity { Key = StorageKey, Value = json });
        else
            entity.Value = json;
    }

    /// <summary>The JSON form of the template overrides.</summary>
    public static string Serialize(IReadOnlyDictionary<string, NotificationTemplate> templates)
    {
        ArgumentNullException.ThrowIfNull(templates);
        return JsonSerializer.Serialize(new Document(templates), PipelineJsonOptions.Default);
    }

    /// <summary>The template overrides in <paramref name="json"/>; null for null or blank input.</summary>
    public static IReadOnlyDictionary<string, NotificationTemplate>? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        var document = JsonSerializer.Deserialize<Document>(json, PipelineJsonOptions.Lenient);
        return document?.Templates ?? new Dictionary<string, NotificationTemplate>();
    }
}
