using System.Collections.Concurrent;
using Octokit;
using Polly;
using Serilog;
using CodingAgent.Infrastructure.Resilience;
using CodingAgent.Pipeline.Models;
using PipelineRateLimitExceededException = CodingAgent.Pipeline.Models.RateLimitExceededException;

namespace CodingAgent.Infrastructure.GitHub;

/// <summary>
/// Base class for GitHub providers that share common authentication,
/// client management, and repository validation patterns.
/// </summary>
public abstract class GitHubProviderBase : IAsyncDisposable
{
    private const string OutcomeTag = "outcome";
    private const string EnsureAgentLabelsOperation = "EnsureAgentLabels";

    private readonly GitHubClientProvider _clientProvider;
    private readonly ResiliencePipeline _resiliencePipeline;
    private readonly TimeProvider _timeProvider;

    private static readonly HashSet<string> VerifiedAssociations =
        new(StringComparer.OrdinalIgnoreCase) { "OWNER", "MEMBER", "COLLABORATOR" };

    private static readonly HashSet<string> WritePermissions =
        new(StringComparer.OrdinalIgnoreCase) { "admin", "maintain", "write" };

    /// <summary>Permission lookups of this provider instance, by login.</summary>
    private readonly ConcurrentDictionary<string, bool> _repositoryWriters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Repository owner.</summary>
    protected string Owner { get; }

    /// <summary>Repository name.</summary>
    protected string Repo { get; }

    protected GitHubProviderBase(GitHubConnectionInfo connection, string token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(token);
        _clientProvider = new GitHubClientProvider(connection.ApiUrl, token);
        Owner = connection.Owner;
        Repo = connection.Repo;
        _resiliencePipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(Log.Logger);
        _timeProvider = TimeProvider.System;
    }

