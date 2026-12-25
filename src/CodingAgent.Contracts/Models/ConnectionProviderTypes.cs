namespace CodingAgent.Pipeline.Models;

/// <summary>
/// A provider type of a connection: the kinds it supports, the settings its form stores, and those that a repository
/// connection shares with the tracker and CI connection of the same repository.
/// </summary>
public sealed record ConnectionProviderType(
    string Type, string Label, IReadOnlyList<ProviderKind> Kinds,
    IReadOnlyList<string> Settings, IReadOnlyList<string> SharedSettings);

/// <summary>
/// What each provider type can do. The connection forms and the rules for their input read it from here, so that a new
/// provider type changes neither.
/// </summary>
public static class ConnectionProviderTypes
{
    private static readonly ProviderKind[] RepositoryTrackerAndCi = [ProviderKind.Repository, ProviderKind.Issue, ProviderKind.Pipeline];

    private static readonly string[] GitHubShared =
    [
        ProviderSettingKeys.ApiUrl, ProviderSettingKeys.ClientId, ProviderSettingKeys.InstallationId,
        ProviderSettingKeys.PrivateKeyBase64, ProviderSettingKeys.Owner, ProviderSettingKeys.Repo,
    ];

    private static readonly string[] GitLabShared =
        [ProviderSettingKeys.ApiUrl, ProviderSettingKeys.AccessToken, ProviderSettingKeys.ProjectId];

    public static IReadOnlyList<ConnectionProviderType> All { get; } =
    [
        new(ProviderTypes.GitHub, "GitHub", RepositoryTrackerAndCi, [.. GitHubShared, ProviderSettingKeys.BaseBranch], GitHubShared),
        new(ProviderTypes.GitLab, "GitLab", RepositoryTrackerAndCi, [.. GitLabShared, ProviderSettingKeys.BaseBranch], GitLabShared),
    ];

    /// <summary>The entry of <paramref name="providerType"/>, spelled exactly as it is stored; null when there is none.</summary>
    public static ConnectionProviderType? Find(string? providerType) =>
        All.FirstOrDefault(t => string.Equals(t.Type, providerType, StringComparison.Ordinal));
}
