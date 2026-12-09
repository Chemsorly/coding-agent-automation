using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using OpenTelemetry.Trace;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Orchestration;

/// <summary>
/// Generates short-lived GitHub installation access tokens scoped to specific repositories
/// with minimal permissions (<c>contents: write</c>, <c>pull_requests: write</c>, <c>actions: read</c>).
/// Agents receive these tokens instead of the GitHub App private key.
/// Registered as a singleton in DI.
/// </summary>
public sealed partial class TokenVendingService : ITokenVendingService
{
    private readonly ILogger _logger;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;

    // ── In-process token cache ───────────────────────────────────────────
    // GitHub installation tokens are valid for up to 1 hour. Caching them here
    // prevents redundant GitHub API calls during assignment polling and agent
    // token-refresh requests within the same process.
    //
    // Design: SemaphoreSlim per cache key (single-flight) + double-check pattern.
    // This mirrors GitHubAppAuthService and avoids the Lazy<Task> footgun where a
    // faulted task is retained indefinitely, preventing retries.
    //
    // Thread-safety: TokenVendingService is registered as a singleton in both
    // hosts (Api, Scheduler). ConcurrentDictionary operations are
    // individually atomic; the SemaphoreSlim gates concurrent mints for the same key.

    private readonly ConcurrentDictionary<TokenCacheKey, TokenCacheEntry> _tokenCache = new();
    private readonly ConcurrentDictionary<TokenCacheKey, SemaphoreSlim> _mintSemaphores = new();

    // Use the shared constant so the server-side cache aligns with the agent-side renewal buffer.
    private static readonly TimeSpan _renewalBuffer = TokenRefreshConstants.RenewalBuffer;

    /// <summary>
    /// Composite cache key that scopes a cached token to a specific GitHub App, installation,
    /// repository, permission set, and GitHub host.
    /// All five dimensions must be included: missing any risks serving a token
    /// with the wrong credentials, the wrong permission scope, or to the wrong host.
    /// </summary>
    private readonly record struct TokenCacheKey(
        string ClientId,
        long InstallationId,
        string? RepoName,
        bool IncludeIssuePermission,
        bool ReadOnly,
        string ApiUrl);

    private readonly record struct TokenCacheEntry(string Token, DateTimeOffset ExpiresAt);

    // ── Internal test helpers ─────────────────────────────────────────────
    // Exposed via InternalsVisibleTo so unit tests can assert on cache size
    // without relying on reflection or whitebox access to private fields.
    internal int CacheCount => _tokenCache.Count;
    internal int SemaphoreCount => _mintSemaphores.Count;

    // Test hook: if non-null, invoked between the expiry check and TryRemove inside
    // TrimExpiredCacheEntries. Allows unit tests to simulate the TOCTOU race
    // (fresh entry stored between check and removal) deterministically without concurrency.
    // Always null in production; only set by unit tests.
    internal Action? OnBeforeCacheRemove;

    // ────────────────────────────────────────────────────────────────────

    public TokenVendingService(ILogger logger, IHttpClientFactory httpClientFactory)
    {
        ArgumentNullException.ThrowIfNull(logger);
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _timeProvider = TimeProvider.System;
    }

    /// <summary>
    /// Internal constructor that accepts an <see cref="HttpClient"/> for testing.
    /// </summary>
    internal TokenVendingService(ILogger logger, HttpClient httpClient, TimeProvider? timeProvider = null)
        : this(logger, new DelegatingHttpClientFactory(httpClient))
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// Generates a short-lived GitHub installation access token scoped to the target repository
    /// with <c>contents: write</c>, <c>pull_requests: write</c>, and <c>actions: read</c> permissions.
    /// Optionally includes <c>issues: write</c> when <paramref name="includeIssuePermission"/> is true
    /// (used for consolidation jobs that create issues directly from the agent).
    ///
    /// Tokens are cached in-process for their lifetime minus a 5-minute renewal buffer.
    /// Concurrent callers for the same key are coalesced into a single HTTP call (single-flight).
    /// </summary>
    /// <param name="repoConfig">Repository provider config containing GitHub App credentials.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="includeIssuePermission">Whether to include issues:write permission (default: false).</param>
    /// <returns>A tuple of the token string and its expiration time.</returns>
    public Task<(string Token, DateTimeOffset ExpiresAt)> GenerateAgentTokenAsync(
        ProviderConfig repoConfig,
        CancellationToken ct,
        bool includeIssuePermission = false)
        => GenerateTokenAsync(repoConfig, readOnly: false, includeIssuePermission, ct);

