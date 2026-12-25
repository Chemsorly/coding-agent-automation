using CodingAgent.Contracts.Auth;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Api.Dispatch;

/// <summary>
/// Spec 062 DD3, "Old work": something that still knows the connections of a repository from before a move or a change of
/// owner (a re-dispatch, a loop cycle that read its data before, a job queued again) must not use them any more. Reads
/// through the store interfaces, so it sees the same rows as the save that moved them.
/// <para>
/// A refusal writes nothing to the tracker, no label either: the tracker may be another team's now, whose loop would
/// start a run on a queue label.
/// </para>
/// </summary>
internal sealed class JobConnectionCheck(IProjectStore projects, IProviderConfigStore connections, ConnectionLog log)
{
    /// <summary>What the user reads, and the text of the 422.</summary>
    public const string RefusalText = "The repository or one of its connections is no longer in this project.";

    /// <summary>
    /// Whether <paramref name="job"/> must not be created. With a project: templates name its repository, but none of that
    /// project does (a repository can have a template in two projects while one of them is disabled). Any job: it names a
    /// connection that another project owns; without a project it may name no owned one. A missing connection is not
    /// judged here. A brain review works on its brain only.
    /// </summary>
    public Task<bool> IsRefusedAsync(JobDistributionRequest job, CancellationToken ct) => IsRefusedAsync(
        new JobScope(
            job.IssueIdentifier.Value, job.ProjectId?.ToString(), JobConnections.IsBrainReview(job) ? null : job.RepoProviderConfigId,
            JobConnections.Of(job)),
        mustBeInProject: false, ct);

    /// <summary>
    /// The same for a request of a user, before anything is prepared or changed. With <paramref name="mustBeInProject"/> the
    /// project must still have a template on the repository: after a "Remove" none names it at all, and an old run could
    /// otherwise start an agent with its push key.
    /// </summary>
    public async Task<bool> IsRefusedAsync(JobScope job, bool mustBeInProject, CancellationToken ct)
    {
        string reason;
        if (await RepositoryLeftAsync(job, mustBeInProject, ct))
            reason = ConnectionLog.RepositoryInAnotherProject;
        else if (await NamesAForeignConnectionAsync(job, ct))
            reason = ConnectionLog.ConnectionOfAnotherProject;
        else
            return false;
        log.WorkItemRefused(reason, job.IssueIdentifier, ProjectIds.Normalize(job.ProjectId));
        return true;
    }

    private async Task<bool> RepositoryLeftAsync(JobScope job, bool mustBeInProject, CancellationToken ct)
    {
        if (ProjectIds.Normalize(job.ProjectId) is null || string.IsNullOrEmpty(job.RepositoryId))
            return false;
        var onRepository = (await projects.LoadAllTemplatesAsync(ct))
            .Where(t => string.Equals(t.RepoProviderId, job.RepositoryId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (onRepository.Count == 0)
            return mustBeInProject;
        var inProject = (await projects.LoadProjectsAsync(ct))
            .FirstOrDefault(p => ConnectionUseRules.SameProject(p.Id, job.ProjectId))?.TemplateIds ?? [];
        return !onRepository.Any(t => inProject.Contains(t.Id, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<bool> NamesAForeignConnectionAsync(JobScope job, CancellationToken ct)
    {
        foreach (var kind in new[] { ProviderKind.Repository, ProviderKind.Issue, ProviderKind.Pipeline })
        {
            var foreign = (await connections.LoadProviderConfigsAsync(kind, ct))
                .Where(c => c.OwnerProjectId is not null && !ConnectionUseRules.IsOwnedBy(c, job.ProjectId));
            if (foreign.Any(c => job.ConnectionIds.Contains(c.Id, StringComparer.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}

/// <summary>What the check needs of a job: its project, its repository (null for a brain review) and all connections it names.</summary>
internal sealed record JobScope(string IssueIdentifier, string? ProjectId, string? RepositoryId, IReadOnlyList<string> ConnectionIds)
{
    public static JobScope For(string issueIdentifier, string? projectId, string? repositoryId, params string?[] otherConnections) => new(
        issueIdentifier, projectId, repositoryId, [.. otherConnections.Append(repositoryId).OfType<string>().Where(id => id.Length > 0)]);
}
