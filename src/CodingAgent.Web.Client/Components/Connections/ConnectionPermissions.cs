using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Components.Connections;

/// <summary>What a connection's credentials are used for: its kind, and for a repository whether it is a brain.</summary>
public readonly record struct ConnectionUse(ProviderKind Kind, RepositoryRole Role = RepositoryRole.Work);

/// <summary>The line under the fields of a connection that names the permissions its credentials need.</summary>
public static class ConnectionPermissions
{
    /// <summary>The permissions for all <paramref name="uses"/> of one key or token; null for a provider type without a text.</summary>
    public static string? Text(string providerType, IReadOnlyCollection<ConnectionUse> uses)
    {
        ArgumentNullException.ThrowIfNull(uses);
        return providerType switch
        {
            ProviderTypes.GitHub => GitHub(uses),
            ProviderTypes.GitLab => GitLab(uses),
            _ => null,
        };
    }

    private static string GitHub(IReadOnlyCollection<ConnectionUse> uses)
    {
        bool For(ProviderKind kind) => uses.Any(u => u.Kind == kind);
        var write = new List<string>();
        if (For(ProviderKind.Repository))
            write.AddRange(["Contents", "Pull requests"]);
        if (For(ProviderKind.Issue))
            write.Add("Issues");

        var parts = new List<string>();
        if (write.Count > 0)
            parts.Add($"{Join(write)} (read and write)");
        if (For(ProviderKind.Repository) || For(ProviderKind.Pipeline))
            parts.Add("Actions (read)");
        return $"The app needs: {string.Join(", ", parts)}.";
    }

    /// <summary>A token has one role, so the use that needs the highest one decides.</summary>
    private static string GitLab(IReadOnlyCollection<ConnectionUse> uses)
    {
        if (uses.Any(u => u is { Kind: ProviderKind.Repository, Role: RepositoryRole.Brain }))
            return "The token needs the scope api and a role that may push to the base branch, by default Maintainer.";
        if (uses.Any(u => u.Kind == ProviderKind.Repository))
            return "The token needs the scope api and at least the role Developer.";
        return uses.Any(u => u.Kind == ProviderKind.Issue)
            ? "The token needs the scope api and at least the role Reporter."
            : "The token needs the scope read_api and at least the role Reporter.";
    }

    private static string Join(List<string> names) =>
        names.Count == 1 ? names[0] : $"{string.Join(", ", names.Take(names.Count - 1))} and {names[^1]}";
}
