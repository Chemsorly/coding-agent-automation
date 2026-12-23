namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Classifies why a work item failed, enabling targeted retry/alerting logic.
/// </summary>
public enum FailureReason
{
    /// <summary>Work item exceeded its configured timeout.</summary>
    Timeout,

    /// <summary>Infrastructure-level failure (K8s Job creation, pod scheduling, OOM).</summary>
    InfrastructureFailure,

    /// <summary>Agent reported an error during execution.</summary>
    AgentError,

    /// <summary>Token refresh failed, agent lost access to provider APIs.</summary>
    TokenRefreshFailure,

    /// <summary>Agent process exited with a non-zero exit code (SIGINT, OOM kill, crash).</summary>
    ExitCodeFailure,

    /// <summary>Quality gates still failed when the retries ended; run finalized as draft PR.</summary>
    QualityGateExhausted,

    /// <summary>Analysis gate rejected the issue (needs-refinement or won't-do). Not an agent error.</summary>
    GateRejected,

    /// <summary>
    /// Spec 056: the agent's credential could not be used (quota used up or login rejected). The credential was
    /// paused and the work queued again as a new work item; not an issue failure.
    /// </summary>
    ProviderUnavailable
}
