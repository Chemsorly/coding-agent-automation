namespace CodingAgent.Pipeline.Interfaces;

/// <summary>
/// Reads the state of an issue in a public repository that has no configured connection.
/// </summary>
public interface IPublicIssueReader
{
    /// <summary>
    /// Whether the issue at <paramref name="issueUrl"/> (github.com or gitlab.com) is closed, or <c>null</c> when it
    /// cannot be read without credentials: private, deleted, another host, or the host refused or did not answer.
    /// </summary>
    Task<bool?> IsClosedAsync(string issueUrl, CancellationToken ct);
}
