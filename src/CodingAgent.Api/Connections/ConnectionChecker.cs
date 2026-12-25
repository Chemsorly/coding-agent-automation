using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.GitLab;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.Connections;

/// <summary>
/// The check of a connection (spec 062). A public repository can be read without any rights, so credentials that work do
/// not show that the user controls the repository; the rights the runs need do.
/// </summary>
/// <param name="limit">How long one check may take. The GitLab library has no short limit of its own.</param>
internal sealed class ConnectionChecker(
    GitHubValidationService gitHub, GitLabValidationService gitLab, TimeSpan? limit = null) : IConnectionChecker
{
    internal const string InstallationIdMessage = "Installation ID must be a valid number.";
    internal const string TimedOutMessage = "The server did not answer in time.";

    private const int Reporter = 20;
    private const int Developer = 30;

    private readonly TimeSpan _limit = limit ?? TimeSpan.FromSeconds(30);

    public async Task<UiProviderCheck> CheckAsync(ProviderConfig connection, bool mustProveAccess, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_limit);

        UiProviderCheck works;
        string? missing;
        try
        {
            (works, missing) = connection.ProviderType switch
            {
                ProviderTypes.GitHub => await CheckGitHubAsync(connection, timeout.Token).WaitAsync(timeout.Token),
                ProviderTypes.GitLab => await CheckGitLabAsync(connection, timeout.Token).WaitAsync(timeout.Token),
                _ => (new UiProviderCheck(false, $"There is no credential check for {connection.ProviderType} providers."), null),
            };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new UiProviderCheck(false, TimedOutMessage);
        }

        if (!works.Success || missing is null)
            return works;
        return mustProveAccess ? new UiProviderCheck(false, missing) : works with { Message = $"{works.Message}. Note: {missing}" };
    }

    private async Task<(UiProviderCheck Works, string? Missing)> CheckGitHubAsync(ProviderConfig connection, CancellationToken ct)
    {
        if (!long.TryParse(connection.Settings.GetValueOrDefault(ProviderSettingKeys.InstallationId), out var installationId))
            return (new UiProviderCheck(false, InstallationIdMessage), null);

        var (apiUrl, clientId) = (Setting(connection, ProviderSettingKeys.ApiUrl), Setting(connection, ProviderSettingKeys.ClientId));
        var privateKey = Setting(connection, ProviderSettingKeys.PrivateKeyBase64);
        var (owner, repo) = (connection.Settings.GetValueOrDefault(ProviderSettingKeys.Owner), connection.Settings.GetValueOrDefault(ProviderSettingKeys.Repo));
        var (success, message) = await gitHub.ValidateAppCredentialsAsync(apiUrl, clientId, installationId, privateKey, ct, owner, repo);
        ct.ThrowIfCancellationRequested();
        var works = new UiProviderCheck(success, message);
        if (!success || string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
            return (works, null);

        return (works, await MissingAsync(async () => MissingOnGitHub(connection, installationId, owner, repo,
            await gitHub.FindRepositoryAccessAsync(apiUrl, clientId, installationId, privateKey, owner, repo, ct))));
    }

    private static string? MissingOnGitHub(
        ProviderConfig connection, long installationId, string owner, string repo, GitHubRepositoryAccess? access)
    {
        if (access is null || access.InstallationId != installationId)
            return $"The GitHub App is not installed on {owner}/{repo}.";
        // GitHub answers for the old name of a renamed repository, which the one-template-per-repository rule would take
        // for another repository.
        if (!string.Equals(access.FullName, $"{owner}/{repo}", StringComparison.OrdinalIgnoreCase))
            return $"The repository {owner}/{repo} is now called {access.FullName}. Enter the new name.";

        string?[] missing = connection.Kind switch
        {
            ProviderKind.Issue => [Write("issues", access.Issues)],
            ProviderKind.Pipeline => [Read("actions", access.Actions)],
            _ => [Write("contents", access.Contents), Write("pull requests", access.PullRequests), Read("actions", access.Actions)],
        };
        var texts = missing.OfType<string>().ToList();
        return texts.Count == 0 ? null : $"The GitHub App has {string.Join(", ", texts)}.";
    }

    private static string? Write(string name, string? level) => level is "write" or "admin" ? null : $"no write access to {name}";

    private static string? Read(string name, string? level) => string.IsNullOrEmpty(level) ? $"no read access to {name}" : null;

    private async Task<(UiProviderCheck Works, string? Missing)> CheckGitLabAsync(ProviderConfig connection, CancellationToken ct)
    {
        var apiUrl = Setting(connection, ProviderSettingKeys.ApiUrl) is { Length: > 0 } url ? url : ProviderSettingKeys.DefaultGitLabApiUrl;
        var (token, projectId) = (Setting(connection, ProviderSettingKeys.AccessToken), Setting(connection, ProviderSettingKeys.ProjectId));
        var result = await gitLab.ValidateAsync(apiUrl, token, projectId, ct);
        if (!result.Success)
            return (new UiProviderCheck(false, result.ErrorMessage ?? "GitLab rejected the credentials."), null);

        var works = new UiProviderCheck(true, $"Connected to {result.ProjectPath} (access: {result.AccessLevel})");
        // Reporter can label and comment too. But an enabled template has its tracker for itself in all projects, so whoever
        // connects another team's tracker keeps that team from it; that takes more than being able to read along.
        var needed = connection.Kind == ProviderKind.Pipeline ? Reporter : Developer;
        if ((result.Level ?? 0) < needed)
        {
            var role = needed == Developer ? "Developer" : "Reporter";
            return (works, $"The token needs at least the role {role} in {result.ProjectPath}.");
        }
        // A token of the right person can still be too narrow: the role says nothing about its scopes.
        var missing = await MissingAsync(async () => MissingScope(connection.Kind, await gitLab.ScopesAsync(apiUrl, token, ct)));
        if (missing is not null || connection is not { Kind: ProviderKind.Repository, RepositoryRole: RepositoryRole.Brain })
            return (works, missing);

        var branch = Setting(connection, ProviderSettingKeys.BaseBranch) is { Length: > 0 } name ? name : ProviderSettingKeys.DefaultBaseBranch;
        return (works, await MissingAsync(async () => await gitLab.CanPushAsync(apiUrl, token, projectId, branch, ct) switch
        {
            true => null,
            false => $"The token cannot push to the branch {branch} of this project.",
            null => $"The branch {branch} does not exist in this project.",
        }));
    }

    private static string? MissingScope(ProviderKind kind, IReadOnlyList<string>? scopes)
    {
        if (scopes is null || scopes.Contains("api"))
            return null;
        if (kind != ProviderKind.Pipeline)
            return "The token needs the scope api.";
        return scopes.Contains("read_api") ? null : "The token needs the scope read_api.";
    }

    /// <summary>A lookup that fails proves nothing: it counts as missing rights, with its reason.</summary>
    private static async Task<string?> MissingAsync(Func<Task<string?>> lookup)
    {
        try
        {
            return await lookup();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return $"The access rights could not be read: {ex.Message}";
        }
    }

    private static string Setting(ProviderConfig connection, string key) => connection.Settings.GetValueOrDefault(key) ?? "";
}
