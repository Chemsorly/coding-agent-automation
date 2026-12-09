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
    public async Task<TokenRefreshResponse> RefreshTokenAsync(string jobId, ProviderKind providerKind, CancellationToken ct, bool includeIssuePermission = false)
    {
        var (repoId, brainId) = await ResolveProviderConfigIdsAsync(jobId, ct);

        // Use IsNullOrEmpty guards to safely convert raw strings to ProviderConfigId?.
        // Directly casting a null or empty string via (ProviderConfigId?) would invoke the implicit
        // operator which calls ArgumentException.ThrowIfNullOrEmpty — throwing ArgumentException
        // instead of the expected HubException for empty-string cases.
        // TODO [WARNING]: IsNullOrEmpty does not guard against whitespace-only values (e.g. "   ").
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

        return await VendTokenAsync(jobId, providerKind, targetConfig, ct, includeIssuePermission, brainReadOnly);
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
        // TODO [WARNING]: If GetProviderConfigByIdAsync throws an exception (rather than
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
        string jobId, ProviderKind providerKind, ProviderConfig targetConfig, CancellationToken ct,
        bool includeIssuePermission = false, bool brainReadOnly = false)
    {
        // GitHub App auth: generate a short-lived scoped token via JWT exchange.
        // For brain provider refreshes when BrainReadOnly is true, vend a read-only token
        // (contents:read) so a misbehaving agent cannot push to a read-only brain.
        if (targetConfig.Settings.ContainsKey(ProviderSettingKeys.PrivateKeyBase64))
        {
            var (token, expiresAt) = await VendGitHubAppTokenAsync(
                jobId, providerKind, targetConfig, ct, includeIssuePermission, brainReadOnly);

            _logger.Information("Token refreshed for job {JobId} (kind: {ProviderKind}), expires at {ExpiresAt}",
                jobId, providerKind, expiresAt);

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

    private async Task<(string token, DateTimeOffset expiresAt)> VendGitHubAppTokenAsync(
        string jobId, ProviderKind providerKind, ProviderConfig targetConfig, CancellationToken ct,
        bool includeIssuePermission, bool brainReadOnly)
    {
        if (brainReadOnly && providerKind == ProviderKind.Brain)
            return await VendReadOnlyBrainTokenAsync(jobId, targetConfig, ct);

        return await _tokenVending.GenerateAgentTokenAsync(targetConfig, ct, includeIssuePermission);
    }

    /// <summary>
    /// Vends a <c>contents:read</c> token for a read-only brain through
    /// <c>PrepareAgentConfigsAsync</c>'s single-item <c>readOnlyConfigIds</c> path.
    /// </summary>
    private async Task<(string token, DateTimeOffset expiresAt)> VendReadOnlyBrainTokenAsync(
        string jobId, ProviderConfig targetConfig, CancellationToken ct)
    {
        // Use the internal read-only path via PrepareAgentConfigsAsync with a single-item
        // readOnlyConfigIds set, which calls GenerateTokenAsync(readOnly: true).
        // NOTE (issue #3573): passing targetConfig.Id as repoConfigId is an accidental coupling —
        // repoConfigId controls the critical-provider error path inside PrepareAgentConfigsAsync
        // (a failure for the config whose Id == repoConfigId throws instead of degrading). Here
        // it happens to be correct because we only pass a single config, but if PrepareAgentConfigsAsync
        // is ever changed to use repoConfigId for permission scoping the brain config would be
        // treated as the work repo. Consider introducing a dedicated low-level API that does not
        // overload repoConfigId with this dual meaning.
        var readOnlySet = new HashSet<string>(StringComparer.Ordinal) { targetConfig.Id };
        var prepared = await _tokenVending.PrepareAgentConfigsAsync(
            [targetConfig], targetConfig.Id, ct, readOnlyConfigIds: readOnlySet);
        if (prepared.Count == 0)
        {
            _logger.Warning("Read-only brain token vending produced no token for job {JobId}; refusing the refresh", jobId);
            throw new HubException("read-only brain token unavailable");
        }

        var prepared0 = prepared[0];
        if (!prepared0.Settings.TryGetValue(ProviderSettingKeys.Token, out var roToken)
            || string.IsNullOrEmpty(roToken))
        {
            _logger.Warning("Read-only brain token vending produced no token for job {JobId}; refusing the refresh", jobId);
            throw new HubException("read-only brain token unavailable");
        }

        var expiresAtStr = prepared0.Settings.TryGetValue(ProviderSettingKeys.TokenExpiresAt, out var ea) ? ea : null;
        var expiresAt = expiresAtStr is not null
            && DateTimeOffset.TryParse(expiresAtStr, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed)
                ? parsed
                : DateTimeOffset.UtcNow.AddHours(1);

        return (roToken, expiresAt);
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
        // TODO [WARNING]: This branch is also reachable for GitHub App dispatch tokens written by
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
