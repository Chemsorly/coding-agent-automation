using CodingAgent.Pipeline.Models;

namespace CodingAgent.Agent;

/// <summary>Spec 061 DD6: the same-image fallback of a job, and the Id of the agent config it replaces.</summary>
public sealed record InRunFallbackSetup(string MainConfigId, ProviderConfig Config)
{
    /// <summary>The setup of a pipeline job; null when the assignment carries no fallback config.</summary>
    public static InRunFallbackSetup? For(JobAssignmentMessage job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.FallbackAgentConfig is { } fallback ? new InRunFallbackSetup(job.AgentProviderConfigId, fallback) : null;
    }

    /// <summary>The setup of a consolidation job: the main config is the job's first agent config.</summary>
    public static InRunFallbackSetup? For(ConsolidationJobMessage job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return job.FallbackAgentConfig is { } fallback
            && job.ProviderConfigs.FirstOrDefault(c => c.Kind == ProviderKind.Agent) is { } main
                ? new InRunFallbackSetup(main.Id, fallback)
                : null;
    }
}
