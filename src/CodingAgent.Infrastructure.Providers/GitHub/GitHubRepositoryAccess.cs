namespace CodingAgent.Infrastructure.GitHub;

/// <summary>
/// The app installation of a repository and its permissions there, as GitHub names them ("read", "write"); null for one the
/// installation does not have.
/// </summary>
/// <param name="FullName">The repository's current name, which differs from the one asked for after a rename.</param>
public sealed record GitHubRepositoryAccess(
    long InstallationId, string FullName, string? Contents, string? PullRequests, string? Issues, string? Actions);
