namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Parameters for generating a pull request body via <see cref="Services.PipelineFormatting.GeneratePrBody"/>.
/// </summary>
public sealed record PrBodyParameters
{
    public required string IssueReference { get; init; }
    public required string IssueTitle { get; init; }
    public bool IsDraft { get; init; }
    public IReadOnlyList<IssueComment>? Comments { get; init; }
    public IReadOnlyList<string>? BlacklistedFilesDetected { get; init; }
    public string? ModelName { get; init; }
    /// <summary>The run's cost up to this body update (see <see cref="RunUsage.CostText"/>), or null when none was reported.</summary>
    public string? CostText { get; init; }
    public string? CloseReference { get; init; }
    public AcceptanceCriteriaReport? ComplianceReport { get; init; }
    /// <summary>Quality-gate fix attempts that ran after the acceptance criteria were checked (the run's <c>RetryCount</c>).</summary>
    public int QualityGateFixAttempts { get; init; }
}
