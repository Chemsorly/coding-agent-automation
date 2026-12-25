using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Components.Connections;

/// <summary>What a connection points at, in words for the lists and forms.</summary>
public static class ConnectionPlace
{
    /// <summary>"acme/storefront" or "project 3907"; empty while it is not entered.</summary>
    public static string Target(IReadOnlyDictionary<string, string> settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        string Of(string key) => settings.GetValueOrDefault(key)?.Trim() ?? "";
        var (owner, repo, project) = (Of(ProviderSettingKeys.Owner), Of(ProviderSettingKeys.Repo), Of(ProviderSettingKeys.ProjectId));
        if (owner.Length > 0 && repo.Length > 0)
            return $"{owner}/{repo}";
        return project.Length > 0 ? $"project {project}" : "";
    }

    /// <summary>
    /// The target with its server, and for a repository its base branch: "acme/storefront → main",
    /// "gitlab.com · project 3907 → main". The server is left out for github.com, where owner and name say enough.
    /// </summary>
    public static string Full(ProviderConfig connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var server = ConnectionAddress.ServerOf(connection.ProviderType, connection.Settings.GetValueOrDefault(ProviderSettingKeys.ApiUrl));
        var target = Target(connection.Settings);
        var place = server == ConnectionAddress.ServerOf(ProviderTypes.GitHub, null) ? target : $"{server} · {target}";
        if (connection.Kind != ProviderKind.Repository)
            return place;
        var branch = connection.Settings.GetValueOrDefault(ProviderSettingKeys.BaseBranch) is { Length: > 0 } name ? name : ProviderSettingKeys.DefaultBaseBranch;
        return $"{place} → {branch}";
    }
}