    protected GitHubProviderBase(GitHubConnectionInfo connection, Func<CancellationToken, Task<string>> tokenProvider)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(tokenProvider);
        _clientProvider = new GitHubClientProvider(connection.ApiUrl, tokenProvider);
        Owner = connection.Owner;
        Repo = connection.Repo;
        _resiliencePipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(Log.Logger);
        _timeProvider = TimeProvider.System;
    }

    protected GitHubProviderBase(GitHubConnectionInfo connection, IGitHubClient client)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(client);
        _clientProvider = new GitHubClientProvider(client);
        Owner = connection.Owner;
        Repo = connection.Repo;
        _resiliencePipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(Log.Logger);
        _timeProvider = TimeProvider.System;
    }

    protected GitHubProviderBase(GitHubConnectionInfo connection, IGitHubClient client, string token)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(token);
        _clientProvider = new GitHubClientProvider(client, token);
        Owner = connection.Owner;
        Repo = connection.Repo;
        _resiliencePipeline = ResiliencePipelineFactory.CreateGitHubApiPipeline(Log.Logger);
        _timeProvider = TimeProvider.System;
    }

    /// <summary>API base URL from the client provider.</summary>
    protected string? ApiUrl => _clientProvider.ApiUrl;

    /// <summary>
    /// Derives the GraphQL endpoint URI from the configured API URL.
    /// For GitHub.com (api.github.com) → https://api.github.com/graphql.
    /// For GHE (e.g. https://github.example.com/api/v3) → https://github.example.com/api/graphql.
    /// </summary>
    protected Uri DeriveGraphQlUri()
    {
        var apiUrl = (ApiUrl ?? CodingAgent.Pipeline.ProviderSettingKeys.DefaultApiUrl).TrimEnd('/');

        if (apiUrl.EndsWith("/api/v3", StringComparison.OrdinalIgnoreCase))
        {
            return new Uri(apiUrl[..^"/api/v3".Length] + "/api/graphql");
        }

        return new Uri(apiUrl + "/graphql");
    }

    /// <summary>Returns a GitHubClient configured with a current token.</summary>
    protected Task<IGitHubClient> GetClientAsync(CancellationToken ct)
        => _clientProvider.GetClientAsync(ct);

    /// <summary>Returns a current token.</summary>
    protected Task<string> GetTokenAsync(CancellationToken ct)
        => _clientProvider.GetTokenAsync(ct);

    /// <summary>
    /// Creates the missing ones of <paramref name="labels"/>. An existing one without a description gets ours and our
    /// color: GitHub itself creates a label that is first used on an issue, in gray. A label a person described stays as
    /// it is. Issues and pull requests share one list.
    /// </summary>
    public async Task<bool> EnsureAgentLabelsAsync(IReadOnlySet<string> labels, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var existing = (await ExecuteWithResilienceAsync(
                client => client.Issue.Labels.GetAllForRepository(Owner, Repo), EnsureAgentLabelsOperation, ct))
            .ToDictionary(l => l.Name, StringComparer.OrdinalIgnoreCase);

        var allExist = true;
        foreach (var (name, color, description) in AgentLabels.Definitions.Where(d => labels.Contains(d.Name)))
        {
            var isMissing = !existing.TryGetValue(name, out var label);
            if (!isMissing && !string.IsNullOrEmpty(label!.Description))
                continue;
            try
            {
                await ExecuteWithResilienceAsync(
                    client => isMissing
                        ? client.Issue.Labels.Create(Owner, Repo, new NewLabel(name, color) { Description = description })
                        : client.Issue.Labels.Update(Owner, Repo, name, new LabelUpdate(name, color) { Description = description }),
                    EnsureAgentLabelsOperation, ct);
            }
            catch (ApiValidationException)
            {
                // Created by someone else in the meantime
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning(ex, "Failed to create or describe agent label {LabelName} on {Owner}/{Repo}", name, Owner, Repo);
                allExist &= !isMissing;
            }
        }
        return allExist;
    }

    /// <summary>
    /// The part of <see cref="IsVerifiedAuthorAsync"/> that needs no request: the association and the account type.
    /// False can still be a private organization member.
    /// </summary>
    protected static bool IsVerifiedByListing(string? authorAssociation, bool isBotAccount) =>
        isBotAccount || (authorAssociation is not null && VerifiedAssociations.Contains(authorAssociation));

    /// <summary>
    /// Whether an author is on the repository: <paramref name="authorAssociation"/> is OWNER, MEMBER or
    /// COLLABORATOR, or the account is a bot, or the repository permission is admin, maintain or write. The
    /// permission is read at most once per login per provider instance, since private organization members
    /// are reported as CONTRIBUTOR or NONE. A login that does not exist is not verified, and neither is an
    /// author when this token may not ask, since it has no push access. Any other failure of the lookup
    /// propagates: the caller's listing fails, so a transient failure never reads as "not verified".
    /// </summary>
    /// <param name="authorAssociation">The raw string. Pass <c>StringValue</c>, never <c>Value</c>, which throws on values such as MANNEQUIN.</param>
    /// <param name="isBotAccount">The account type the provider reports. Never derive this from the login.</param>
    protected async Task<bool> IsVerifiedAuthorAsync(
        string? authorAssociation, bool isBotAccount, string? login, CancellationToken ct)
    {
        if (IsVerifiedByListing(authorAssociation, isBotAccount))
            return true;
        if (string.IsNullOrEmpty(login))
            return false;
        if (_repositoryWriters.TryGetValue(login, out var known))
            return known;
        // TODO: The TryGetValue/store pattern is not atomic across concurrent async calls. Two concurrent
        // ListCommentsAsync calls on the same provider instance can both pass the TryGetValue check before
        // either completes, resulting in duplicate ReviewPermission API calls for the same login. The
        // documented guarantee "at most once per login per provider instance" is therefore best-effort under
        // concurrency. Storing Task<bool> instead of bool is the standard fix for this pattern; defer until
        // concurrent dispatches against the same provider instance are common enough to warrant the added
        // complexity. Data is always correct: both callers store the same value.

        bool isWriter;
        try
        {
            var response = await ExecuteWithResilienceAsync(
                client => client.Repository.Collaborator.ReviewPermission(Owner, Repo, login),
                "GetCollaboratorPermission", ct);
            isWriter = response.Permission is not null && WritePermissions.Contains(response.Permission);
        }
        catch (NotFoundException)
        {
            isWriter = false; // Not a user. Not retried by the resilience pipeline.
        }
        catch (ForbiddenException ex) when (ex.Message.Contains("push access", StringComparison.OrdinalIgnoreCase))
        {
            isWriter = false; // This token may not ask. Not transient: the association alone decides.
            // TODO: This relies on GitHub's exact error message text ("Must have push access to view
            // collaborator permission."), which is not part of a versioned contract. If GitHub changes this
            // message, tokens without push access will throw an unhandled ForbiddenException from
            // ListCommentsAsync instead of returning IsVerified = false. Monitor GitHub API changelog if
            // this behaviour is ever reported as broken for PAT users without push access.
        }

        _repositoryWriters[login] = isWriter;
        return isWriter;
    }

    /// <inheritdoc />
    public virtual async Task ValidateAsync(CancellationToken ct)
    {
        await ExecuteWithResilienceAsync(
            async client => { await client.Repository.Get(Owner, Repo); return true; },
            "ValidateRepository", ct);
    }

    /// <summary>
    /// Parses a string issue/PR identifier into a numeric issue number.
    /// </summary>
    protected static int ParseIdentifier(string identifier, string entityType = "issue")
    {
        if (!int.TryParse(identifier, out var issueNumber))
        {
            Log.Warning("Invalid {EntityType} identifier '{Identifier}' — expected numeric IID", entityType, identifier);
            throw new ArgumentException(
                $"Invalid {entityType} identifier: '{identifier}'. Expected a numeric IID.",
                nameof(identifier));
        }
        return issueNumber;
    }

    private static readonly TimeSpan DefaultRateLimitWait = TimeSpan.FromSeconds(60);

    private const string RateLimitLogMessage = "GitHub API rate limit exceeded, reset at {Reset}";

    /// <summary>
    /// Executes an Octokit API call with resilience (retry on transient errors) and rate limit handling.
    /// Acquires a fresh client inside the retry loop to ensure token freshness on retry.
    /// </summary>
    /// <param name="operation">The API operation to execute.</param>
    /// <param name="operationName">Name tag for <c>github.api.requests</c> metric.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="isGraphQL">
    /// Pass <c>true</c> for lambdas that make GraphQL mutations (e.g. <c>markPullRequestReadyForReview</c>,
    /// <c>convertPullRequestToDraft</c>). This causes rate-limit headroom to be stored under the
    /// <c>resource=graphql</c> tag rather than <c>resource=core</c>.
    /// Default is <c>false</c> (REST API calls consume the <c>core</c> quota).
    /// </param>
    protected async Task<T> ExecuteWithResilienceAsync<T>(
        Func<IGitHubClient, Task<T>> operation, string operationName, CancellationToken ct,
        bool isGraphQL = false)
    {
        var context = ResilienceContextPool.Shared.Get(operationName, ct);
        // Authorization failure is propagated to the caller for handling and logging.
        // Logging here would cause duplicate log entries since callers already handle this exception.
        try
        {
            return await _resiliencePipeline.ExecuteAsync(async ctx =>
            {
                var client = await GetClientAsync(ctx.CancellationToken);
                try
                {
                    var result = await operation(client);

                    // Capture rate-limit info before the transient client is discarded.
                    // GetLastApiInfo() returns null if the client has not made any calls yet
                    // (e.g. when the Polly lambda itself never reached the API call).
                    CaptureRateLimitInfo(client, isGraphQL);

                    GitHubTelemetry.ApiRequests.Add(1,
                        new KeyValuePair<string, object?>("operation", operationName),
                        new KeyValuePair<string, object?>(OutcomeTag, "success"));
                    return result;
                }
                catch (Octokit.NotFoundException)
                {
                    // Not retried by Polly — record once and re-throw bare.
                    // Do NOT wrap in PipelineRateLimitExceededException.
                    GitHubTelemetry.ApiRequests.Add(1,
                        new KeyValuePair<string, object?>("operation", operationName),
                        new KeyValuePair<string, object?>(OutcomeTag, "not_found"));
                    throw;
                }
                catch (Octokit.RateLimitExceededException)
                {
                    // Octokit keeps the headers of a refused call too, so the gauge shows the used-up quota.
                    CaptureRateLimitInfo(client, isGraphQL);

                    // Retried by Polly — emitted once per attempt.
                    GitHubTelemetry.ApiRequests.Add(1,
                        new KeyValuePair<string, object?>("operation", operationName),
                        new KeyValuePair<string, object?>(OutcomeTag, "rate_limited"));
                    throw;
                }
                catch (AbuseException)
                {
                    // Retried by Polly — emitted once per attempt.
                    GitHubTelemetry.ApiRequests.Add(1,
                        new KeyValuePair<string, object?>("operation", operationName),
                        new KeyValuePair<string, object?>(OutcomeTag, "rate_limited"));
                    throw;
                }
                catch (Exception)
                {
                    // Covers AuthorizationException (retried up to 3 times — emitted per attempt),
                    // transient HttpRequestException, 5xx ApiException, and any other exception.
                    GitHubTelemetry.ApiRequests.Add(1,
                        new KeyValuePair<string, object?>("operation", operationName),
                        new KeyValuePair<string, object?>(OutcomeTag, "error"));
                    throw;
                }
            }, context);
        }
        catch (Octokit.RateLimitExceededException ex)
        {
            Log.Warning(ex, RateLimitLogMessage, ex.Reset);
            throw new PipelineRateLimitExceededException(ex.Reset, ex);
        }
        catch (AbuseException ex)
        {
            var resetAt = ex.RetryAfterSeconds.HasValue
                ? _timeProvider.GetUtcNow().AddSeconds(ex.RetryAfterSeconds.Value)
                : _timeProvider.GetUtcNow().Add(DefaultRateLimitWait);
            Log.Warning(ex, RateLimitLogMessage, resetAt);
            throw new PipelineRateLimitExceededException(resetAt, ex);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    /// <summary>
    /// Executes a void-returning Octokit API call with resilience and rate limit handling.
    /// </summary>
    protected async Task ExecuteWithResilienceAsync(
        Func<IGitHubClient, Task> operation, string operationName, CancellationToken ct,
        bool isGraphQL = false)
    {
        await ExecuteWithResilienceAsync(async client =>
        {
            await operation(client);
            return true;
        }, operationName, ct, isGraphQL);
    }

    /// <summary>
    /// Captures rate-limit remaining value from the client's last API response and stores it in
    /// <see cref="GitHubTelemetry"/> for the observable gauge.
    /// Must be called inside the Polly lambda, before the transient client is discarded.
    /// </summary>
    private static void CaptureRateLimitInfo(IGitHubClient client, bool isGraphQL)
    {
        var remaining = client.GetLastApiInfo()?.RateLimit?.Remaining;
        if (remaining.HasValue)
            GitHubTelemetry.UpdateRateLimit(isGraphQL ? "graphql" : "core", remaining.Value);
    }

    /// <summary>
    /// Executes an Octokit API call with consistent rate limit exception handling.
    /// Catches <see cref="Octokit.RateLimitExceededException"/> and <see cref="AbuseException"/>,
    /// wrapping them in <see cref="PipelineRateLimitExceededException"/>.
    /// </summary>
    protected async Task<T> ExecuteWithRateLimitHandlingAsync<T>(Func<Task<T>> apiCall)
    {
        try
        {
            return await apiCall();
        }
        catch (Octokit.RateLimitExceededException ex)
        {
            Log.Warning(ex, RateLimitLogMessage, ex.Reset);
            throw new PipelineRateLimitExceededException(ex.Reset, ex);
        }
        catch (AbuseException ex)
        {
            var resetAt = ex.RetryAfterSeconds.HasValue
                ? _timeProvider.GetUtcNow().AddSeconds(ex.RetryAfterSeconds.Value)
                : _timeProvider.GetUtcNow().Add(DefaultRateLimitWait);
            Log.Warning(ex, RateLimitLogMessage, resetAt);
            throw new PipelineRateLimitExceededException(resetAt, ex);
        }
    }

    /// <summary>
    /// Executes a void-returning Octokit API call with consistent rate limit exception handling.
    /// </summary>
    protected async Task ExecuteWithRateLimitHandlingAsync(Func<Task> apiCall)
    {
        try
        {
            await apiCall();
        }
        catch (Octokit.RateLimitExceededException ex)
        {
            Log.Warning(ex, RateLimitLogMessage, ex.Reset);
            throw new PipelineRateLimitExceededException(ex.Reset, ex);
        }
        catch (AbuseException ex)
        {
            var resetAt = ex.RetryAfterSeconds.HasValue
                ? _timeProvider.GetUtcNow().AddSeconds(ex.RetryAfterSeconds.Value)
                : _timeProvider.GetUtcNow().Add(DefaultRateLimitWait);
            Log.Warning(ex, RateLimitLogMessage, resetAt);
            throw new PipelineRateLimitExceededException(resetAt, ex);
        }
    }

    /// <inheritdoc />
    public virtual ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return ValueTask.CompletedTask;
    }
}
