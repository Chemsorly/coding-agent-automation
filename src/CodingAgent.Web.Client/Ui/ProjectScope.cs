using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Web.Ui;

/// <summary>
/// Whether the UI speaks of projects when it shows connections (spec 062 1.8). Whoever uses only the Default project sees no
/// word about global and project connections.
/// </summary>
public static class ProjectScope
{
    /// <summary>
    /// True when the user can read a project besides Default, or one of the connections they see belongs to a project. Not a
    /// count: the admin of one team reads exactly one project, their own.
    /// </summary>
    public static bool InUse(IEnumerable<string> readableProjectIds, IEnumerable<ProviderConfig>? connections = null)
    {
        ArgumentNullException.ThrowIfNull(readableProjectIds);
        return readableProjectIds.Any(id => !IsDefault(id)) || (connections ?? []).Any(c => c.OwnerProjectId is not null);
    }

    public static bool IsDefault(string? projectId) => ConnectionUseRules.SameProject(projectId, WellKnownIds.DefaultProjectId);
}
