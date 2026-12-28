using System.Net;
using NGitLab;
using NGitLab.Models;
using Polly;
using Polly.Timeout;
using Serilog;
using CodingAgent.Infrastructure.Resilience;
using CodingAgent.Pipeline.Models;
using PipelineRateLimitExceededException = CodingAgent.Pipeline.Models.RateLimitExceededException;

namespace CodingAgent.Infrastructure.GitLab;

/// <summary>
/// Abstract base class for GitLab providers that share common authentication,
/// client management, resilience, and project validation patterns.
/// Mirrors <see cref="GitHub.GitHubProviderBase"/> for consistency.
/// </summary>
public abstract class GitLabProviderBase : IAsyncDisposable
{
    private const string EnsureAgentLabelsOperation = "EnsureAgentLabels";

    private readonly GitLabClientProvider _clientProvider;
    private readonly ResiliencePipeline _readPipeline;
    private readonly ResiliencePipeline _writePipeline;

    /// <summary>Cached project HTTP clone URL (populated by <see cref="ValidateAsync"/>).</summary>
    private string? _httpUrlToRepo;

    /// <summary>Cached project path with namespace (populated by <see cref="ValidateAsync"/>).</summary>
    private string? _pathWithNamespace;

    /// <summary>Numeric GitLab project identifier used for all API calls.</summary>
    protected int ProjectId { get; }

    /// <summary>GitLab API base URL.</summary>
    protected string ApiUrl { get; }

    /// <summary>
    /// Cached HTTP clone URL for the project (e.g., "https://gitlab.com/group/project.git").
    /// Populated after <see cref="ValidateAsync"/> is called.
    /// </summary>
    protected string? HttpUrlToRepo => _httpUrlToRepo;

    /// <summary>
    /// Cached path with namespace for the project (e.g., "group/project").
    /// Populated after <see cref="ValidateAsync"/> is called.
    /// </summary>
    protected string? PathWithNamespace => _pathWithNamespace;

    // Static initialization of libgit2 ownership validation is handled by
    // RepositoryGitOperations static constructor (triggered on first git operation).

    /// <summary>
    /// Creates a provider with a static access token.
    /// Validates that the token and API URL are non-empty (direct construction validation).
    /// </summary>
    protected GitLabProviderBase(string apiUrl, string accessToken, int projectId)
    {
        if (string.IsNullOrWhiteSpace(apiUrl))
        {
            Log.Error("GitLab provider configuration error: API URL is required but was empty/whitespace");
            throw new ArgumentException("A valid API URL is required.", nameof(apiUrl));
        }
        ValidateApiUrlScheme(apiUrl);
        if (string.IsNullOrWhiteSpace(accessToken))
        {
            Log.Error("GitLab provider configuration error: access token is required but was empty/whitespace");
            throw new ArgumentException("A valid access token is required.", nameof(accessToken));
        }

        ApiUrl = apiUrl;
        ProjectId = projectId;
        _clientProvider = new GitLabClientProvider(apiUrl, accessToken);
        _readPipeline = ResiliencePipelineFactory.CreateGitLabApiPipeline(Log.Logger);
        _writePipeline = ResiliencePipelineFactory.CreateGitLabWritePipeline(Log.Logger);
    }

    /// <summary>
    /// Creates a provider with a dynamic token provider delegate (for OrchestratorProxy token refresh).
    /// Validates that the API URL is non-empty.
    /// </summary>
    protected GitLabProviderBase(string apiUrl, Func<CancellationToken, Task<string>> tokenProvider, int projectId)
    {
        if (string.IsNullOrWhiteSpace(apiUrl))
        {
            Log.Error("GitLab provider configuration error: API URL is required but was empty/whitespace");
            throw new ArgumentException("A valid API URL is required.", nameof(apiUrl));
        }
        ValidateApiUrlScheme(apiUrl);
        ArgumentNullException.ThrowIfNull(tokenProvider);

        ApiUrl = apiUrl;
        ProjectId = projectId;
        _clientProvider = new GitLabClientProvider(apiUrl, tokenProvider);
        _readPipeline = ResiliencePipelineFactory.CreateGitLabApiPipeline(Log.Logger);
        _writePipeline = ResiliencePipelineFactory.CreateGitLabWritePipeline(Log.Logger);
    }

    /// <summary>
    /// Creates a provider with a pre-built <see cref="IGitLabClient"/> for testing.
    /// </summary>
    private protected GitLabProviderBase(IGitLabClient client, int projectId)
    {
        ArgumentNullException.ThrowIfNull(client);

        ApiUrl = string.Empty;
        ProjectId = projectId;
        _clientProvider = new GitLabClientProvider(client);
        _readPipeline = ResiliencePipelineFactory.CreateGitLabApiPipeline(Log.Logger);
        _writePipeline = ResiliencePipelineFactory.CreateGitLabWritePipeline(Log.Logger);
    }

    /// <summary>
    /// Returns an <see cref="IGitLabClient"/> configured with a current token.
    /// </summary>
    protected Task<IGitLabClient> GetClientAsync(CancellationToken ct)
        => _clientProvider.GetClientAsync(ct);

