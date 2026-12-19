using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Groups all parameters needed by <see cref="Services.QualityGateExecutor.ProceedToQualityGatesAsync"/>
/// into a single context object.
/// </summary>
public sealed record QualityGateContext : PipelineContextBase
{
    public required IRepositoryProvider RepoProvider { get; init; }
    public IPipelineProvider? PipelineProvider { get; init; }

    /// <summary>
    /// The resolved Quality Gate Configurations for this job.
    /// When non-empty, the new multi-QGC ValidateAsync overload is used.
    /// </summary>
    public IReadOnlyList<QualityGateConfiguration> QualityGateConfigs { get; init; } = [];

    /// <summary>
    /// True if quality gate configurations existed in the system at dispatch time.
    /// Normalized across both execution paths: on the orchestrator path, reflects whether
    /// the config store contains any QGCs; on the agent path, always true (pre-resolved
    /// configs imply QGCs were configured). Used to distinguish "no QGCs configured"
    /// (pre-migration) from "none matched this job's labels".
    /// </summary>
    public bool QgcsConfiguredAtDispatch { get; init; }

    /// <summary>
    /// The issue detail for the current run. Used by failure feedback to include
    /// issue context in the feedback prompt. May be null if issue was not fetched.
    /// </summary>
    public IssueDetail? Issue { get; init; }

    /// <summary>
    /// Pre-formatted issue reference string (e.g., "#42", "PROJ-123").
    /// Used in commit messages and PR bodies. Falls back to <c>#{IssueIdentifier}</c> when null.
    /// </summary>
    public string? IssueReference { get; init; }

    /// <summary>
    /// Project secrets to inject into the child agent process via
    /// <see cref="AgentRequest.EnvironmentVariables"/>. Populated from
    /// <see cref="PipelineStepContext.InjectedSecrets"/> by <see cref="Steps.RunQualityGatesStep"/>.
    /// Null when no secrets were configured for this pipeline run.
    /// </summary>
    public IReadOnlyDictionary<string, string>? InjectedSecrets { get; init; }

    /// <summary>
    /// Action to report a pipeline run event (CI retrigger, CI wait, agent stall) to the API.
    /// When non-null, called by <see cref="Services.CiPollingCoordinator"/> and related services
    /// so metrics are recorded server-side, avoiding the first-increment Prometheus gap in agent pods.
    /// Null in contexts where no server-side reporting is wired (e.g., tests).
    /// </summary>
    public Action<PipelineRunEventReport>? ReportPipelineRunEvent { get; init; }

    /// <summary>Reviews the changes made since the code review; true when it changed code. Null: no review of fixes.</summary>
    public Func<CancellationToken, Task<bool>>? ReviewChangesSinceReview { get; init; }

    /// <summary>
    /// Spec 056 DD14: the category of the fix-agent result that aborted the retry loop (a permanent provider failure),
    /// and the provider's text. Set by the loop; null while it has not aborted.
    /// </summary>
    public AgentErrorCategory? AbortCategory { get; set; }

    /// <summary>The provider's text of <see cref="AbortCategory"/>.</summary>
    public string? AbortDetail { get; set; }
}