    /// <summary>
    /// Mints (or returns a cached) installation token. <paramref name="readOnly"/> asks for
    /// <c>contents: read</c> only, for repositories the agent only clones; see
    /// <see cref="GenerateAgentTokenAsync"/> for the default permission set.
    /// </summary>
    private async Task<(string Token, DateTimeOffset ExpiresAt)> GenerateTokenAsync(
        ProviderConfig repoConfig,
        bool readOnly,
        bool includeIssuePermission,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(repoConfig);

        var settings = repoConfig.Settings;

        // Validate required settings before touching the cache so invalid configs
        // throw immediately rather than producing a cache miss and then failing.
        if (!settings.TryGetValue(ProviderSettingKeys.PrivateKeyBase64, out var privateKeyBase64) || string.IsNullOrWhiteSpace(privateKeyBase64))
        {
            _logger.Error("Repository config {ConfigId} is missing 'privateKeyBase64' setting", repoConfig.Id);
            throw new InvalidOperationException("Repository config is missing 'privateKeyBase64' setting");
        }

        if (!settings.TryGetValue(ProviderSettingKeys.ClientId, out var clientId) || string.IsNullOrWhiteSpace(clientId))
        {
            _logger.Error("Repository config {ConfigId} is missing 'clientId' setting", repoConfig.Id);
            throw new InvalidOperationException("Repository config is missing 'clientId' setting");
        }

        if (!settings.TryGetValue(ProviderSettingKeys.InstallationId, out var installationIdStr) || !long.TryParse(installationIdStr, out var installationId))
        {
            _logger.Error("Repository config {ConfigId} is missing or has invalid 'installationId' setting", repoConfig.Id);
            throw new InvalidOperationException("Repository config is missing or invalid 'installationId' setting");
        }

        var apiUrl = settings.TryGetValue(ProviderSettingKeys.ApiUrl, out var url) ? url.TrimEnd('/') : ProviderSettingKeys.DefaultApiUrl;
        settings.TryGetValue(ProviderSettingKeys.Repo, out var repoName);

        var cacheKey = new TokenCacheKey(clientId, installationId, repoName, includeIssuePermission, readOnly, apiUrl);
        var now = _timeProvider.GetUtcNow();

        // ── Fast path: valid cached entry ────────────────────────────────
        // Expired TokenCacheEntry records are removed periodically by TokenCacheHousekeepingService,
        // which calls TrimExpiredCacheEntries() on a background timer.
        if (_tokenCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt - now > _renewalBuffer)
        {
            _logger.Debug(
                "Token cache hit for installation {InstallationId} (expires {ExpiresAt}, remaining {RemainingMin:F1} min)",
                installationId, cached.ExpiresAt, (cached.ExpiresAt - now).TotalMinutes);
            return (cached.Token, cached.ExpiresAt);
        }

        // ── Slow path: acquire per-key semaphore, double-check, then mint ─
        // GetOrAdd is safe here: if two callers race, both may create a SemaphoreSlim,
        // but GetOrAdd returns the winner's instance, so only one semaphore per key is used.
        // The discarded loser instance is never waited on and never acquires a kernel WaitHandle,
        // so the IDisposable leak is negligible in practice.
        // SemaphoreSlim entries are removed (without disposal) periodically by TokenCacheHousekeepingService.
        var sem = _mintSemaphores.GetOrAdd(cacheKey, _ => new SemaphoreSlim(1, 1));
        // TODO [WARNING]: The `await sem.WaitAsync(ct)` call below is placed immediately before the
        // `try` block so that if WaitAsync is cancelled, the OCE propagates *before* entering the try,
        // meaning `finally { sem.Release(); }` is never reached — which is correct because the slot was
        // never acquired. However, this correctness depends on the structural placement of a single
        // await line relative to the try boundary. If a future refactor moves WaitAsync inside the try
        // block without adding an `acquired` guard, sem.Release() will be called on an un-acquired
        // semaphore, throwing SemaphoreFullException and defeating Fix A. The standard guard pattern
        // (an `acquired` flag set right after WaitAsync inside the try, with the finally block only
        // releasing when the flag is set) would make the intent explicit and survive such a
        // refactor. (.NET Specialist warning)
        await sem.WaitAsync(ct);
        try
        {
            // Double-check: another caller may have minted while we waited.
            now = _timeProvider.GetUtcNow();
            if (_tokenCache.TryGetValue(cacheKey, out cached) && cached.ExpiresAt - now > _renewalBuffer)
            {
                _logger.Debug(
                    "Token cache hit (post-semaphore) for installation {InstallationId}",
                    installationId);
                return (cached.Token, cached.ExpiresAt);
            }

            // Mint a fresh token from GitHub.
            var (token, expiresAt) = await MintTokenFromGitHubAsync(cacheKey, clientId, privateKeyBase64, ct);

            // Store in cache. If mint threw, we never reach here, so no faulted entry is stored.
            _tokenCache[cacheKey] = new TokenCacheEntry(token, expiresAt);

            return (token, expiresAt);
        }
        finally
        {
            sem.Release();
        }
    }

