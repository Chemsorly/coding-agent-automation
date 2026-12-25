namespace CodingAgent.Pipeline.Models;

/// <summary>
/// What a connection points at, as a key that all connections to the same repository or tracker share, whatever their
/// ID, name or credentials.
/// </summary>
public static class ConnectionTarget
{
    private const string GitLabApiPath = "/api/v4";

    /// <summary>The key of <paramref name="connection"/>, or null when it does not name its repository or project.</summary>
    public static string? KeyOf(ProviderConfig connection)
    {
        ArgumentNullException.ThrowIfNull(connection);
        if (string.Equals(connection.ProviderType, ProviderTypes.GitHub, StringComparison.OrdinalIgnoreCase))
            return Key(connection, ProviderSettingKeys.DefaultApiUrl, ProviderSettingKeys.Owner, ProviderSettingKeys.Repo);
        if (string.Equals(connection.ProviderType, ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase))
            return Key(connection, ProviderSettingKeys.DefaultGitLabApiUrl, ProviderSettingKeys.ProjectId);
        return null;
    }

    private static string? Key(ProviderConfig connection, string defaultUrl, params string[] nameKeys)
    {
        var names = nameKeys.Select(key => Setting(connection, key)).ToList();
        if (names.Any(name => name.Length == 0))
            return null;
        var url = Setting(connection, ProviderSettingKeys.ApiUrl);
        // The GitLab client accepts the address with and without this path.
        if (url.EndsWith(GitLabApiPath, StringComparison.OrdinalIgnoreCase))
            url = url[..^GitLabApiPath.Length];
        return string.Join('|', [connection.ProviderType, url.Length == 0 ? defaultUrl : url, .. names]).ToUpperInvariant();
    }

    private static string Setting(ProviderConfig connection, string key) =>
        (connection.Settings.GetValueOrDefault(key) ?? "").Trim().Trim('/');
}
