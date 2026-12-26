using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Branch housekeeping and mergeability operations.
/// Consumed exclusively by <c>HousekeepingService</c> (mergeability polling, server-side
/// branch updates, branch cleanup) and the pipeline loop's server-side-update guard.
/// </summary>
public interface IPullRequestHousekeepingProvider : IAsyncDisposable
{
    /// <summary>
    /// Whether this provider supports server-side branch updates via
    /// <see cref="UpdatePullRequestBranchAsync"/> without requiring a local workspace clone.
    /// Default: false (default-deny for providers that have not implemented it).
    /// </summary>
    bool SupportsServerSideBranchUpdate => false;

    /// <summary>
    /// Whether <see cref="UpdatePullRequestBranchAsync"/> keeps the existing branch history
    /// (for example by adding a merge commit). Housekeeping only updates branches of human PRs
    /// when this is true, because a rewritten branch makes the author's local copy diverge.
    /// Default: false (default-deny for providers that have not declared it).
    /// </summary>
    bool BranchUpdatePreservesHistory => false;

    /// <summary>
    /// Returns the mergeability status of the PR branch relative to the base branch.
    /// </summary>
    /// <returns>
    /// <see cref="PrMergeabilityStatus.Behind"/> if the branch is behind and a server-side update should be triggered;
    /// <see cref="PrMergeabilityStatus.UpToDate"/> if the branch is clean and no action is needed;
    /// <see cref="PrMergeabilityStatus.Conflicted"/> if there is a merge conflict — the linked issue should be re-queued for rework;
    /// <see cref="PrMergeabilityStatus.Blocked"/> if required checks are still running or mergeability is being computed — keep the in-flight slot;
    /// <see cref="PrMergeabilityStatus.Unknown"/> for any unrecognised value — conservative wait.
    /// CRITICAL: GitHub <c>"blocked"</c> MUST map to <see cref="PrMergeabilityStatus.Blocked"/>, NOT <see cref="PrMergeabilityStatus.UpToDate"/>.
    /// </returns>
    Task<PrMergeabilityStatus> IsPullRequestBehindBaseAsync(int prNumber, CancellationToken ct)
        => Task.FromResult(PrMergeabilityStatus.Unknown);

    /// <summary>
    /// Triggers a server-side branch update (e.g. GitHub: <c>PUT .../update-branch</c>;
    /// GitLab: <c>PUT .../rebase</c>). Does not require a local workspace clone.
    /// Default throws <see cref="NotSupportedException"/>.
    /// </summary>
    Task UpdatePullRequestBranchAsync(int prNumber, CancellationToken ct)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support UpdatePullRequestBranchAsync.");

    /// <summary>
    /// Whether a required check failed on the head commit of the pull request. <c>false</c> when the required checks
    /// passed, still run or were cancelled, and when the provider cannot tell which checks are required.
    /// Default returns false (for providers that do not implement it).
    /// </summary>
    Task<bool> HasFailedRequiredCheckAsync(int prNumber, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// Extracts linked issue references from a pull request. Provider-dependent.
    /// Returns issue identifiers (e.g., "42", "PROJ-123"). Default returns empty.
    /// </summary>
    Task<IReadOnlyList<string>> ExtractLinkedIssuesAsync(int prNumber, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>
    /// Lists all remote branches whose name starts with the agent branch prefix.
    /// Default returns empty.
    /// </summary>
    Task<IReadOnlyList<string>> ListAgentBranchesAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>
    /// Deletes a remote branch by name. No-op if the branch does not exist.
    /// Default throws <see cref="NotSupportedException"/>.
    /// </summary>
    Task DeleteBranchAsync(BranchName branchName, CancellationToken ct)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support DeleteBranchAsync.");

    /// <summary>
    /// Determines whether a closed or merged pull request was merged (as opposed to simply closed).
    /// Returns <c>true</c> if the PR was merged, <c>false</c> if it was closed without merging.
    /// Returns <c>null</c> if the PR is still open, or if the state cannot be determined (e.g., provider does not
    /// support this, or the PR was not found).
    /// Default returns null (no-op for providers that don't implement it).
    /// </summary>
    Task<bool?> GetPullRequestMergedStateAsync(int prNumber, CancellationToken ct)
        => Task.FromResult<bool?>(null);
}
