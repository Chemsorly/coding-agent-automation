namespace CodingAgent.Pipeline.Services;

/// <summary>
/// An issue reference that names its repository: <c>owner/repo#N</c> or an issue URL.
/// </summary>
/// <param name="Host">The host of an issue URL, with a non-default port; null for the <c>owner/repo#N</c> form.</param>
/// <param name="RepositoryPath">The repository path, e.g. <c>owner/repo</c> or <c>group/subgroup/project</c>.</param>
/// <param name="Number">The issue number in that repository.</param>
public sealed record QualifiedIssueReference(string? Host, string RepositoryPath, string Number)
{
    /// <summary>
    /// Whether this reference means the issue at <paramref name="issueUrl"/>: the same repository path and number,
    /// and for a URL the same host, all ignoring case. <c>/issues/</c> and <c>/work_items/</c> are equal.
    /// False when <paramref name="issueUrl"/> is not an issue URL.
    /// </summary>
    public bool PointsTo(string? issueUrl) =>
        IssueReferenceParser.TryParseIssueUrl(issueUrl, out var issue)
        && string.Equals(issue.Number, Number, StringComparison.Ordinal)
        && string.Equals(issue.RepositoryPath, RepositoryPath, StringComparison.OrdinalIgnoreCase)
        && (Host is null || string.Equals(issue.Host, Host, StringComparison.OrdinalIgnoreCase));
}
