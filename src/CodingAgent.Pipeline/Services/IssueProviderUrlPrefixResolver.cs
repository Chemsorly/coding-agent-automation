using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Derives the web issue-URL prefix for a cached issue provider when that provider points at the
/// public github.com or gitlab.com host. Only those hosts produce prefixes because
/// <see cref="DependencyParser"/> recognises only full GitHub and GitLab issue URLs; a
/// github.com URL must never be routed to an on-premises provider that happens to share the
/// owner/repo, and a self-hosted GitLab URL is not parsed at all.
/// </summary>
internal static class IssueProviderUrlPrefixResolver
{
    // Same web-base derivation as GitHubRepositoryProvider.WebBaseUrl:
    // https://api.github.com -> https://github.com.
    private static readonly string GitHubWebBase =
        ProviderSettingKeys.DefaultApiUrl.Replace(
            "api.github.com", "github.com", StringComparison.OrdinalIgnoreCase);

    // The GitLab API URL is the instance URL, which is also its web base.
    private static readonly string GitLabWebBase = ProviderSettingKeys.DefaultGitLabApiUrl;

    /// <summary>
    /// Returns the issue-URL prefix for <paramref name="config"/> (for example
    /// <c>https://github.com/acme/api/issues/</c>), or <c>null</c> when the config is not a
    /// default-host GitHub/GitLab issue provider with enough settings to build one.
    /// </summary>
    internal static string? Resolve(ProviderConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);

        if (string.Equals(config.ProviderType, ProviderTypes.GitHub, StringComparison.OrdinalIgnoreCase))
            return ResolveGitHub(config);

        if (string.Equals(config.ProviderType, ProviderTypes.GitLab, StringComparison.OrdinalIgnoreCase))
            return ResolveGitLab(config);

        return null;
    }

    private static string? ResolveGitHub(ProviderConfig config)
    {
        var settings = config.Settings;

        // ProviderFactory requires ApiUrl for GitHub providers, so a missing value yields no
        // provider at all; treat it as "no prefix" rather than throwing on a settings-less config.
        if (!settings.TryGetValue(ProviderSettingKeys.ApiUrl, out var apiUrl)
            || !IsDefaultApiUrl(apiUrl, ProviderSettingKeys.DefaultApiUrl))
            return null;

        if (!settings.TryGetValue(ProviderSettingKeys.Owner, out var owner)
            || !settings.TryGetValue(ProviderSettingKeys.Repo, out var repo))
            return null;

        owner = TrimPathSegment(owner);
        repo = TrimPathSegment(repo);
        if (owner.Length == 0 || repo.Length == 0)
            return null;

        return $"{GitHubWebBase}/{owner}/{repo}/issues/";
    }

    private static string? ResolveGitLab(ProviderConfig config)
    {
        var settings = config.Settings;

        // A self-hosted GitLab instance gets no prefix: its issue URLs are not parsed, and a
        // gitlab.com URL must not be routed to it.
        if (settings.TryGetValue(ProviderSettingKeys.ApiUrl, out var apiUrl)
            && !IsDefaultApiUrl(apiUrl, ProviderSettingKeys.DefaultGitLabApiUrl))
            return null;

        if (!settings.TryGetValue(ProviderSettingKeys.ProjectId, out var projectId))
            return null;

        projectId = TrimPathSegment(projectId);
        // A numeric project id cannot be turned into the namespace path a GitLab issue URL uses.
        if (projectId.Length == 0 || !projectId.Contains('/', StringComparison.Ordinal))
            return null;

        return $"{GitLabWebBase}/{projectId}/-/issues/";
    }

    private static bool IsDefaultApiUrl(string configured, string expected) =>
        string.Equals(
            configured.Trim().TrimEnd('/'),
            expected,
            StringComparison.OrdinalIgnoreCase);

    private static string TrimPathSegment(string value) => value.Trim().Trim('/');
}