    /// <summary>
    /// Removes expired entries from the token cache and removes the corresponding semaphore
    /// entries from the dictionary. Called periodically by <see cref="TokenCacheHousekeepingService"/>.
    ///
    /// Thread-safety: <see cref="ConcurrentDictionary{TKey,TValue}.TryRemove"/> is safe to
    /// call concurrently with the GetOrAdd and assignment operations in
    /// <see cref="GenerateAgentTokenAsync"/>. A semaphore removed here is no longer reachable
    /// via the dictionary; new callers will receive a fresh instance via GetOrAdd.
    ///
    /// Why we do NOT call Dispose() on the removed semaphore:
    /// The disposal race window extends through the entire duration of MintTokenFromGitHubAsync
    /// (an HTTP call), not just until WaitAsync. A concurrent caller may hold the semaphore (past
    /// GetOrAdd and WaitAsync) while the HTTP call is in progress. If we dispose the semaphore here,
    /// the holder's <c>finally { sem.Release(); }</c> throws ObjectDisposedException — propagating
    /// an exception to the caller even though the token was minted successfully, AND permanently
    /// blocking any waiters queued on that instance (Release() is never called for them).
    /// <see cref="SemaphoreSlim"/> whose <see cref="SemaphoreSlim.AvailableWaitHandle"/> has never
    /// been read owns no unmanaged OS handle, so dropping the dictionary reference is sufficient
    /// for GC; no explicit disposal is required. A holder or waiter on the removed instance
    /// completes normally — it simply uses a semaphore instance that is no longer referenced by
    /// the dictionary. A new caller for the same key will get a fresh semaphore via GetOrAdd and
    /// may mint concurrently; both resulting tokens are valid and the last write wins.
    ///
    /// Why we use the value-aware TryRemove overload:
    /// <see cref="ConcurrentDictionary{TKey,TValue}.TryRemove(KeyValuePair{TKey,TValue})"/> only
    /// removes the entry if the current value matches the snapshot taken by TryGetValue. This
    /// prevents the TOCTOU scenario where a concurrent re-mint stores a fresh entry between our
    /// TryGetValue and TryRemove calls — without value-awareness, the fresh entry would be
    /// incorrectly deleted.
    /// </summary>
    internal void TrimExpiredCacheEntries()
    {
        var now = _timeProvider.GetUtcNow();
        foreach (var key in _tokenCache.Keys.ToList())
        {
            if (!(_tokenCache.TryGetValue(key, out var entry) && entry.ExpiresAt <= now))
                continue;

            // Test hook: gives unit tests a seam to inject a concurrent re-mint between the
            // expiry check above and the TryRemove below, simulating the TOCTOU race deterministically.
            // Always null in production.
            OnBeforeCacheRemove?.Invoke();

            if (_tokenCache.TryRemove(new KeyValuePair<TokenCacheKey, TokenCacheEntry>(key, entry)))
            {
                // Remove the semaphore entry so the dictionary does not grow monotonically.
                // Intentionally not disposing: a caller may still hold this semaphore instance.
                // SemaphoreSlim with no AvailableWaitHandle read has no unmanaged resource; dropping
                // the reference is sufficient. Any holder or waiter completes normally.
                _mintSemaphores.TryRemove(key, out _);
            }
        }
    }

