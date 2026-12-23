using CodingAgent.Pipeline.Models;

namespace CodingAgent.Orchestration;

/// <summary>
/// Generates short-lived GitHub installation access tokens scoped to specific repositories.
/// Agents receive these tokens instead of the GitHub App private key.
/// </summary>
public interface ITokenVendingService
{
    /// <summary>
    /// Generates a short-lived GitHub installation access token scoped to the target repository with the
    /// permissions of <paramref name="scope"/>.
    /// </summary>
    /// <param name="repoConfig">Repository provider config containing GitHub App credentials.</param>
    /// <param name="scope">The permission set; the caller picks it from the run's stored work item.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A tuple of the token string and its expiration time.</returns>
    Task<(string Token, DateTimeOffset ExpiresAt)> GenerateAgentTokenAsync(
        ProviderConfig repoConfig, RepositoryTokenScope scope, CancellationToken ct);

    /// <summary>
    /// Clones the provided <see cref="ProviderConfig"/> list, replacing <c>privateKeyBase64</c>
    /// with a short-lived <c>token</c> in the Settings dictionary. This ensures agents never
    /// receive the GitHub App private key.
    /// </summary>
    /// <param name="configs">Original provider configs from the configuration store.</param>
    /// <param name="repoConfigId">The run's own repository provider config ID.</param>
    /// <param name="repoScope">
    /// The scope of the run's repository token (<see cref="RepositoryTokenScopes.ForRun"/>). The other GitHub App
    /// configs follow from it: a config in <paramref name="readOnlyConfigIds"/> gets <c>contents: read</c>; the run's
    /// brain (another repository config) keeps the write scope, since a run's brain writes are by design; a pipeline
    /// config gets <see cref="RepositoryTokenScopes.ForPipeline"/>, an issue tracker config
    /// <see cref="RepositoryTokenScopes.ForIssueTracker"/>; anything else <c>contents: read</c>.
    /// </param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="readOnlyConfigIds">
    /// Optional set of provider config IDs whose GitHub App tokens should be minted with
    /// <c>contents: read</c> only. Configs without GitHub App credentials are unaffected.
    /// Pass the brain config's ID when <c>BrainReadOnly</c> is true.
    /// </param>
    /// <returns>Cloned configs with each GitHub App private key replaced by a short-lived token.</returns>
    Task<IReadOnlyList<ProviderConfig>> PrepareAgentConfigsAsync(
        IReadOnlyList<ProviderConfig> configs, string repoConfigId, RepositoryTokenScope repoScope, CancellationToken ct,
        IReadOnlySet<string>? readOnlyConfigIds = null);

    /// <summary>
    /// Prepares the configs of repositories the agent only clones (a project epic's or a project review's other
    /// project repositories). The repository's secrets and setup steps are removed. A GitHub App repository gets a
    /// <c>contents: read</c> token in place of its private key, and is left out when minting fails. Other credentials
    /// (a GitLab access token, a personal access token) cannot be narrowed: such a repository keeps its own token, and
    /// the agent removes it from the clone and turns pushing off there.
    /// </summary>
    Task<IReadOnlyList<ProviderConfig>> PrepareReadOnlyCloneConfigsAsync(
        IReadOnlyList<ProviderConfig> configs, CancellationToken ct);
}
