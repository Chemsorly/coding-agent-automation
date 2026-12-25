using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Components.Connections;

/// <summary>What a connection is for: a brain is a repository in another role.</summary>
public sealed record ConnectionPurpose(string Id, string Label, ProviderKind Kind, RepositoryRole Role)
{
    /// <summary>The choices when a connection is added on its own. The brain is first: the others mostly come with a pipeline.</summary>
    public static IReadOnlyList<ConnectionPurpose> All { get; } =
    [
        new("brain", "Brain", ProviderKind.Repository, RepositoryRole.Brain),
        new("repository", "Repository", ProviderKind.Repository, RepositoryRole.Work),
        new("tracker", "Issue tracker", ProviderKind.Issue, RepositoryRole.Work),
        new("ci", "CI", ProviderKind.Pipeline, RepositoryRole.Work),
    ];

    public static ConnectionPurpose Of(ProviderConfig connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        return All.First(p => p.Kind == connection.Kind && (p.Kind != ProviderKind.Repository || p.Role == connection.RepositoryRole));
    }

    public static bool IsBrain(ProviderConfig connection) => Of(connection).Role == RepositoryRole.Brain;
}
