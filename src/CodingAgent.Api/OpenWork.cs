using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.EntityFrameworkCore;

namespace CodingAgent.Api;

/// <summary>Which stored connections a job names.</summary>
internal static class JobConnections
{
    public static bool IsBrainReview(JobDistributionRequest job) =>
        job is { TaskType: WorkItemTaskType.Consolidation, ConsolidationRunType: ConsolidationRunType.BrainConsolidation };

    /// <summary>
    /// The connection IDs <paramref name="job"/> runs with. A brain review works on the brain only: it carries the ID of a
    /// repository because the token refresh refuses an empty one, but gets no connection to it and no token. The repositories
    /// a triage or a project epic lists do not count: that list is rebuilt when the job is claimed.
    /// </summary>
    public static IReadOnlyList<string> Of(JobDistributionRequest job)
    {
        string?[] ids = IsBrainReview(job)
            ? [job.BrainProviderConfigId]
            : [job.RepoProviderConfigId, job.IssueProviderConfigId, job.BrainProviderConfigId, job.PipelineProviderConfigId];
        return ids.OfType<string>().Where(id => id.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}

/// <summary>One queued or running job, as its payload names its project and connections.</summary>
internal sealed record OpenJob(string? ProjectId, bool IsBrainReview, IReadOnlyList<string> ConnectionIds)
{
    public bool Names(string connectionId) => ConnectionIds.Contains(connectionId, StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// The queued and running jobs, and which changes of connections they forbid (spec 062 DD3): a running job reads its
/// stored connections each time it renews its token, so a connection must not go away or change hands under it.
/// </summary>
internal sealed record OpenWork(IReadOnlyList<OpenJob> Jobs)
{
    /// <summary>Why <paramref name="connection"/> cannot be deleted now, or null.</summary>
    public string? DeleteRefusal(ProviderConfig connection) => Refusal(connection, _ => true);

    /// <summary>
    /// Why <paramref name="connection"/> cannot change its owner now, or null. To a project: a job of another project, or of
    /// none, uses it. To global (null): a review of the brain that belongs to a project would run with that project's tools.
    /// </summary>
    public string? OwnerRefusal(ProviderConfig connection, string? newOwnerId) => newOwnerId is null
        ? Refusal(connection, job => job.IsBrainReview && job.ProjectId is not null)
        : Refusal(connection, job => !ConnectionUseRules.SameProject(job.ProjectId, newOwnerId));

    /// <summary>
    /// Why the repository on these connections cannot leave <paramref name="sourceProjectId"/> now, or null: a job of that
    /// project, or of one that no longer exists, would run on with the old project's settings.
    /// </summary>
    public string? MoveRefusal(IEnumerable<ProviderConfig> connections, string sourceProjectId, IReadOnlyList<PipelineProject> projects)
    {
        bool StaysBehind(OpenJob job) => job.ProjectId is { } id
            && (ConnectionUseRules.SameProject(id, sourceProjectId) || !projects.Any(p => ConnectionUseRules.SameProject(p.Id, id)));
        return connections.Select(c => Refusal(c, StaysBehind)).FirstOrDefault(refusal => refusal is not null);
    }

    private string? Refusal(ProviderConfig connection, Func<OpenJob, bool> blocks) =>
        Jobs.Count(job => job.Names(connection.Id) && blocks(job)) switch
        {
            0 => null,
            1 => $"\"{connection.DisplayName}\" is used by 1 queued or running job. Switch the repository off, then cancel it or wait until it has ended.",
            var n => $"\"{connection.DisplayName}\" is used by {n} queued or running jobs. Switch the repository off, then cancel them or wait until they have ended.",
        };
}

/// <summary>Reads the open work from the payloads: the project column is emptied when a project is deleted.</summary>
internal sealed class OpenWorkReader(IDbContextFactory<PipelineDbContext> dbFactory)
{
    public async Task<OpenWork> ReadAsync(CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var active = PipelineConstants.ActiveWorkItemStatuses;
        var payloads = await db.WorkItems.AsNoTracking().Where(w => active.Contains(w.Status)).Select(w => w.Payload).ToListAsync(ct);
        return new OpenWork(payloads
            .Select(payload => WorkItemPayload.TryDeserialize(payload, out var job) ? job : null)
            .OfType<JobDistributionRequest>()
            .Select(job => new OpenJob(job.ProjectId?.ToString(), JobConnections.IsBrainReview(job), JobConnections.Of(job)))
            .ToList());
    }
}
