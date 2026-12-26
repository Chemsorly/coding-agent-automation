using k8s.Models;

namespace CodingAgent.Kubernetes;

/// <summary>
/// The credential PVCs (<see cref="DispatchServiceOptions.KiroPvcPool"/>) that agent Jobs hold. A pool PVC is
/// ReadWriteOnce: while an agent Job that mounts it has not ended, a pod of another Job that mounts it cannot
/// start. Pipeline, consolidation, triage and chat Jobs all mount it the same way (<see cref="JobSpecBuilder"/>),
/// so the Jobs themselves tell every dispatch path which PVCs are taken, whichever path created them. Spec 058 DD14:
/// Kiro model-fetch Jobs mount one too, so their PVCs count as held as well; they are listed with their own selector
/// (<see cref="ModelFetchSelector"/>) and are never counted as running agents.
/// </summary>
public static class AgentJobPvcs
{
    /// <summary>The label selector of every agent Job (<see cref="JobSpecBuilder"/>).</summary>
    public const string AgentJobSelector = "app.kubernetes.io/component=agent-job";

    /// <summary>Spec 058 DD14: the label selector of the model-fetch Jobs (<c>ModelFetchJobService</c>).</summary>
    public const string ModelFetchSelector = "app.kubernetes.io/component=model-fetch";

    /// <summary>
    /// Lists the PVCs that the agent Jobs and the model-fetch Jobs of <paramref name="ns"/> that have not ended mount.
    /// </summary>
    public static async Task<IReadOnlySet<string>> ListHeldAsync(IKubernetesJobClient client, string ns, CancellationToken ct)
    {
        var jobs = await client.ListJobsAsync(ns, AgentJobSelector, ct);
        var fetchJobs = await client.ListJobsAsync(ns, ModelFetchSelector, ct);
        return HeldBy((jobs?.Items ?? []).Concat(fetchJobs?.Items ?? []));
    }

    /// <summary>The PVCs that the pod template of <paramref name="job"/> mounts, whether or not the Job has ended.</summary>
    public static IEnumerable<string> MountedBy(V1Job job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return (job.Spec?.Template?.Spec?.Volumes ?? [])
            .Select(v => v.PersistentVolumeClaim?.ClaimName)
            .OfType<string>();
    }

    /// <summary>The PVCs that the Jobs in <paramref name="jobs"/> that have not ended mount.</summary>
    internal static HashSet<string> HeldBy(IEnumerable<V1Job> jobs) =>
        jobs.Where(j => !KubernetesJobConditions.IsTerminal(j))
            .SelectMany(MountedBy)
            .ToHashSet(StringComparer.Ordinal);
}
