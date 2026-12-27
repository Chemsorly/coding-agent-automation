using CodingAgent.Contracts.Auth;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using System.Globalization;
using ILogger = Serilog.ILogger;

namespace CodingAgent.AgentGateway;

/// <summary>
/// Handles token refresh logic for agents. Resolves provider configurations from
/// the WorkItem payload in the database, then returns an appropriate token
/// based on the auth mechanism configured.
/// </summary>
internal sealed class AgentTokenRefreshService : IAgentTokenRefreshService
{
    private readonly IAgentHubFacade _facade;
    private readonly ITokenVendingService _tokenVending;
    private readonly ILogger _logger;

    public AgentTokenRefreshService(
        IAgentHubFacade facade,
        ITokenVendingService tokenVending,
        ILogger logger)
    {
        _facade = facade;
        _tokenVending = tokenVending;
        _logger = logger;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The server picks a GitHub App token's scope from the run's stored work item (<see cref="RepositoryTokenScopes"/>),
    /// never from the agent's request: <paramref name="includeIssuePermission"/> neither widens nor narrows it. Only the
    /// repository token of an implementation or a rework run may push; a refactoring scan's carries issue write whatever
    /// it asks for.
    /// </remarks>
    public async Task<TokenRefreshResponse> RefreshTokenAsync(string jobId, ProviderKind providerKind, CancellationToken ct, bool includeIssuePermission = false)
    {
        if (providerKind == ProviderKind.Issue && await ResolveScanTrackerConfigAsync(jobId, ct) is { } trackerConfig)
            return await VendTokenAsync(jobId, providerKind, trackerConfig, brainReadOnly: false, ct);

        var (repoId, brainId) = await ResolveProviderConfigIdsAsync(jobId, ct);
        if (providerKind != ProviderKind.Brain && await IsBrainReviewAsync(jobId, ct))
        {
            _logger.Warning("Token refresh for job {JobId} refused: a brain review gets no {ProviderKind} token", jobId, providerKind);
            throw new HubException($"Job {jobId} is a brain review and gets a token for its brain only.");
        }

        // Use IsNullOrEmpty guards to safely convert raw strings to ProviderConfigId?.
        // Directly casting a null or empty string via (ProviderConfigId?) would invoke the implicit
        // operator which calls ArgumentException.ThrowIfNullOrEmpty — throwing ArgumentException
        // instead of the expected HubException for empty-string cases.
        // NOTE [WARNING]: IsNullOrEmpty does not guard against whitespace-only values (e.g. "   ").
        // A whitespace-only config ID passes the guard, constructs ProviderConfigId("   "), and propagates
        // a whitespace string to GetProviderConfigByIdAsync — which returns null, retries, then throws
        // HubException "Provider config not found" (correct outcome, but with no indication that the ID
        // was whitespace). If ProviderConfigId's constructor calls ThrowIfNullOrEmpty (not ThrowIfNullOrWhiteSpace),
        // the ArgumentException would escape the hub instead of a HubException. Consider using
        // string.IsNullOrWhiteSpace here, or adding a ThrowIfNullOrWhiteSpace guard inside ProviderConfigId.
        var targetConfig = await ResolveTargetConfigAsync(
            jobId, providerKind,
            string.IsNullOrEmpty(repoId) ? null : (ProviderConfigId?)new ProviderConfigId(repoId),
            string.IsNullOrEmpty(brainId) ? null : (ProviderConfigId?)new ProviderConfigId(brainId),
            ct);

        // For brain token refreshes, resolve the effective BrainReadOnly setting so the agent
        // receives a read-only token when the brain is read-only for this run. Fail closed:
        // ResolveBrainReadOnlyAsync returns true when the setting cannot be resolved.
        bool brainReadOnly = false;
        if (providerKind == ProviderKind.Brain)
            brainReadOnly = await _facade.ResolveBrainReadOnlyAsync(new JobId(jobId), ct);

        return await VendTokenAsync(jobId, providerKind, targetConfig, brainReadOnly, ct);
    }

    /// <summary>
    /// The scope of a GitHub App token for <paramref name="providerKind"/>: a brain's is write unless the brain is
    /// read-only (a run's brain writes are by design); the repository token's follows the run type, and the CI token's
    /// and the issue tracker token's from it; any other kind reads only.
    /// </summary>
    private async Task<RepositoryTokenScope> ResolveScopeAsync(
        string jobId, ProviderKind providerKind, bool brainReadOnly, CancellationToken ct)
    {
        if (providerKind == ProviderKind.Brain)
            return brainReadOnly ? RepositoryTokenScope.Read : RepositoryTokenScope.Push;

        if (providerKind is not (ProviderKind.Repository or ProviderKind.Pipeline or ProviderKind.Issue))
            return RepositoryTokenScope.Read;

        var runScope = await ResolveRunScopeAsync(jobId, ct);
        return providerKind switch
        {
            ProviderKind.Pipeline => RepositoryTokenScopes.ForPipeline(runScope),
            ProviderKind.Issue => RepositoryTokenScopes.ForIssueTracker(runScope),
            _ => runScope
        };
    }

    /// <summary>
    /// The tracker a refactoring scan creates its issues in: the issue provider of the template stored with its work
    /// item. Null for every other run. The agent never names the tracker. When the tracker cannot be found there is no
    /// token: one for the code repository would be a token for the wrong repository.
    /// </summary>
    private async Task<ProviderConfig?> ResolveScanTrackerConfigAsync(string jobId, CancellationToken ct)
    {
        var record = await _facade.GetWorkItemRunRecordAsync(new JobId(jobId), ct);
        if (record?.ConsolidationRunType != ConsolidationRunType.RefactoringDetection)
            return null;

        var templates = ProjectIds.Normalize(record.ProjectId) is { } projectId
            ? await _facade.LoadTemplatesForProjectAsync(projectId, ct)
            : [];
        var trackerId = templates.FirstOrDefault(t => t.Id == record.ConsolidationTemplateId)?.IssueProviderId;
        var config = string.IsNullOrEmpty(trackerId)
            ? null
            : await _facade.GetProviderConfigByIdAsync(trackerId, ProviderKind.Issue, ct);
        if (config is not null)
            return config;

        _logger.Warning("Token refresh for job {JobId}: the issue tracker of template {TemplateId} was not found", jobId, record.ConsolidationTemplateId);
        throw new HubException($"The issue tracker of refactoring scan {jobId} was not found");
    }

    /// <summary>
    /// The scope of the run's repository token, from its run type. The in-memory run is built by the API from the
    /// stored work item; when this replica holds none, or holds a consolidation run without its kind (rebuilt after a
    /// restart), the work item's record decides. A failed read of the record throws, so no token goes out; a run
    /// that is in neither gets a read-only token.
    /// </summary>
    private async Task<RepositoryTokenScope> ResolveRunScopeAsync(string jobId, CancellationToken ct)
    {
        var run = _facade.GetRun(jobId);
        if (run is not null && (run.RunType != PipelineRunType.Consolidation || run.ConsolidationType is not null))
            return RepositoryTokenScopes.ForRun(run.RunType, run.ConsolidationType);

        var record = await _facade.GetWorkItemRunRecordAsync(new JobId(jobId), ct);
        if (record is not null)
            return RepositoryTokenScopes.ForWorkItem(record.TaskType, record.ConsolidationRunType);

        _logger.Warning("Token refresh for job {JobId}: the run type is unknown; the token reads only", jobId);
        return RepositoryTokenScope.Read;
    }

    /// <summary>
    /// Whether the job reviews a brain. Its work item names a repository only so that the refresh finds its IDs. The review
    /// reads what the runs of several repositories wrote, so text in there must not be able to get it a repository's token.
    /// </summary>
    private async Task<bool> IsBrainReviewAsync(string jobId, CancellationToken ct)
    {
        var run = _facade.GetRun(jobId);
        if (run is not null && run.RunType != PipelineRunType.Consolidation)
            return false;
        // A run rebuilt after a restart lacks its kind; the work item's record has it.
        var kind = run?.ConsolidationType ?? (await _facade.GetWorkItemRunRecordAsync(new JobId(jobId), ct))?.ConsolidationRunType;
        return kind == ConsolidationRunType.BrainConsolidation;
    }

    private async Task<(string? repoId, string? brainId)> ResolveProviderConfigIdsAsync(
        string jobId, CancellationToken ct)
    {
        var run = _facade.GetRun(jobId);
        if (run is not null)
            return (run.RepoProviderConfigId, run.BrainProviderConfigId);

        // Fallback: resolve from WorkItem payload in DB (no in-memory run found)
        var configIds = await _facade.GetWorkItemProviderConfigIdsAsync(jobId, ct);
        if (configIds is null)
        {
            _logger.Warning("No active run or work item found for job {JobId}", jobId);
            throw new HubException($"No active run or work item found for job {jobId}");
        }

        if (string.IsNullOrEmpty(configIds.Value.RepoProviderConfigId))
        {
            _logger.Warning("WorkItem {JobId} has no repoProviderConfigId in payload", jobId);
            throw new HubException($"WorkItem {jobId} has no repoProviderConfigId in payload");
        }

        return (configIds.Value.RepoProviderConfigId, configIds.Value.BrainProviderConfigId);
    }

    private async Task<ProviderConfig> ResolveTargetConfigAsync(
        string jobId, ProviderKind providerKind,
        ProviderConfigId? repoProviderConfigId, ProviderConfigId? brainProviderConfigId,
        CancellationToken ct)
    {
        // Resolve the correct provider config based on the requested kind.
        // Brain repos need their own scoped token (different repository scope).
        // Brain config lookup uses ProviderKind.Repository as storage kind — brain provider configs
        // are stored as Repository kind with RepositoryRole.Brain.
        if (providerKind == ProviderKind.Brain)
        {
            if (!brainProviderConfigId.HasValue)
            {
                _logger.Warning("Brain token refresh for job {JobId}: brainProviderConfigId is null/empty. Brain sync will be disabled.", jobId);
                throw new HubException($"Brain provider config ID not available for job {jobId}. " +
                    "Brain sync cannot be performed.");
            }

            try
            {
                return await ResolveRepositoryStoredConfigWithRetryAsync(brainProviderConfigId.Value.Value, ct);
            }
            catch (InvalidOperationException ex)
            {
                throw new HubException($"Brain provider config '{brainProviderConfigId.Value.Value}' not found for job {jobId}", ex);
            }
        }

        if (!repoProviderConfigId.HasValue)
        {
            _logger.Warning("Provider config not found for job {JobId} (kind: {ProviderKind})", jobId, providerKind);
            throw new HubException($"Provider config not found for job {jobId} (kind: {providerKind})");
        }

        try
        {
            return await ResolveRepositoryStoredConfigWithRetryAsync(repoProviderConfigId.Value.Value, ct);
        }
        catch (InvalidOperationException ex)
        {
            throw new HubException($"Provider config not found for job {jobId} (kind: {providerKind})", ex);
        }
    }

    /// <summary>
    /// Resolves a <see cref="ProviderKind.Repository"/>-stored provider config (repo or brain),
    /// retrying once on a transient null: the provider config store may have a brief propagation lag.
    /// </summary>
    private async Task<ProviderConfig> ResolveRepositoryStoredConfigWithRetryAsync(string configId, CancellationToken ct)
    {
        // NOTE [WARNING]: If GetProviderConfigByIdAsync throws an exception (rather than
        // returning null) during either attempt, Task.Delay and the second attempt are
        // skipped entirely and the original exception propagates through ResolveRequiredAsync
        // without being caught by the catch (InvalidOperationException) blocks in
        // ResolveTargetConfigAsync — surfacing a raw non-HubException to the SignalR caller.
        // This was also present in the pre-refactor code but is less obvious here because the
        // two-attempt pattern is embedded in a lambda. Fix: catch Exception (not just
        // InvalidOperationException) at the call sites, or wrap exceptions inside the lambda
        // before returning null.
        return await ProviderConfigResolver.ResolveRequiredAsync(
            async () =>
            {
                var cfg = await _facade.GetProviderConfigByIdAsync(configId, ProviderKind.Repository, ct);
                if (cfg is null)
                {
                    await Task.Delay(500, ct);
                    cfg = await _facade.GetProviderConfigByIdAsync(configId, ProviderKind.Repository, ct);
                }
                return cfg;
            },
            configId, ProviderKind.Repository, _logger);
    }

    private async Task<TokenRefreshResponse> VendTokenAsync(
        string jobId, ProviderKind providerKind, ProviderConfig targetConfig, bool brainReadOnly, CancellationToken ct)
    {
        // GitHub App auth: generate a short-lived token via JWT exchange, with the scope the run's
        // stored work item allows (a read-only brain gets contents:read, so a misbehaving agent
        // cannot push to it).
        if (targetConfig.Settings.ContainsKey(ProviderSettingKeys.PrivateKeyBase64))
        {
            var scope = await ResolveScopeAsync(jobId, providerKind, brainReadOnly, ct);
            var (token, expiresAt) = await _tokenVending.GenerateAgentTokenAsync(targetConfig, scope, ct);

            _logger.Information("Token refreshed for job {JobId} (kind: {ProviderKind}, scope: {TokenScope}), expires at {ExpiresAt}",
                jobId, providerKind, scope, expiresAt);

            return new TokenRefreshResponse { Token = token, ExpiresAt = expiresAt };
        }

        // GitLab PAT / static token: return the access token directly (no vending needed)
        // Static tokens have no real expiry — fabricate a far-future sentinel so the
        // agent never attempts to refresh them.
        var staticAccessTokenResponse = TryBuildStaticAccessTokenResponse(jobId, providerKind, targetConfig);
        if (staticAccessTokenResponse is not null)
            return staticAccessTokenResponse;

        // Fallback: check if a pre-vended token already exists in settings.
        // This path is used for GitHub App short-lived tokens written into the 'token' setting
        // at dispatch time. Read the real expiry from 'tokenExpiresAt' when available so the
        // agent can detect proximity to expiry and request a fresh token before the push.
        // Do NOT return a stale GitHub App token — throw so the agent gets an auth error
        // immediately (fail loud) instead of retrying with a token that will never work.
        var preVendedResponse = TryBuildPreVendedTokenResponse(jobId, providerKind, targetConfig);
        if (preVendedResponse is not null)
            return preVendedResponse;

        _logger.Warning("Provider config for job {JobId} (kind: {ProviderKind}) has no supported authentication method", jobId, providerKind);
        throw new HubException($"Provider config for job {jobId} (kind: {providerKind}) has no supported authentication method. " +
            "Expected 'privateKeyBase64' (GitHub App), 'accessToken' (GitLab PAT), or 'token'.");
    }

    /// <summary>
    /// Returns a 24 h-sentinel response for a static GitLab PAT / personal access token stored under
    /// <c>accessToken</c>, or null when there is none.
    /// </summary>
    private TokenRefreshResponse? TryBuildStaticAccessTokenResponse(
        string jobId, ProviderKind providerKind, ProviderConfig targetConfig)
    {
        if (!targetConfig.Settings.TryGetValue(ProviderSettingKeys.AccessToken, out var accessToken)
            || string.IsNullOrWhiteSpace(accessToken))
        {
            return null;
        }

        _logger.Information("Returning static access token for job {JobId} (kind: {ProviderKind})",
            jobId, providerKind);

        return new TokenRefreshResponse { Token = accessToken, ExpiresAt = DateTimeOffset.UtcNow.AddHours(24) };
    }

    /// <summary>
    /// Returns a response for a pre-vended <c>token</c> setting (validating a known expiry), or null
    /// when there is no token. Throws when a present expiry is malformed or the token is expired.
    /// </summary>
    private TokenRefreshResponse? TryBuildPreVendedTokenResponse(
        string jobId, ProviderKind providerKind, ProviderConfig targetConfig)
    {
        if (!targetConfig.Settings.TryGetValue(ProviderSettingKeys.Token, out var existingToken)
            || string.IsNullOrWhiteSpace(existingToken))
        {
            return null;
        }

        // Check whether the token is already expired (or will expire within the renewal buffer).
        // If so, this fallback branch cannot produce a valid token — throw so callers are forced
        // to acquire a fresh one rather than silently retrying with a stale credential.
        //
        // IMPORTANT: The TryGetValue and TryParse checks are intentionally separated.
        // If the key is present but the value is unparseable (e.g. a Unix-epoch integer,
        // empty/whitespace, or locale-formatted date), we must throw rather than fall through
        // to the "no expiry metadata" static-token branch — otherwise an already-expired
        // GitHub App token would be returned with a fabricated 24 h sentinel, silently
        // reintroducing the stale-token bug this fix was designed to eliminate. (CRITICAL fix)
        if (targetConfig.Settings.TryGetValue(ProviderSettingKeys.TokenExpiresAt, out var expiresAtStr))
            return ValidatePreVendedToken(jobId, providerKind, existingToken, expiresAtStr);

        // No expiry metadata — this is a genuinely static token (e.g., a personal access
        // token stored directly in the provider config). Return it with a far-future sentinel.
        // NOTE [WARNING]: This branch is also reachable for GitHub App dispatch tokens written by
        // older dispatch code that does not include 'tokenExpiresAt'. In that case, an already-stale
        // short-lived GitHub App token would be returned with a 24h far-future sentinel, silently
        // reintroducing the original bug for in-flight jobs dispatched before this fix was deployed.
        // Mitigation: check the provider type (GitHub App vs. static) when TokenExpiresAt is absent
        // and throw for GitHub App-typed providers instead of returning a sentinel. (SecurityReviewer)
        _logger.Information("Returning static token for job {JobId} (kind: {ProviderKind}) (no expiry metadata)",
            jobId, providerKind);

        return new TokenRefreshResponse { Token = existingToken, ExpiresAt = DateTimeOffset.UtcNow.AddHours(24) };
    }

    /// <summary>
    /// Returns the pre-vended token with its real expiry, or throws a <see cref="HubException"/> when
    /// <paramref name="expiresAtStr"/> is malformed or the token is expired / within the renewal buffer.
    /// </summary>
    private TokenRefreshResponse ValidatePreVendedToken(
        string jobId, ProviderKind providerKind, string existingToken, string expiresAtStr)
    {
        if (!DateTimeOffset.TryParse(expiresAtStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiresAtParsed))
        {
            var preview = expiresAtStr.Length > 8 ? expiresAtStr[..8] + "..." : expiresAtStr;
            _logger.Warning(
                "Pre-vended token for job {JobId} (kind: {ProviderKind}) has a malformed 'tokenExpiresAt' value " +
                "(len={Length}, prefix='{Prefix}'). Cannot determine expiry — treating as expired to prevent stale-token use.",
                jobId, providerKind, expiresAtStr.Length, preview);
            throw new HubException(
                $"Pre-vended token for job {jobId} (kind: {providerKind}) has a malformed 'tokenExpiresAt' value " +
                "and cannot be validated. The agent must be re-dispatched with a valid provider configuration.");
        }

        var renewalBuffer = TokenRefreshConstants.RenewalBuffer;
        if (expiresAtParsed - DateTimeOffset.UtcNow <= renewalBuffer)
        {
            _logger.Warning(
                "Pre-vended token for job {JobId} (kind: {ProviderKind}) is expired or expiring within {Buffer}. " +
                "Cannot vend stale token — provider config has no GitHub App key to mint a fresh one. " +
                "Ensure the provider uses 'privateKeyBase64' auth for long-running runs.",
                jobId, providerKind, renewalBuffer);
            throw new HubException(
                $"Pre-vended token for job {jobId} (kind: {providerKind}) is expired or expiring imminently " +
                "and no GitHub App key is present to mint a fresh one. The agent must be re-dispatched.");
        }

        _logger.Information("Returning pre-vended token for job {JobId} (kind: {ProviderKind}), expires at {ExpiresAt}",
            jobId, providerKind, expiresAtParsed);

        return new TokenRefreshResponse { Token = existingToken, ExpiresAt = expiresAtParsed };
    }
}
