using System.Collections.Concurrent;
using CodingAgent.Api.Connections;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Stands for GitHub and GitLab: accepts every connection but those a test refuses, by the name of their repository, and
/// records what it was asked.
/// </summary>
public sealed class FakeConnectionChecker : IConnectionChecker
{
    public const string Passed = "✅ access proven";

    private readonly ConcurrentQueue<(ProviderConfig Connection, bool MustProveAccess)> _asked = new();
    private readonly ConcurrentDictionary<string, string> _refused = new();
    private readonly ConcurrentDictionary<string, Func<Task>> _during = new();

    public void Refuse(string repo, string reason) => _refused[repo] = reason;

    /// <summary>Runs <paramref name="action"/> while the check of this repository runs, as another user would.</summary>
    public void During(string repo, Func<Task> action) => _during[repo] = action;

    public IReadOnlyList<(ProviderConfig Connection, bool MustProveAccess)> AskedFor(string repo) =>
        _asked.Where(a => a.Connection.Settings.GetValueOrDefault(ProviderSettingKeys.Repo) == repo).ToList();

    public async Task<UiProviderCheck> CheckAsync(ProviderConfig connection, bool mustProveAccess, CancellationToken ct)
    {
        _asked.Enqueue((connection, mustProveAccess));
        var repo = connection.Settings.GetValueOrDefault(ProviderSettingKeys.Repo) ?? "";
        if (_during.TryRemove(repo, out var action))
            await action();
        return _refused.TryGetValue(repo, out var reason) ? new UiProviderCheck(false, reason) : new UiProviderCheck(true, Passed);
    }
}

/// <summary>A GitHub App that reaches two repositories; records the keys it was given.</summary>
public sealed class FakeGitHubApp : GitHubValidationService
{
    public ConcurrentQueue<string> Keys { get; } = new();

    public override Task<(bool Success, string Message)> ValidateAppCredentialsAsync(
        string apiUrl, string clientId, long installationId, string privateKeyBase64, CancellationToken ct,
        string? owner = null, string? repo = null)
    {
        Keys.Enqueue(privateKeyBase64);
        return Task.FromResult((true, "✅"));
    }

    public override Task<IReadOnlyList<(string FullName, string Owner, string Name)>> ListRepositoriesWithAppAsync(
        string apiUrl, string clientId, long installationId, string privateKeyBase64, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string, string, string)>>([("acme/web", "acme", "web"), ("acme/api", "acme", "api")]);
}
