using System.Text.Json;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models.Notifications;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.Persistence.Services;

/// <summary>
/// Spec 059: the last delivery of each notification destination, one JSON entry per destination in the
/// <c>KeyValueStore</c> table (key <c>notification-delivery:&lt;destinationKey&gt;</c>). Each write touches
/// only its own key. Runtime data: not part of the config export or import.
/// </summary>
public sealed class NotificationDeliveryStatusStore(IDbContextFactory<PipelineDbContext> dbFactory) : INotificationDeliveryStatusStore
{
    /// <summary>The prefix of every last-delivery entry's key.</summary>
    public const string KeyPrefix = "notification-delivery:";

    /// <summary>The maximum stored length of an error text.</summary>
    public const int MaxErrorLength = 300;

    /// <summary>The KeyValueStore key of a destination key, e.g. "notification-delivery:global:ops".</summary>
    public static string StorageKeyOf(string destinationKey) => KeyPrefix + destinationKey;

    /// <summary>The start of every KeyValueStore key of one project's destinations (used when the project is deleted).</summary>
    public static string ProjectKeyPrefix(Guid projectId) => $"{KeyPrefix}project:{projectId:D}:";

    /// <summary>The stored JSON value of one entry.</summary>
    public sealed record StoredValue(DateTimeOffset AttemptedAt, string Outcome, int? StatusCode, string? Error, DateTimeOffset? LastDeliveredAt);

    /// <summary>The JSON form of <paramref name="value"/>.</summary>
    public static string Serialize(StoredValue value) => JsonSerializer.Serialize(value, PipelineJsonOptions.Default);

    /// <summary>
    /// The value in <paramref name="json"/>; null for null or blank input. Does NOT catch <see cref="JsonException"/>:
    /// this class reads through <see cref="DeserializeOrNull"/>.
    /// </summary>
    public static StoredValue? Deserialize(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? null
            : JsonSerializer.Deserialize<StoredValue>(json, PipelineJsonOptions.Lenient);

    /// <inheritdoc/>
    public async Task UpsertAsync(NotificationDeliveryResult result, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(result);
        try
        {
            await WriteAsync(result, ct);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException || PostgresErrorClassifier.IsUniqueViolation(ex))
        {
            // Another replica wrote the same key at the same moment; retry once with a fresh context.
            await WriteAsync(result, ct);
        }
    }

    private async Task WriteAsync(NotificationDeliveryResult result, CancellationToken ct)
    {
        var key = StorageKeyOf(result.Key);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var row = await db.KeyValueStore.FirstOrDefaultAsync(kv => kv.Key == key, ct);

        var attemptedAt = result.AttemptedAt.ToUniversalTime();
        // An unreadable entry is overwritten.
        // NOTE [WARNING]: tests/CodingAgent.Api.IntegrationTests/Notifications/NotificationDeliveryStatusStoreTests.cs:118
        // — UpsertAsync_UnreadableStoredValue_IsOverwritten upserts Delivered, and WriteAsync now reads the stored
        // value only for other outcomes, so the test no longer covers the unreadable-entry read on the write path:
        // replacing DeserializeOrNull(row?.Value) with Deserialize(row?.Value) there (a "{not json" row plus a Failed
        // result would then throw JsonException) leaves all 204 Notifications integration tests green; the fix is a
        // Failed-outcome case, but the issue forbids test changes, so record it in the PR description or a follow-up
        // instead of editing tests here.
        var lastDeliveredAt = result.Outcome == NotificationOutcomes.Delivered
            ? attemptedAt
            : DeserializeOrNull(row?.Value)?.LastDeliveredAt;
        var json = Serialize(new StoredValue(
            attemptedAt,
            result.Outcome,
            result.StatusCode,
            result.Error is null ? null : NotificationTemplateRenderer.Cut(result.Error, MaxErrorLength),
            lastDeliveredAt));

        if (row is null)
            db.KeyValueStore.Add(new KeyValueEntity { Key = key, Value = json });
        else
            row.Value = json;

        await db.SaveChangesAsync(ct);
    }

    /// <summary>The value in <paramref name="json"/>; null when it is blank or unreadable.</summary>
    private static StoredValue? DeserializeOrNull(string? json)
    {
        try
        {
            return Deserialize(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<NotificationDeliveryRecord>> GetAsync(IReadOnlyCollection<string> destinationKeys, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(destinationKeys);
        if (destinationKeys.Count == 0)
            return [];

        var keys = destinationKeys.Select(StorageKeyOf).ToList();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var rows = await db.KeyValueStore.AsNoTracking()
            .Where(kv => keys.Contains(kv.Key))
            .ToListAsync(ct);

        var records = new List<NotificationDeliveryRecord>(rows.Count);
        foreach (var row in rows)
        {
            // A blank or unreadable row is left out.
            if (DeserializeOrNull(row.Value) is not { } value)
                continue;

            records.Add(new NotificationDeliveryRecord(
                row.Key[KeyPrefix.Length..],
                value.AttemptedAt,
                value.Outcome,
                value.StatusCode,
                value.Error,
                value.LastDeliveredAt));
        }

        return records;
    }
}
