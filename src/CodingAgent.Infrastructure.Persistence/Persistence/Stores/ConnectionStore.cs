using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Infrastructure.Persistence.Stores;

/// <summary>
/// Spec 062: the writes of connections that must succeed or fail together, each in one <c>SaveChanges</c>. For the API,
/// whose configuration store has no cache to clear.
/// </summary>
public sealed class ConnectionStore(IDbContextFactory<PipelineDbContext> dbFactory) : IConnectionStore
{
    public async Task AddAsync(
        IReadOnlyList<ProviderConfig> connections, PipelineJobTemplate? template, string? templateProjectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connections);
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var connection in connections)
            db.ProviderConfigs.Add(PostgresConfigurationStore.NewProviderConfigEntity(ParseId(connection.Id, "connection"), connection));

        if (template is not null)
        {
            var projectId = ParseId(templateProjectId, "project");
            // No foreign key says this: a template of a missing project would drop out of every project.
            if (!await db.Projects.AnyAsync(p => p.Id == projectId, ct))
                throw new ArgumentException($"Project {templateProjectId} does not exist.");
            db.PipelineJobTemplates.Add(PostgresConfigurationStore.NewTemplateEntity(ParseId(template.Id, "template"), projectId, template));
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task SetOwnerAsync(IReadOnlyCollection<string> connectionIds, string? projectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connectionIds);
        var ids = connectionIds.Select(id => ParseId(id, "connection")).ToList();
        Guid? owner = projectId is null ? null : ParseId(projectId, "project");
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        foreach (var entity in await db.ProviderConfigs.Where(c => ids.Contains(c.Id)).ToListAsync(ct))
            entity.ProjectId = owner;
        await db.SaveChangesAsync(ct);
    }

    private static Guid ParseId(string? id, string what) =>
        Guid.TryParse(id, out var guid) ? guid : throw new ArgumentException($"Invalid {what} ID: {id}");
}
