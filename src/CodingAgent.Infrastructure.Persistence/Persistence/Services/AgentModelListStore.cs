using System.Text.Json;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.Persistence.Services;

/// <summary>
/// Spec 058 DD1, req 1.1, 1.3, 1.6: one JSON entry per list key in the
/// <c>KeyValueStore</c> table (key <c>agent-models:&lt;list key&gt;</c>, <see cref="AgentModelList.KeyOf"/>). Only the
/// model list update writes it, one update per list key at a time (its advisory lock). Every read goes to the database (no
/// cache). An unreadable entry counts as no list and is logged at Warning. Not part of the config export or import
/// (D10): both name their keys explicitly.
/// </summary>
public sealed class AgentModelListStore
{
    private readonly IDbContextFactory<PipelineDbContext> _dbFactory;
    private readonly Serilog.ILogger _log;

    public AgentModelListStore(IDbContextFactory<PipelineDbContext> dbFactory, Serilog.ILogger log)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        ArgumentNullException.ThrowIfNull(log);
        _dbFactory = dbFactory;
        _log = log.ForContext<AgentModelListStore>();
    }

    /// <summary>Every readable stored list.</summary>
    public async Task<IReadOnlyList<AgentModelList>> LoadAllAsync(CancellationToken ct)
    {
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var rows = await db.KeyValueStore.AsNoTracking()
            .Where(kv => kv.Key.StartsWith(AgentModelList.KeyPrefix))
            .OrderBy(kv => kv.Key)
            .ToListAsync(ct);
        return rows.Select(Read).OfType<AgentModelList>().ToList();
    }

    /// <summary>The stored list of <paramref name="listKey"/>, or null when there is none or it is unreadable.</summary>
    public async Task<AgentModelList?> LoadAsync(string listKey, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listKey);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var row = await db.KeyValueStore.AsNoTracking().FirstOrDefaultAsync(kv => kv.Key == AgentModelList.KeyOf(listKey), ct);
        return row is null ? null : Read(row);
    }

    /// <summary>
    /// A successful update of <paramref name="listKey"/>: replaces the entries, sets <see cref="AgentModelList.UpdatedAt"/> and
    /// <see cref="AgentModelList.JobName"/>, keeps the last error. Creates the entry when missing.
    /// </summary>
    public Task SaveListAsync(
        string listKey, IReadOnlyList<AgentModelEntry> entries, string jobName, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(entries);
        return WriteAsync(listKey, existing => existing is null
            ? new AgentModelList(ToolOf(listKey), entries, at, jobName, null, null, CredentialOf(listKey))
            : existing with { Entries = entries, UpdatedAt = at, JobName = jobName, Credential = existing.Credential ?? CredentialOf(listKey) }, ct);
    }

    /// <summary>
    /// A failed update of <paramref name="listKey"/> (D11): keeps the entries and <see cref="AgentModelList.UpdatedAt"/>, sets the last error.
    /// Creates the entry (no entries, no update time) when missing.
    /// </summary>
    public Task RecordFailureAsync(string listKey, string error, DateTimeOffset at, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(error);
        return WriteAsync(listKey, existing => existing is null
            ? new AgentModelList(ToolOf(listKey), [], null, null, error, at, CredentialOf(listKey))
            : existing with { LastError = error, LastErrorAt = at, Credential = existing.Credential ?? CredentialOf(listKey) }, ct);
    }

    public static string Serialize(AgentModelList list) => JsonSerializer.Serialize(list, PipelineJsonOptions.Default);

    /// <summary>The list in <paramref name="json"/>; null for null or blank input. Throws <see cref="JsonException"/>.</summary>
    public static AgentModelList? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return null;
        var list = JsonSerializer.Deserialize<AgentModelList>(json, PipelineJsonOptions.Lenient);
        if (list is null || (string.IsNullOrWhiteSpace(list.Tool) && string.IsNullOrWhiteSpace(list.Credential)))
            throw new JsonException("The model list names no tool");
        return list.Entries is null ? list with { Entries = [] } : list;
    }

    private async Task WriteAsync(string listKey, Func<AgentModelList?, AgentModelList> change, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listKey);
        await using var db = await _dbFactory.CreateDbContextAsync(ct);
        var key = AgentModelList.KeyOf(listKey);
        var entity = await db.KeyValueStore.FirstOrDefaultAsync(kv => kv.Key == key, ct);
        var json = Serialize(change(entity is null ? null : Read(entity)));
        if (entity is null)
            db.KeyValueStore.Add(new KeyValueEntity { Key = key, Value = json });
        else
            entity.Value = json;
        await db.SaveChangesAsync(ct);
    }

    private static string ToolOf(string listKey) => AgentModelLists.ToolOfListKey(listKey) ?? listKey;

    private static string? CredentialOf(string listKey) => AgentCredentials.IsKnown(listKey) ? listKey : null;

    private AgentModelList? Read(KeyValueEntity row)
    {
        try
        {
            return Deserialize(row.Value);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            _log.Warning(ex, "Ignored the unreadable model list {Key}: {Error}", row.Key, ex.GetType().Name);
            return null;
        }
    }
}