    /// <summary>
    /// Performs the actual HTTP call to the GitHub installations API to mint a token.
    /// Separated from <see cref="GenerateAgentTokenAsync"/> to keep the caching logic clear.
    /// Telemetry and error recording live here.
    /// </summary>
    /// <param name="scope">
    /// The token scope (installation, repository, permission set and GitHub host) — the same
    /// tuple that keys the token cache.
    /// </param>
    /// <param name="clientId">GitHub App client ID used as the JWT issuer.</param>
    /// <param name="privateKeyBase64">Base64-encoded GitHub App private key used to sign the JWT.</param>
    /// <param name="ct">Cancellation token.</param>
    private async Task<(string Token, DateTimeOffset ExpiresAt)> MintTokenFromGitHubAsync(
        TokenCacheKey scope,
        string clientId,
        string privateKeyBase64,
        CancellationToken ct)
    {
        var installationId = scope.InstallationId;
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("TokenVending.GenerateToken");

        try
        {
            // Generate JWT (same pattern as GitHubAppAuthService)
            var jwt = GenerateJwt(clientId, privateKeyBase64);

            // Build the scoped token request body
            var requestBody = new TokenRequestBody
            {
                Permissions = BuildPermissions(scope.ReadOnly, scope.IncludeIssuePermission)
            };

            if (!string.IsNullOrWhiteSpace(scope.RepoName))
            {
                requestBody.Repositories = [scope.RepoName];
            }

            var requestJson = JsonSerializer.Serialize(requestBody, TokenRequestJsonContext.Default.TokenRequestBody);
            var requestUrl = $"{scope.ApiUrl}/app/installations/{installationId}/access_tokens";

            using var request = new HttpRequestMessage(HttpMethod.Post, requestUrl);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CodingAgent.Web-TokenVending", "1.0"));
            request.Content = new StringContent(requestJson, Encoding.UTF8, "application/json");

            // Note: do not dispose the HttpClient obtained from IHttpClientFactory —
            // the factory manages handler lifetime. Disposing here would corrupt
            // subsequent calls on the same factory (test scenario) or the same pooled
            // handler (production scenario).
            var httpClient = _httpClientFactory.CreateClient("TokenVending");
            using var response = await httpClient.SendAsync(request, ct);

            if (!response.IsSuccessStatusCode)
            {
                const int MaxErrorBodyLength = 500;
                var errorBody = await response.Content.ReadAsStringAsync(ct);
                var safeErrorBody = errorBody.Length > MaxErrorBodyLength
                    ? errorBody[..MaxErrorBodyLength] + "…"
                    : errorBody;
                _logger.Error("GitHub token exchange failed for installation {InstallationId} with HTTP {StatusCode}: {ErrorBody}",
                    installationId, (int)response.StatusCode, safeErrorBody);
                throw new HttpRequestException(
                    $"GitHub token exchange failed (HTTP {(int)response.StatusCode}): {safeErrorBody}",
                    inner: null,
                    statusCode: response.StatusCode);
            }

            var responseJson = await response.Content.ReadAsStringAsync(ct);

            var tokenResponse = JsonSerializer.Deserialize(responseJson, TokenResponseJsonContext.Default.TokenResponseBody);
            if (tokenResponse is null)
            {
                _logger.Error("Failed to deserialize GitHub token response for installation {InstallationId}", installationId);
                throw new InvalidOperationException("Failed to deserialize token response");
            }

            var expiresAt = DateTimeOffset.Parse(tokenResponse.ExpiresAt, CultureInfo.InvariantCulture);

            _logger.Information(
                "Generated scoped agent token for installation {InstallationId}, expires at {ExpiresAt}",
                installationId, expiresAt);

            return (tokenResponse.Token, expiresAt);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var statusCode = (ex as HttpRequestException)?.StatusCode;
            var spanMessage = statusCode.HasValue
                ? $"GitHub token exchange failed (HTTP {(int)statusCode.Value})"
                : "GitHub token exchange failed";
            activity?.SetStatus(ActivityStatusCode.Error, spanMessage);
            // TODO [WARNING]: AddException wraps the original HttpRequestException as InnerException. The OTel SDK
            // serialises the full exception tree by default, so safeErrorBody (≤501 chars) is still reachable via
            // the inner exception chain in traces. Use activity?.AddException(new Exception(spanMessage)) without
            // an inner exception to fully suppress the truncated body from OTLP backends if required.
            activity?.AddException(new Exception(spanMessage, ex));
            PipelineTelemetry.TokenVendingFailures.Add(1);
            throw;
        }
    }