    /// <summary>
    /// Returns a current token string for LibGit2Sharp operations (clone, push).
    /// </summary>
    protected Task<string> GetTokenAsync(CancellationToken ct)
        => _clientProvider.GetTokenAsync(ct);

    /// <summary>
    /// Creates the missing ones of <paramref name="labels"/>. An existing one without a description gets ours and our
    /// color; a label a person described stays as it is. Issues and merge requests share one list, which includes the
    /// labels of the project's groups.
    /// </summary>
    public async Task<bool> EnsureAgentLabelsAsync(IReadOnlySet<string> labels, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(labels);
        var existing = await ExecuteWithResilienceAsync(
            client => Task.Run(() => client.Labels.ForProject(ProjectId).ToList(), ct), EnsureAgentLabelsOperation, ct);

        var allExist = true;
        foreach (var (name, color, description) in AgentLabels.Definitions.Where(d => labels.Contains(d.Name)))
        {
            var label = existing.Find(l => string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase));
            if (label is not null && !string.IsNullOrEmpty(label.Description))
                continue;
            try
            {
                await ExecuteWriteWithResilienceAsync(
                    client => Task.Run(() => label is null
                        ? client.Labels.CreateProjectLabel(ProjectId, new ProjectLabelCreate { Name = name, Color = $"#{color}", Description = description })
                        : client.Labels.EditProjectLabel(ProjectId, new ProjectLabelEdit { Name = label.Name, Color = $"#{color}", Description = description }), ct),
                    EnsureAgentLabelsOperation, ct);
            }
            catch (GitLabException ex) when (label is null && ex.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.BadRequest)
            {
                // Created by someone else in the meantime (409 Conflict, or 400 with an "already exists" message)
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                Log.Warning(ex, "Failed to create or describe agent label '{LabelName}' in project {ProjectId}", name, ProjectId);
                allExist &= label is not null;
            }
        }
        return allExist;
    }

    /// <summary>
    /// Validates the provider configuration by retrieving project metadata from the GitLab API.
    /// Caches <c>http_url_to_repo</c> and <c>path_with_namespace</c> for subsequent operations.
    /// </summary>
    public virtual async Task ValidateAsync(CancellationToken ct)
    {
        try
        {
            var project = await ExecuteWithResilienceAsync(
                async client =>
                {
                    var projectClient = client.Projects;
                    return await Task.Run(() => projectClient[ProjectId], ct);
                },
                "ValidateProject", ct);

            _httpUrlToRepo = project.HttpUrl;
            _pathWithNamespace = project.PathWithNamespace;
        }
        catch (GitLabException ex) when (ex.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new InvalidOperationException(
                $"Authentication or authorization failure for GitLab project {ProjectId}. " +
                $"Verify the access token has sufficient permissions.", ex);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            throw new InvalidOperationException(
                $"GitLab project {ProjectId} not found or not accessible. " +
                $"Verify the project ID and access token permissions.", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new InvalidOperationException(
                $"Unable to connect to GitLab API at '{ApiUrl}'. " +
                $"Verify the API URL is correct and the server is reachable.", ex);
        }
        catch (TimeoutRejectedException ex)
        {
            throw new InvalidOperationException(
                $"GitLab API request timed out for project {ProjectId} at '{ApiUrl}'.", ex);
        }
    }

    /// <summary>
    /// Executes an async NGitLab API call with resilience (retry on transient errors) and rate limit handling.
    /// Acquires a fresh client inside the retry loop to ensure token freshness on retry.
    /// </summary>
    protected async Task<T> ExecuteWithResilienceAsync<T>(
        Func<IGitLabClient, Task<T>> operation, string operationName, CancellationToken ct)
    {
        var context = ResilienceContextPool.Shared.Get(operationName, ct);
        try
        {
            return await _readPipeline.ExecuteAsync(async ctx =>
            {
                var client = await GetClientAsync(ctx.CancellationToken);
                return await operation(client);
            }, context);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            // NGitLab does not expose Retry-After header — estimate reset time
            var resetAt = DateTimeOffset.UtcNow.AddSeconds(60);
            Log.Warning(ex, "GitLab API rate limit exceeded, reset at {Reset}", resetAt);
            throw new PipelineRateLimitExceededException(resetAt, ex);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    /// <summary>
    /// Executes a void-returning async NGitLab API call with resilience and rate limit handling.
    /// </summary>
    protected async Task ExecuteWithResilienceAsync(
        Func<IGitLabClient, Task> operation, string operationName, CancellationToken ct)
    {
        await ExecuteWithResilienceAsync(async client =>
        {
            await operation(client);
            return true;
        }, operationName, ct);
    }

    /// <summary>
    /// Executes a synchronous NGitLab API call wrapped in <see cref="Task.Run"/> with resilience.
    /// Used for NGitLab methods that only offer synchronous variants.
    /// The Polly pipeline timeout (30s) enforces the cancellation deadline.
    /// </summary>
    protected async Task<T> ExecuteWithResilienceAsync<T>(
        Func<IGitLabClient, T> operation, string operationName, CancellationToken ct)
    {
        return await ExecuteWithResilienceAsync(
            async client => await Task.Run(() => operation(client), ct),
            operationName, ct);
    }

    /// <summary>
    /// Executes an async NGitLab write operation with resilience (fewer retries, only 5xx retried).
    /// </summary>
    protected async Task<T> ExecuteWriteWithResilienceAsync<T>(
        Func<IGitLabClient, Task<T>> operation, string operationName, CancellationToken ct)
    {
        var context = ResilienceContextPool.Shared.Get(operationName, ct);
        try
        {
            return await _writePipeline.ExecuteAsync(async ctx =>
            {
                var client = await GetClientAsync(ctx.CancellationToken);
                return await operation(client);
            }, context);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var resetAt = DateTimeOffset.UtcNow.AddSeconds(60);
            Log.Warning(ex, "GitLab API rate limit exceeded, reset at {Reset}", resetAt);
            throw new PipelineRateLimitExceededException(resetAt, ex);
        }
        finally
        {
            ResilienceContextPool.Shared.Return(context);
        }
    }

    /// <summary>
    /// Executes a void-returning async NGitLab write operation with resilience.
    /// </summary>
    protected async Task ExecuteWriteWithResilienceAsync(
        Func<IGitLabClient, Task> operation, string operationName, CancellationToken ct)
    {
        await ExecuteWriteWithResilienceAsync(async client =>
        {
            await operation(client);
            return true;
        }, operationName, ct);
    }

    /// <summary>
    /// Executes a synchronous NGitLab write operation wrapped in <see cref="Task.Run"/> with resilience.
    /// </summary>
    protected async Task<T> ExecuteWriteWithResilienceAsync<T>(
        Func<IGitLabClient, T> operation, string operationName, CancellationToken ct)
    {
        return await ExecuteWriteWithResilienceAsync(
            async client => await Task.Run(() => operation(client), ct),
            operationName, ct);
    }

    /// <summary>
    /// Parses a string issue/MR identifier into a numeric IID.
    /// </summary>
    protected static int ParseIdentifier(string identifier, string entityType = "issue")
    {
        if (!int.TryParse(identifier, out var iid))
        {
            Log.Warning("Invalid {EntityType} identifier '{Identifier}' — expected numeric IID", entityType, identifier);
            throw new ArgumentException(
                $"Invalid {entityType} identifier: '{identifier}'. Expected a numeric IID.",
                nameof(identifier));
        }
        return iid;
    }

    /// <inheritdoc />
    public virtual async ValueTask DisposeAsync()
    {
        await _clientProvider.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Validates that the API URL uses an HTTP or HTTPS scheme.
    /// Rejects file://, ftp://, and other non-HTTP schemes.
    /// </summary>
    private static void ValidateApiUrlScheme(string apiUrl)
    {
        if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != "https" && uri.Scheme != "http"))
        {
            throw new ArgumentException(
                $"API URL must use https:// or http:// scheme. Got: '{apiUrl[..Math.Min(apiUrl.Length, 200)]}'.",
                nameof(apiUrl));
        }
    }

    /// <summary>
    /// Tells whether authors are on the project: the token's own user, or a member, inherited included, with
    /// Developer or higher. Create one per listing: it caches by user ID for its own lifetime. A user who is
    /// not a member is not verified. Any other failure propagates, so a transient failure fails the listing
    /// and never reads as "not verified". With <paramref name="lookUpMembers"/> false only the token's own user is
    /// verified: GitLab's issue list says nothing about the author's role, so a member costs one request each.
    /// </summary>
    protected sealed class AuthorVerifier(GitLabProviderBase provider, bool lookUpMembers = true)
    {
        private readonly Dictionary<long, bool> _known = [];
        private long? _ownUserId;

        /// <summary>Same as <see cref="VerifyAsync"/>. The name the PR comment mappings use.</summary>
        public Task<bool> IsVerifiedAsync(long? authorId, CancellationToken ct) => VerifyAsync(authorId, ct);

        public async Task<bool> VerifyAsync(long? authorId, CancellationToken ct)
        {
            if (authorId is not { } id)
                return false;
            if (_known.TryGetValue(id, out var known))
                return known;

            _ownUserId ??= (await provider.ExecuteWithResilienceAsync(
                client => client.Users.GetCurrentUserAsync(ct), "GetCurrentUser", ct)).Id;

            var verified = id == _ownUserId || (lookUpMembers && await IsDeveloperOrHigherAsync(id, ct));
            _known[id] = verified;
            return verified;
        }

        private async Task<bool> IsDeveloperOrHigherAsync(long userId, CancellationToken ct)
        {
            try
            {
                var member = await provider.ExecuteWithResilienceAsync(
                    client => client.Members.GetMemberOfProjectAsync(provider.ProjectId, userId, includeInheritedMembers: true, ct),
                    "GetProjectMember", ct);
                return member is not null && member.AccessLevel >= (int)AccessLevel.Developer;
            }
            catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }
        }
    }
}
