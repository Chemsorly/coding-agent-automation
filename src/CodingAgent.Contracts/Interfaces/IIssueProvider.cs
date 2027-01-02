using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Interfaces;

public enum IssueProviderType { GitHub, GitLab }

/// <summary>
/// Result of creating a new issue via <see cref="IIssueProvider.CreateIssueAsync"/>.
/// </summary>
public sealed record CreatedIssueResult
{
    /// <summary>Issue identifier (e.g., "123").</summary>
    public required string Identifier { get; init; }

    /// <summary>URL to the created issue.</summary>
    public required string Url { get; init; }
}

public interface IIssueProvider : IAsyncDisposable
{
    IssueProviderType ProviderType { get; }
    Task<IssueDetail> GetIssueAsync(IssueIdentifier identifier, CancellationToken ct);

    /// <summary>
    /// Lists open issues with optional label filtering.
    /// When <paramref name="labels"/> is null or empty, returns all open issues (no filter).
    /// </summary>
    Task<PagedResult<IssueSummary>> ListOpenIssuesAsync(int page, int pageSize,
        IReadOnlyList<string>? labels, CancellationToken ct);

    /// <summary>
    /// Convenience overload that lists all open issues without label filtering.
    /// Delegates to the label-filtering overload with <c>labels: null</c>.
    /// </summary>
    Task<PagedResult<IssueSummary>> ListOpenIssuesAsync(int page, int pageSize, CancellationToken ct)
        => ListOpenIssuesAsync(page, pageSize, labels: null, ct);

    /// <summary>
    /// The comments people and the pipeline wrote on the issue, oldest first.
    /// </summary>
    Task<IReadOnlyList<IssueComment>> ListCommentsAsync(IssueIdentifier identifier, CancellationToken ct);

    /// <summary>
    /// When a person last accepted the issue for work, and when its text last changed. Null when the platform cannot tell,
    /// which is the default so that existing implementations don't break: the issue is then read as it is.
    /// </summary>
    Task<IssueAcceptance?> GetAcceptanceAsync(IssueIdentifier identifier, CancellationToken ct)
        => Task.FromResult<IssueAcceptance?>(null);

    /// <summary>
    /// <see cref="GetAcceptanceAsync"/> for an issue named by its web URL, which may be in another repository of the same
    /// owner. Null when the platform cannot tell, which is the default, or when the issue belongs to somebody else.
    /// </summary>
    Task<IssueAcceptance?> GetAcceptanceByUrlAsync(string issueUrl, CancellationToken ct)
        => Task.FromResult<IssueAcceptance?>(null);

    /// <summary>
    /// Posts a comment on the issue and returns the comment's HTML URL (or null if unavailable).
    /// </summary>
    Task<string?> PostCommentAsync(IssueIdentifier identifier, string body, CancellationToken ct);
    Task UpdateCommentAsync(IssueIdentifier issueIdentifier, long commentId, string body, CancellationToken ct);

    /// <summary>
    /// Adds labels to an issue identified by <paramref name="identifier"/>.
    /// </summary>
    Task AddLabelsAsync(IssueIdentifier identifier, IReadOnlyList<string> labels, CancellationToken ct);

    /// <summary>
    /// Closes an issue identified by <paramref name="identifier"/>.
    /// </summary>
    Task CloseIssueAsync(IssueIdentifier identifier, CancellationToken ct);

    /// <summary>
    /// Removes a single label from an issue. No-op if the label is not present.
    /// </summary>
    Task RemoveLabelAsync(IssueIdentifier identifier, string label, CancellationToken ct);

    /// <summary>
    /// Adds a single label to an issue.
    /// </summary>
    Task AddLabelAsync(IssueIdentifier identifier, string label, CancellationToken ct)
        => AddLabelsAsync(identifier, new[] { label }, ct);

    /// <summary>
    /// Checks whether every one of <paramref name="labels"/> already exists in the repository.
    /// </summary>
    Task<bool> HasAgentLabelsAsync(IReadOnlySet<string> labels, CancellationToken ct);

    /// <summary>
    /// Ensures the agent labels named in <paramref name="labels"/> exist in the repository. Creates the missing ones, and
    /// gives an existing one without a description its color and description from <see cref="AgentLabels.Definitions"/>.
    /// Idempotent — safe to call multiple times.
    /// Returns <c>true</c> if all of them exist afterwards, <c>false</c> if any could not be created.
    /// </summary>
    Task<bool> EnsureAgentLabelsAsync(IReadOnlySet<string> labels, CancellationToken ct);

    /// <summary>
    /// Lists all repository labels (name only). Used to populate label filter UIs.
    /// Returns an empty list by default so existing implementations don't break.
    /// </summary>
    Task<IReadOnlyList<string>> ListRepositoryLabelsAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

    /// <summary>
    /// Validates that the provider is correctly configured and can communicate with its
    /// backing service. Called at pipeline start before any work begins.
    /// </summary>
    Task ValidateAsync(CancellationToken ct);

