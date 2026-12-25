using CodingAgent.Api.Connections;
using CodingAgent.Contracts.Ui;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.E2ETests.Fakes;

/// <summary>Accepts every connection, as GitHub and GitLab would accept real credentials with the needed rights.</summary>
public sealed class FakeConnectionChecker : IConnectionChecker
{
    public Task<UiProviderCheck> CheckAsync(ProviderConfig connection, bool mustProveAccess, CancellationToken ct) =>
        Task.FromResult(new UiProviderCheck(true, "✅ access proven"));
}

/// <summary>A GitHub App whose credentials always work and that reaches one repository; calls no network.</summary>
public sealed class FakeGitHubValidationService : GitHubValidationService
{
    public override Task<(bool Success, string Message)> ValidateAppCredentialsAsync(
        string apiUrl, string clientId, long installationId, string privateKeyBase64, CancellationToken ct,
        string? owner = null, string? repo = null) =>
        Task.FromResult((true, "✅ access proven"));

    public override Task<IReadOnlyList<(string FullName, string Owner, string Name)>> ListRepositoriesWithAppAsync(
        string apiUrl, string clientId, long installationId, string privateKeyBase64, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string, string, string)>>([("e2e-org/e2e-repo", "e2e-org", "e2e-repo")]);
}
