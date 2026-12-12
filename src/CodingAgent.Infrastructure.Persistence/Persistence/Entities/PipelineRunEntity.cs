using CodingAgent.Pipeline.Models;

namespace CodingAgent.Infrastructure.Persistence.Entities;

/// <summary>
/// Persistent record of a pipeline execution. Maps to the "PipelineRuns" table.
/// </summary>
public class PipelineRunEntity
{
    public Guid RunId { get; set; }

    /// <summary>Associated work item ID, null for legacy/migrated runs.</summary>
    public Guid? WorkItemId { get; set; }

    public string IssueIdentifier { get; set; } = "";
    public string? IssueTitle { get; set; }
    public PipelineStep FinalStep { get; set; }

    /// <summary>How the run ended; null for runs that finished before outcomes were recorded.</summary>
    public RunOutcome? Outcome { get; set; }

    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public int RetryCount { get; set; }
    public string? PullRequestUrl { get; set; }
    public string? ModelName { get; set; }
    public string? AgentId { get; set; }
    public string? ProjectId { get; set; }
    public string? ProjectName { get; set; }
    public PipelineRunType RunType { get; set; }

    /// <summary>
    /// Sentinel discriminator copied from <see cref="PipelineRunSummary.InitiatedBy"/> at write time.
    /// Set to <see cref="ConsolidationConstants.ProviderConfigId"/> for consolidation runs, null otherwise.
    /// Used by <see cref="Services.PostgresPipelineRunHistoryService"/> to correctly reconstruct
    /// <see cref="PipelineRunSummary.InitiatedBy"/> in the column-fallback path when
    /// <see cref="SummaryJson"/> is null or corrupt.
    /// </summary>
    public string? IssueProviderConfigId { get; set; }

    /// <summary>Full serialized PipelineRunSummary as JSONB for lossless round-trip.</summary>
    public string? SummaryJson { get; set; }

    /// <summary>
    /// Git commit SHA of the agent container that executed this run.
    /// Sourced from SERVICE_VERSION env var (injected via BUILD_COMMIT_SHA ARG at image build time).
    /// Null for local/test runs and for runs recorded before this field was introduced.
    /// Denormalized from SummaryJson for efficient grouping and filtering by harness version.
    /// </summary>
    public string? HarnessVersion { get; set; }

    /// <summary>Concurrency token mapped to PostgreSQL xmin system column.</summary>
    public uint RowVersion { get; set; }
}