    /// <inheritdoc cref="ITokenVendingService.PrepareAgentConfigsAsync"/>
    public async Task<IReadOnlyList<ProviderConfig>> PrepareAgentConfigsAsync(
        IReadOnlyList<ProviderConfig> configs,
        string repoConfigId,
        CancellationToken ct,
        bool includeIssuePermission = false,
        IReadOnlySet<string>? readOnlyConfigIds = null)
    {
        ArgumentNullException.ThrowIfNull(configs);
        ArgumentNullException.ThrowIfNull(repoConfigId);

        var result = new List<ProviderConfig>(configs.Count);

        foreach (var config in configs)
            result.Add(await PrepareOneConfigAsync(config, repoConfigId, includeIssuePermission, readOnlyConfigIds, ct));

        return result.AsReadOnly();
    }

    /// <summary>
    /// Prepares one config: a GitHub App config gets a short-lived token, everything else is passed through.
    /// </summary>
    private async Task<ProviderConfig> PrepareOneConfigAsync(
        ProviderConfig config,
        string repoConfigId,
        bool includeIssuePermission,
        IReadOnlySet<string>? readOnlyConfigIds,
        CancellationToken ct)
    {
        // Any config with privateKeyBase64 needs a short-lived token replacement
        // (repo, brain repo, pipeline provider — all may use GitHub App auth)
        if (!config.Settings.ContainsKey(ProviderSettingKeys.PrivateKeyBase64))
            return PreparePassThroughConfig(config);

        return await PrepareGitHubAppConfigAsync(config, repoConfigId, includeIssuePermission, readOnlyConfigIds, ct);
    }

    private async Task<ProviderConfig> PrepareGitHubAppConfigAsync(
        ProviderConfig config,
        string repoConfigId,
        bool includeIssuePermission,
        IReadOnlySet<string>? readOnlyConfigIds,
        CancellationToken ct)
    {
        try
        {
            // A config listed in readOnlyConfigIds gets a contents:read token (e.g. a
            // read-only brain). Everything else about the config is unchanged — it is NOT
            // marked clone-only; secrets and setup steps are preserved.
            var isReadOnly = readOnlyConfigIds is not null && readOnlyConfigIds.Contains(config.Id);
            var (token, expiresAt) = await VendConfigTokenAsync(config, isReadOnly, includeIssuePermission, ct);

            var clonedSettings = new Dictionary<string, string>(config.Settings);
            clonedSettings.Remove(ProviderSettingKeys.PrivateKeyBase64);
            clonedSettings[ProviderSettingKeys.Token] = token;
            clonedSettings[ProviderSettingKeys.TokenExpiresAt] = expiresAt.ToString("O");

            return CloneWithSettings(config, clonedSettings);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Critical provider: primary work repo must have valid credentials.
            // OperationCanceledException is excluded from this catch so that a
            // caller cancellation is not laundered into an "Aborting dispatch" error —
            // a client timeout is not a token-generation failure.
            // TODO: Issue provider configs are not passed to this method (handled separately in PrepareIssueContextAsync).
            //       If issue provider configs are ever added to this path, extend this check to treat them as critical.
            if (config.Id == repoConfigId)
            {
                _logger.Error(ex, "Token generation failed for critical provider {ConfigId} ({DisplayName}). Aborting dispatch.",
                    config.Id, config.DisplayName);
                throw new InvalidOperationException(
                    $"Token generation failed for critical provider '{config.DisplayName}' (ID: {config.Id}): {ex.Message}", ex);
            }

            // Non-critical provider (brain, pipeline, additional repos): degrade gracefully
            // on genuine token-generation failures (invalid PEM, network error, HTTP 5xx).
            // OperationCanceledException is NOT caught here — cancellation propagates so that
            // a torn-down request does not yield a partial config list.
            _logger.Warning(ex, "Failed to generate token for config {ConfigId} ({DisplayName}), stripping private key only",
                config.Id, config.DisplayName);

            var degradedSettings = new Dictionary<string, string>(config.Settings);
            degradedSettings.Remove(ProviderSettingKeys.PrivateKeyBase64);

            return CloneWithSettings(config, degradedSettings);
        }
    }

