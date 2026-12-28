using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Groups the 10 parameters of <see cref="Interfaces.IDispatchOrchestrationService.PrepareDistributionRequestAsync"/>
/// into a single parameter object to satisfy S107.
/// </summary>
public sealed record ImplementationDispatchOrchestrationRequest
{
    /// <summary>The issue to dispatch.</summary>
    public required IssueIdentifier IssueIdentifier { get; init; }

    /// <summary>Issue provider config ID.</summary>
    public required ProviderConfigId IssueProviderId { get; init; }

    /// <summary>Repository provider config ID.</summary>
    public required ProviderConfigId RepoProviderId { get; init; }

    /// <summary>Optional brain provider config ID.</summary>
    public string? BrainProviderId { get; init; }

    /// <summary>Optional pipeline provider config ID.</summary>
    public string? PipelineProviderId { get; init; }

    /// <summary>Who initiated the dispatch.</summary>
    public required string InitiatedBy { get; init; }

    /// <summary>The project context for this dispatch.</summary>
    public required PipelineProject Project { get; init; }

    /// <summary>Work item task type (default: Implementation).</summary>
    public WorkItemTaskType TaskType { get; init; } = WorkItemTaskType.Implementation;

    /// <summary>Pipeline run type (default: Implementation).</summary>
    public PipelineRunType RunType { get; init; } = PipelineRunType.Implementation;
}

/// <summary>
/// Groups the 10 parameters of <see cref="Interfaces.IDispatchOrchestrationService.PrepareDecompositionDistributionRequestAsync"/>
/// into a single parameter object to satisfy S107.
/// </summary>
public sealed record DecompositionDispatchOrchestrationRequest
{
    /// <summary>Epic issue identifier.</summary>
    public required IssueIdentifier EpicIdentifier { get; init; }

    /// <summary>Epic issue title.</summary>
    public required string EpicTitle { get; init; }

    /// <summary>Decomposition phase type (DecompositionAnalysis or Decomposition).</summary>
    public required PipelineRunType PhaseType { get; init; }

    /// <summary>
    /// The tracker the epic lives in; the run is bound to it. When it is the project's epic tracker the
    /// epic is a project epic and may route sub-issues to every template's tracker.
    /// </summary>
    public required ProviderConfigId IssueProviderId { get; init; }

    /// <summary>Repository provider config ID of the executor template.</summary>
    public required ProviderConfigId RepoProviderId { get; init; }

    /// <summary>Optional brain provider config ID.</summary>
    public string? BrainProviderId { get; init; }

    /// <summary>Who initiated the dispatch.</summary>
    public required string InitiatedBy { get; init; }

    /// <summary>The project context for this dispatch.</summary>
    public required PipelineProject Project { get; init; }
}

/// <summary>
/// The parameters of <see cref="Interfaces.IDispatchOrchestrationService.PrepareTriageDistributionRequestAsync"/>.
/// </summary>
public sealed record TriageDispatchOrchestrationRequest
{
    /// <summary>The <c>agent:triage</c> issue, or the <c>agent:epic-check</c> epic of an epic check.</summary>
    public required IssueIdentifier IssueIdentifier { get; init; }

    /// <summary>The tracker the issue lives in; the run is bound to it.</summary>
    public required ProviderConfigId IssueProviderId { get; init; }

    /// <summary>Repository provider config ID of the executor template.</summary>
    public required ProviderConfigId RepoProviderId { get; init; }

    /// <summary>Optional brain provider config ID.</summary>
    public string? BrainProviderId { get; init; }

    /// <summary>Who initiated the dispatch.</summary>
    public required string InitiatedBy { get; init; }

    /// <summary>The project the issue belongs to.</summary>
    public required PipelineProject Project { get; init; }

    /// <summary>Whether this is an epic check, started by <c>agent:epic-check</c>.</summary>
    public bool IsEpicCheck { get; init; }
}
