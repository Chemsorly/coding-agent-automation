using CodingAgent.Infrastructure.Common;
using CodingAgent.Pipeline.Models;
using Serilog;

namespace CodingAgent.Infrastructure.Locking;

/// <summary>
/// Spec 062 DD11: the log lines about connections, in one place so that their property names cannot drift. No address, name
/// or credential is logged.
/// </summary>
public sealed class ConnectionLog(ILogger logger)
{
    public const string Added = "added";
    public const string Changed = "changed";
    public const string Deleted = "deleted";
    public const string Moved = "moved";
    public const string OwnerChanged = "owner changed";

    public const string ForeignConnection = "foreign connection";
    public const string ServerNotAllowed = "server not allowed";

    public const string RepositoryInAnotherProject = "repository in another project";
    public const string ConnectionOfAnotherProject = "connection of another project";

    private const string Global = "global";

    /// <summary>One change of a connection; <paramref name="projectId"/> is its owner afterwards, or before a delete.</summary>
    public void Change(ProviderConfig connection, string action, string user, string? projectId)
    {
        ArgumentNullException.ThrowIfNull(connection);
        logger.Information(
            "Connection {ConnectionId} ({ConnectionKind}, {ProviderType}) {ConnectionAction} by {User}, project {ProjectId}",
            Clean(connection.Id), connection.Kind, Clean(connection.ProviderType), action, Clean(user), projectId ?? Global);
    }

    /// <summary>A request of a project admin for a connection or a server that is not theirs to use.</summary>
    public void RequestRefused(string reason, string user, string projectId) =>
        logger.Warning("Connection request refused: {RefusalReason} by {User}, project {ProjectId}", reason, Clean(user), Clean(projectId));

    /// <summary>A job that names a repository or connection its project may no longer use.</summary>
    public void WorkItemRefused(string reason, string issueIdentifier, string? projectId) =>
        logger.Warning(
            "Work item refused: {RefusalReason} for {IssueIdentifier}, project {ProjectId}", reason, Clean(issueIdentifier), projectId ?? Global);

    private static string Clean(string value) => LogSanitizer.SanitizeForLog(value);
}