    private async Task<(string token, DateTimeOffset expiresAt)> VendConfigTokenAsync(
        ProviderConfig config,
        bool isReadOnly,
        bool includeIssuePermission,
        CancellationToken ct)
    {
        return isReadOnly
            ? await GenerateTokenAsync(config, readOnly: true, includeIssuePermission: false, ct)
            : await GenerateAgentTokenAsync(config, ct, includeIssuePermission);
    }

    /// <summary>
    /// Clones a non-GitHub-App config (GitLab PAT / static token), stripping any private key and
    /// copying a GitLab access token to the standard token key.
    /// </summary>
    private static ProviderConfig PreparePassThroughConfig(ProviderConfig config)
    {
        // Clone non-GitHub-App configs as-is (strip any private keys)
        var clonedSettings = new Dictionary<string, string>(config.Settings);
        clonedSettings.Remove(ProviderSettingKeys.PrivateKeyBase64);

        // GitLab: copy AccessToken to standard token key for agent consumption.
        // KNOWN LIMITATION: The GitLab access token is passed through in plaintext.
        // Unlike GitHub App tokens (which are short-lived and scoped), GitLab PATs are
        // long-lived. Recommend using short-lived project access tokens (max 1-day expiry)
        // to minimize exposure if an agent is compromised.
        CopyAccessTokenToTokenKey(clonedSettings);

        return CloneWithSettings(config, clonedSettings);
    }

