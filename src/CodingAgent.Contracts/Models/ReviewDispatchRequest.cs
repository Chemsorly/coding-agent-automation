namespace CodingAgent.Pipeline.Models;

/// <summary>
/// Groups all parameters needed to dispatch a job on a pull request: a review or a rework (<see cref="RunType"/>).
/// </summary>
public sealed record ReviewDispatchRequest
{
    public required string PrIdentifier { get; init; }

    /// <summary>
    /// The PR/MR number on the repository provider (GitHub PR number, GitLab MR iid). Carried into
    /// <see cref="LinkedPullRequest.Number"/> so the run's PR-state guard queries the real PR.
    /// </summary>
    public required int PrNumber { get; init; }

    public required string PrBranchName { get; init; }
    public required string PrTitle { get; init; }
    public string? PrDescription { get; init; }
    public string? PrAuthor { get; init; }
    public bool PrAuthorVerified { get; init; }
    public required string PrUrl { get; init; }
    public required string PrTargetBranch { get; init; }
    public required ProviderConfigId IssueProviderId { get; init; }
    public required ProviderConfigId RepoProviderId { get; init; }
    public string? BrainProviderId { get; init; }
    public required string InitiatedBy { get; init; }

    /// <summary>Review, or Rework to have an agent change the pull request.</summary>
    public PipelineRunType RunType { get; init; } = PipelineRunType.Review;

    /// <summary>The CI provider. A rework waits for CI; a review leaves it unset.</summary>
    public string? PipelineProviderId { get; init; }
}
