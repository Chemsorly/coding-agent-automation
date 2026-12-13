using System.Text.Json;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Web.TestUtilities;

/// <summary>
/// Seeds <see cref="ProjectEntity"/> rows for tests that need a project configuration.
/// </summary>
public static class ProjectTestData
{
    /// <summary>
    /// Seeds an enabled project whose Settings JSON carries <paramref name="secrets"/> under the
    /// PascalCase <c>Secrets</c> object that <c>DispatchLifecycleService.LoadProjectSecretsAsync</c>
    /// reads.
    /// </summary>
    public static Task<Guid> SeedProjectWithSecretsAsync(
        IDbContextFactory<PipelineDbContext> dbFactory,
        IReadOnlyDictionary<string, string> secrets,
        CancellationToken ct = default)
        => SeedProjectAsync(dbFactory, JsonSerializer.Serialize(new { Secrets = secrets }), ct);

    /// <summary>
    /// Seeds an enabled project with the given raw Settings JSON (null for a project with no settings).
    /// </summary>
    public static async Task<Guid> SeedProjectAsync(
        IDbContextFactory<PipelineDbContext> dbFactory,
        string? settingsJson,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(dbFactory);
        var projectId = Guid.NewGuid();
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        db.Projects.Add(new ProjectEntity
        {
            Id = projectId,
            Name = "Test Project",
            Enabled = true,
            Settings = settingsJson
        });
        await db.SaveChangesAsync(ct);
        return projectId;
    }
}