    /// <summary>
    /// Copies a GitLab <c>accessToken</c> to the standard <c>token</c> key and removes the former.
    /// Used by both the write-token and the read-only-clone preparation paths.
    /// </summary>
    private static void CopyAccessTokenToTokenKey(Dictionary<string, string> settings)
    {
        if (settings.TryGetValue(ProviderSettingKeys.AccessToken, out var accessToken)
            && !string.IsNullOrWhiteSpace(accessToken))
        {
            settings[ProviderSettingKeys.Token] = accessToken;
            settings.Remove(ProviderSettingKeys.AccessToken);
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProviderConfig>> PrepareReadOnlyCloneConfigsAsync(
        IReadOnlyList<ProviderConfig> configs,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(configs);

        var result = new List<ProviderConfig>(configs.Count);

        foreach (var config in configs)
        {
            // Only GitHub App credentials can be narrowed to a read-only token. Anything else (a GitLab access token,
            // a personal access token) keeps its own token, as the job's own repository does; the agent removes it
            // from the clone and turns pushing off there, so nothing is committed or pushed to that repository.
            if (!config.Settings.ContainsKey(ProviderSettingKeys.PrivateKeyBase64))
            {
                var ownSettings = new Dictionary<string, string>(config.Settings);
                CopyAccessTokenToTokenKey(ownSettings);

                result.Add(CloneWithSettings(config, ownSettings, cloneOnly: true));
                continue;
            }

            try
            {
                var (token, expiresAt) = await GenerateTokenAsync(config, readOnly: true, includeIssuePermission: false, ct);

                var clonedSettings = new Dictionary<string, string>(config.Settings);
                clonedSettings.Remove(ProviderSettingKeys.PrivateKeyBase64);
                clonedSettings[ProviderSettingKeys.Token] = token;
                clonedSettings[ProviderSettingKeys.TokenExpiresAt] = expiresAt.ToString("O");

                result.Add(CloneWithSettings(config, clonedSettings, cloneOnly: true));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.Warning(ex, "Failed to generate a read-only token for config {ConfigId} ({DisplayName}); it is not cloned",
                    config.Id, config.DisplayName);
            }
        }

        return result.AsReadOnly();
    }

    /// <summary>
    /// Creates a new <see cref="ProviderConfig"/> copying all properties from the original,
    /// replacing only the <see cref="ProviderConfig.Settings"/> dictionary.
    /// This ensures newer properties (Secrets, SetupSteps, RequiredLabels, etc.) are never
    /// accidentally dropped when cloning configs during token vending.
    /// A <paramref name="cloneOnly"/> repository is never built or run by the job, so it
    /// gets none of its secrets or setup steps.
    /// </summary>
    private static ProviderConfig CloneWithSettings(
        ProviderConfig original, Dictionary<string, string> newSettings, bool cloneOnly = false)
    {
        return new ProviderConfig
        {
            Id = original.Id,
            Kind = original.Kind,
            ProviderType = original.ProviderType,
            DisplayName = original.DisplayName,
            Settings = newSettings,
            RepositoryRole = original.RepositoryRole,
            RequiredLabels = original.RequiredLabels,
            BlacklistedPaths = original.BlacklistedPaths,
            Secrets = cloneOnly ? null : original.Secrets,
            SetupSteps = cloneOnly ? null : original.SetupSteps,
            SteeringContent = original.SteeringContent
        };
    }

    /// <summary>
    /// Generates a JWT signed with the GitHub App's private key.
    /// Delegates to <see cref="CodingAgent.Infrastructure.GitHub.GitHubJwtGenerator"/>.
    /// </summary>
    private static string GenerateJwt(string clientId, string privateKeyBase64)
    {
        return CodingAgent.Pipeline.GitHub.GitHubJwtGenerator.GenerateFromBase64(clientId, privateKeyBase64);
    }

    /// <summary>
    /// Builds the permission set for the token request: <c>contents: read</c> only for read-only
    /// tokens; otherwise <c>contents: write</c>, <c>pull_requests: write</c>, <c>actions: read</c>,
    /// plus <c>issues: write</c> when <paramref name="includeIssuePermission"/> is true.
    /// </summary>
    private static TokenPermissions BuildPermissions(bool readOnly, bool includeIssuePermission)
    {
        if (readOnly)
        {
            return new TokenPermissions { Contents = "read" };
        }

        return new TokenPermissions
        {
            Contents = "write",
            PullRequests = "write",
            Actions = "read",
            Issues = includeIssuePermission ? "write" : null
        };
    }

    // ── JSON serialization types for GitHub API ─────────────────────────

    private sealed class TokenRequestBody
    {
        [JsonPropertyName("permissions")]
        public TokenPermissions? Permissions { get; set; }

        [JsonPropertyName("repositories")]
        public List<string>? Repositories { get; set; }
    }

    private sealed class TokenPermissions
    {
        [JsonPropertyName("contents")]
        public string? Contents { get; set; }

        [JsonPropertyName("pull_requests")]
        public string? PullRequests { get; set; }

        [JsonPropertyName("actions")]
        public string? Actions { get; set; }

        [JsonPropertyName("issues")]
        public string? Issues { get; set; }
    }

    private sealed class TokenResponseBody
    {
        [JsonPropertyName("token")]
        public string Token { get; set; } = "";

        [JsonPropertyName("expires_at")]
        public string ExpiresAt { get; set; } = "";
    }

    [JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonSerializable(typeof(TokenRequestBody))]
    private sealed partial class TokenRequestJsonContext : JsonSerializerContext;

    [JsonSerializable(typeof(TokenResponseBody))]
    private sealed partial class TokenResponseJsonContext : JsonSerializerContext;

    /// <summary>
    /// Wraps a pre-existing <see cref="HttpClient"/> as an <see cref="IHttpClientFactory"/> for testing.
    /// </summary>
    private sealed class DelegatingHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