    /// <summary>
    /// Performs provider initialization: validates credentials/access and creates the missing <paramref name="labels"/>.
    /// Idempotent — safe to call multiple times.
    /// Returns <c>true</c> if all initialization steps succeeded, <c>false</c> if label creation partially failed.
    /// Throws on credential or access validation failure.
    /// </summary>
    async Task<bool> InitializeAsync(IReadOnlySet<string> labels, CancellationToken ct)
    {
        await ValidateAsync(ct);
        return await EnsureAgentLabelsAsync(labels, ct);
    }

    /// <summary>
    /// Checks whether the specified issue is closed.
    /// Returns true if closed, false if open or not found.
    /// </summary>
    Task<bool> IsIssueClosedAsync(IssueIdentifier identifier, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// Whether <paramref name="issueUrl"/> is the web URL of an issue in this provider's tracker. Only asked for
    /// providers whose issue URLs cannot be derived from their settings. Returns false by default so existing
    /// implementations don't break.
    /// </summary>
    Task<bool> OwnsIssueUrlAsync(string issueUrl, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// Returns the issue's native parent issue (on GitHub: the issue this one is a sub-issue of), or null when
    /// the issue has no parent or the platform has no native parent for issues. The parent may live in another
    /// repository. Returns null by default so existing implementations don't break.
    /// </summary>
    Task<IssueDetail?> GetParentIssueAsync(IssueIdentifier identifier, CancellationToken ct)
        => Task.FromResult<IssueDetail?>(null);

    /// <summary>
    /// Makes the issue at <paramref name="subIssueUrl"/> a native sub-issue of <paramref name="parentIdentifier"/>
    /// (an issue of this provider's tracker). The sub-issue may live in another repository of the same platform.
    /// On a platform without sub-issues for issues (GitLab) it links the two issues instead. Returns true when the
    /// link was made, false when <paramref name="subIssueUrl"/> cannot be linked from here. Throws when the
    /// platform refused the link. Returns false by default so existing implementations don't break.
    /// </summary>
    Task<bool> AddSubIssueAsync(IssueIdentifier parentIdentifier, string subIssueUrl, CancellationToken ct)
        => Task.FromResult(false);

    /// <summary>
    /// The issues an epic was split into, open and closed: its native sub-issues (GitHub), or its linked issues that
    /// carry <c>agent:generated</c> (GitLab). They may live in other repositories. Empty when there are none or the
    /// platform cannot tell. Empty by default so existing implementations don't break.
    /// </summary>
    Task<IReadOnlyList<EpicPart>> ListEpicPartsAsync(IssueIdentifier epic, CancellationToken ct)
        => Task.FromResult<IReadOnlyList<EpicPart>>([]);

    /// <summary>
    /// The epic that <paramref name="part"/> belongs to, with all its parts (<paramref name="part"/> included), or
    /// null when it belongs to none. Null by default so existing implementations don't break.
    /// </summary>
    Task<EpicScope?> GetParentEpicScopeAsync(IssueIdentifier part, CancellationToken ct)
        => Task.FromResult<EpicScope?>(null);

    /// <summary>
    /// Lists closed issues with optional label filtering and date cutoff, the most recently updated first.
    /// The <paramref name="since"/> parameter filters by last-updated date (Octokit semantics),
    /// not close date. Returns empty results by default so existing implementations don't break.
    /// </summary>
    Task<PagedResult<IssueSummary>> ListClosedIssuesAsync(
        int page, int pageSize, IReadOnlyList<string>? labels, DateTime? since, CancellationToken ct)
        => Task.FromResult(new PagedResult<IssueSummary>
        {
            Items = Array.Empty<IssueSummary>(),
            Page = 1,
            PageSize = pageSize,
            HasMore = false
        });

    /// <summary>
    /// Like <see cref="ListClosedIssuesAsync(int, int, IReadOnlyList{string}?, DateTime?, CancellationToken)"/>. With
    /// <paramref name="lookUpAuthors"/> false, an author the listing itself does not show to be on the repository reads
    /// as unverified, instead of costing one request per author. Do not use that where
    /// <see cref="IssueSummary.IsAuthorVerified"/> decides something.
    /// </summary>
    Task<PagedResult<IssueSummary>> ListClosedIssuesAsync(
        int page, int pageSize, IReadOnlyList<string>? labels, DateTime? since, bool lookUpAuthors, CancellationToken ct)
        => ListClosedIssuesAsync(page, pageSize, labels, since, ct);

    /// <summary>
    /// Creates a new issue with the given title, body, and optional labels.
    /// Returns the created issue's identifier and URL.
    /// </summary>
    Task<CreatedIssueResult> CreateIssueAsync(
        string title, string body, IReadOnlyList<string>? labels, CancellationToken ct);

    /// <summary>
    /// Formats an issue identifier as a platform-specific reference string.
    /// Default: <c>#{identifier}</c> (GitHub/GitLab same-project autolink).
    /// Override for external trackers (e.g., Jira returns the identifier as-is since it already contains the project prefix).
    /// </summary>
    string FormatIssueReference(IssueIdentifier identifier) => $"#{identifier}";
}
