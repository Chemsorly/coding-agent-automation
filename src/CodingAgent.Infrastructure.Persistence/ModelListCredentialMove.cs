using System.Text.Json;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure;

/// <summary>
/// Spec 061 req 6.3: model lists stored before spec 061 are keyed by list key. Claude Code's list moves from
/// <c>agent-models:claude</c> to <c>agent-models:claude-subscription</c> and every stored list gets its
/// <see cref="AgentModelList.Credential"/>. Idempotent: a second run changes nothing. Runs at startup.
/// </summary>
public static class ModelListCredentialMove
{
    /// <summary>Takes <c>MigrationLockKey</c> and runs <see cref="RunAsync"/>. The startup entry point.</summary>
    /// <returns>How many lists changed.</returns>
    public static async Task<int> RunWithLockAsync(
        IDbContextFactory<PipelineDbContext> dbFactory,
        IDistributedLockProvider lockProvider,
        Serilog.ILogger logger,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(lockProvider);
        ArgumentNullException.ThrowIfNull(logger);

        await using var lockHandle = await lockProvider.AcquireAsync(DatabaseStartupService.MigrationLockKey, ct);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        return await RunAsync(db, logger, ct);
    }

    /// <summary>
    /// Keys the lists of <paramref name="db"/> and saves them, inside the caller's transaction when there is one. A list
    /// whose stored JSON cannot be read is left as it is.
    /// </summary>
    /// <returns>How many lists changed.</returns>
    public static async Task<int> RunAsync(PipelineDbContext db, Serilog.ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);

        var rows = await db.KeyValueStore.Where(kv => kv.Key.StartsWith(AgentModelList.KeyPrefix)).ToListAsync(ct);
        var keys = rows.Select(row => row.Key).ToHashSet(StringComparer.Ordinal);
        var changed = 0;
        foreach (var row in rows)
        {
            if (MoveRow(db, row, keys, logger))
                changed++;
        }

        if (changed > 0)
            await db.SaveChangesAsync(ct);
        return changed;
    }

    private static bool MoveRow(
        PipelineDbContext db, KeyValueEntity row, HashSet<string> keys, Serilog.ILogger logger)
    {
        AgentModelList? list;
        try
        {
            list = AgentModelListStore.Deserialize(row.Value);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            return false;
        }
        if (list is null || list.Credential is not null)
            return false;
        var listKey = AgentModelLists.ListKeyOfTool(list.Tool);
        if (listKey is null)
            return false;

        var moved = list with { Credential = listKey };
        var target = AgentModelList.KeyOf(listKey);
        if (row.Key == target)
        {
            row.Value = AgentModelListStore.Serialize(moved);
        }
        else
        {
            db.KeyValueStore.Remove(row);
            if (!keys.Contains(target))
            {
                db.KeyValueStore.Add(new KeyValueEntity { Key = target, Value = AgentModelListStore.Serialize(moved) });
                keys.Add(target);
            }
        }

        logger.Information("Model list move: {OldKey} → {NewKey} (credential {Credential})", row.Key, target, listKey);
        return true;
    }
}
