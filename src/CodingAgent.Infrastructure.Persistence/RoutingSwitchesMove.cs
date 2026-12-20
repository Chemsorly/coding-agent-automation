using System.Text.Json;
using System.Text.Json.Nodes;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure;

/// <summary>
/// Spec 061 req 1.3: a routing table stored before spec 061 has no switches. LightEnabled becomes true
/// when any global or repository row has a light model or light effort, FallbackEnabled false, so no deployment
/// changes behaviour on upgrade. Idempotent by the presence of the lightEnabled property. Runs at startup and inside a
/// config import's transaction.
/// </summary>
public static class RoutingSwitchesMove
{
    public const string LightEnabledProperty = "lightEnabled";
    public const string FallbackEnabledProperty = "fallbackEnabled";

    private static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    /// <summary>Takes <c>MigrationLockKey</c> and runs <see cref="RunAsync"/>. The startup entry point.</summary>
    public static async Task<bool> RunWithLockAsync(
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
    /// Sets the routing switches of a table stored before spec 061 and saves it, inside the caller's transaction when
    /// there is one. A table that has the switches, cannot be read or is missing is left as it is.
    /// </summary>
    /// <returns>True when the stored table was changed.</returns>
    public static async Task<bool> RunAsync(PipelineDbContext db, Serilog.ILogger logger, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(logger);

        var row = await db.KeyValueStore.FirstOrDefaultAsync(kv => kv.Key == AgentRouting.StorageKey, ct);
        if (row is null || HasSwitches(row.Value))
            return false;

        AgentRouting? routing;
        try
        {
            routing = AgentRoutingStore.Deserialize(row.Value);
        }
        catch (JsonException)
        {
            return false;
        }
        if (routing is null)
            return false;

        var lightEnabled = HasLight(routing.Default)
            || (routing.ByTaskType?.Values.Any(HasLight) ?? false)
            || await AnyTemplateHasLightAsync(db, ct);

        row.Value = AgentRoutingStore.Serialize(routing with { LightEnabled = lightEnabled, FallbackEnabled = false });
        await db.SaveChangesAsync(ct);
        logger.Information(
            "Routing switches set: light models {LightEnabled}, fallback routes {FallbackEnabled}",
            lightEnabled, false);
        return true;
    }

    private static async Task<bool> AnyTemplateHasLightAsync(PipelineDbContext db, CancellationToken ct)
    {
        var configurations = await db.PipelineJobTemplates.AsNoTracking()
            .Select(t => t.Configuration)
            .ToListAsync(ct);
        foreach (var configuration in configurations)
        {
            if (string.IsNullOrWhiteSpace(configuration))
                continue;
            PipelineJobTemplate? template;
            try
            {
                template = JsonSerializer.Deserialize<PipelineJobTemplate>(configuration, PipelineJsonOptions.Lenient);
            }
            catch (JsonException)
            {
                continue;
            }
            if (template?.AgentRoutes?.Values.Any(HasLight) == true)
                return true;
        }
        return false;
    }

    private static bool HasLight(AgentRoute? route) =>
        route is not null
        && (!string.IsNullOrWhiteSpace(route.LightModel) || !string.IsNullOrWhiteSpace(route.LightEffort));

    /// <summary>True when <paramref name="json"/> is a JSON object with a <c>lightEnabled</c> property (any case).</summary>
    public static bool HasSwitches(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
            return false;
        JsonNode? node;
        try
        {
            // NOTE [WARNING] Review asked for `using var node = JsonNode.Parse(json)` to release a pooled
            // JsonDocument buffer, but on net11 JsonNode implements no interfaces (not IDisposable), so a
            // using statement fails to compile with CS1674.
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return false;
        }
        return node is JsonObject obj
            && obj.Any(p => string.Equals(p.Key, LightEnabledProperty, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Removes the switch properties from a routing table's JSON; unreadable or non-object input is returned unchanged.</summary>
    public static string WithoutSwitches(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        JsonNode? node;
        try
        {
            // NOTE [WARNING] JsonNode is not IDisposable on net11; see HasSwitches.
            node = JsonNode.Parse(json);
        }
        catch (JsonException)
        {
            return json;
        }
        if (node is not JsonObject obj)
            return json;

        // A JsonObject cannot be changed while it is enumerated.
        var names = obj.Select(p => p.Key)
            .Where(k => string.Equals(k, LightEnabledProperty, StringComparison.OrdinalIgnoreCase)
                     || string.Equals(k, FallbackEnabledProperty, StringComparison.OrdinalIgnoreCase))
            .ToList();
        foreach (var name in names)
            obj.Remove(name);
        return obj.ToJsonString(Indented);
    }
}
