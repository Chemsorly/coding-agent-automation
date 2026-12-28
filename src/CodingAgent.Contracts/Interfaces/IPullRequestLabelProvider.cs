namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Pull request label operations.
/// Consumed by <c>LabelService</c> to swap agent labels on PRs and by the polling loop to create them.
/// </summary>
public interface IPullRequestLabelProvider : IAsyncDisposable
{
    /// <summary>Adds a label to a pull request. Default throws <see cref="NotSupportedException"/>.</summary>
    Task AddPrLabelAsync(int prNumber, string label, CancellationToken ct)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support AddPrLabelAsync.");

    /// <summary>Removes a label from a pull request. Default throws <see cref="NotSupportedException"/>.</summary>
    Task RemovePrLabelAsync(int prNumber, string label, CancellationToken ct)
        => throw new NotSupportedException(
            $"{GetType().Name} does not support RemovePrLabelAsync.");

    /// <summary>
    /// Ensures the agent labels named in <paramref name="labels"/> exist for pull requests, like
    /// <see cref="IIssueProvider.EnsureAgentLabelsAsync"/>. The code repository can be another one than the tracker, so
    /// the tracker's labels do not cover it. Default returns true.
    /// </summary>
    Task<bool> EnsureAgentLabelsAsync(IReadOnlySet<string> labels, CancellationToken ct)
        => Task.FromResult(true);
}
