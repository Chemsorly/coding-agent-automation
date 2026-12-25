using System.Net;
using System.Text.Json;
using NGitLab;
using NGitLab.Models;
using Serilog;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Infrastructure.GitLab;

/// <summary>
/// Result of a GitLab credential and project validation attempt.
/// </summary>
/// <param name="Level">
/// The access level as GitLab numbers it (20 Reporter, 30 Developer, 40 Maintainer); null when the token has no role, which
/// also happens for a public project.
/// </param>
public record GitLabValidationResult(
    bool Success,
    string? ProjectPath,
    string? AccessLevel,
    string? ErrorMessage,
    int? Level = null);

/// <summary>
/// Lightweight service for validating GitLab access tokens and project accessibility.
/// Used by the Settings page GitLab provider form for pre-save validation.
/// </summary>
public class GitLabValidationService
{
    // NGitLab does not know the route that names a token's scopes. No redirects: they would carry the token elsewhere.
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        MaxResponseContentBufferSize = 64 * 1024,
    };

    private readonly ILogger _logger = Log.Logger;

    /// <summary>
    /// Validates that the given access token can authenticate with the GitLab API
    /// and access the specified project. Returns the project path and user access level
    /// on success, or a structured failure message on error.
    /// </summary>
    /// <param name="apiUrl">GitLab API base URL (e.g., "https://gitlab.com").</param>
    /// <param name="accessToken">GitLab personal, project, or group access token.</param>
    /// <param name="projectId">Numeric project identifier as a string.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>A <see cref="GitLabValidationResult"/> indicating success or failure.</returns>
    public virtual async Task<GitLabValidationResult> ValidateAsync(
        string apiUrl, string accessToken, string projectId, CancellationToken ct)
    {
        var inputError = ValidateInputParameters(apiUrl, accessToken, projectId);
        if (inputError is not null)
            return inputError;

        // Input is valid — parse is guaranteed to succeed after ValidateInputParameters
        var numericProjectId = int.Parse(projectId);

        IGitLabClient client;
        try
        {
            client = CreateClient(apiUrl, accessToken);
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Failed to create GitLab client for validation");
            return new GitLabValidationResult(false, null, null,
                $"Failed to create GitLab client: {ex.Message}");
        }

        return await FetchAndMapProjectAsync(client, numericProjectId, apiUrl, ct);
    }

    /// <summary>
    /// Whether the token's user can push to <paramref name="branch"/>, which the project may protect from the role
    /// Developer; null when the branch does not exist.
    /// </summary>
    public virtual async Task<bool?> CanPushAsync(
        string apiUrl, string accessToken, string projectId, string branch, CancellationToken ct)
    {
        var client = CreateClient(apiUrl, accessToken);
        try
        {
            return await Task.Run(() => client.GetRepository(int.Parse(projectId)).Branches[branch].CanPush, ct);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    /// <summary>
    /// The scopes of the token itself; null when the server does not tell, as GitLab before 15.5. A refusal or an error of the
    /// server throws instead: it says nothing about the token.
    /// </summary>
    public virtual async Task<IReadOnlyList<string>?> ScopesAsync(string apiUrl, string accessToken, CancellationToken ct)
    {
        var server = apiUrl.TrimEnd('/');
        if (!server.EndsWith("/api/v4", StringComparison.OrdinalIgnoreCase))
            server += "/api/v4";
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{server}/personal_access_tokens/self");
        request.Headers.Add("PRIVATE-TOKEN", accessToken);
        using var response = await Http.SendAsync(request, ct);
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError)
            throw new HttpRequestException($"GitLab answered {(int)response.StatusCode} when asked for the scopes of the token.", null, response.StatusCode);
        if (response.StatusCode != HttpStatusCode.OK)
            return null;

        try
        {
            using var token = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return token.RootElement.ValueKind == JsonValueKind.Object
                && token.RootElement.TryGetProperty("scopes", out var scopes) && scopes.ValueKind == JsonValueKind.Array
                    ? scopes.EnumerateArray().Select(s => s.ToString()).ToList()
                    : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static GitLabClient CreateClient(string apiUrl, string accessToken) =>
        new(apiUrl, accessToken, new RequestOptions(retryCount: 0, retryInterval: TimeSpan.Zero)
        {
            UserAgent = "CodingAgentAutomation/1.0"
        });

    /// <summary>
    /// Validates all input parameters for <see cref="ValidateAsync"/>.
    /// Returns a failure result if any parameter is invalid, or <c>null</c> if all inputs are valid.
    /// </summary>
    private static GitLabValidationResult? ValidateInputParameters(
        string apiUrl, string accessToken, string projectId)
    {
        if (string.IsNullOrWhiteSpace(apiUrl))
            return new GitLabValidationResult(false, null, null, "API URL is required.");

        // Validate URL scheme — only HTTP/HTTPS allowed
        if (!Uri.TryCreate(apiUrl, UriKind.Absolute, out var parsedUri)
            || (parsedUri.Scheme != "https" && parsedUri.Scheme != "http"))
        {
            var truncatedUrl = apiUrl.Length > 200 ? apiUrl[..200] + "…" : apiUrl;
            return new GitLabValidationResult(false, null, null,
                $"API URL must use https:// or http:// scheme. Got: '{truncatedUrl}'.");
        }

        if (string.IsNullOrWhiteSpace(accessToken))
            return new GitLabValidationResult(false, null, null, "Access token is required.");

        if (string.IsNullOrWhiteSpace(projectId))
            return new GitLabValidationResult(false, null, null, "Project ID is required.");

        if (!int.TryParse(projectId, out _))
            return new GitLabValidationResult(false, null, null,
                $"Invalid project ID: '{projectId}'. Expected a numeric value.");

        return null;
    }

    /// <summary>
    /// Fetches the GitLab project and maps the result to a <see cref="GitLabValidationResult"/>.
    /// Handles per-status-code GitLab exceptions and connectivity errors.
    /// </summary>
    private async Task<GitLabValidationResult> FetchAndMapProjectAsync(
        IGitLabClient client, int numericProjectId, string apiUrl, CancellationToken ct)
    {
        try
        {
            // Task.Run wraps the synchronous NGitLab indexer call. Cancellation relies on
            // the HttpClient.Timeout configured in NGitLab rather than the CancellationToken,
            // because the sync indexer does not accept a token parameter.
            var project = await Task.Run(() => client.Projects[numericProjectId], ct);

            var level = EffectiveLevel(project) ?? await InvitedLevelAsync(client, numericProjectId, ct);
            var accessLevel = MapAccessLevel(level);

            _logger.Information(
                "GitLab validation succeeded for project {ProjectId} ({ProjectPath}), access: {AccessLevel}",
                numericProjectId, project.PathWithNamespace, accessLevel);

            return new GitLabValidationResult(
                true,
                project.PathWithNamespace,
                accessLevel,
                null,
                level);
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.Unauthorized)
        {
            _logger.Warning("GitLab validation failed: invalid credentials for project {ProjectId}", numericProjectId); // NOSONAR S6667 — expected 401; the message says so
            return new GitLabValidationResult(false, null, null,
                "Invalid access token. Verify the token is correct and has not expired.");
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            _logger.Warning("GitLab validation failed: project {ProjectId} not found", numericProjectId); // NOSONAR S6667 — expected 404; the message says so
            return new GitLabValidationResult(false, null, null,
                $"Project {numericProjectId} not found or not accessible. " +
                "Verify the project ID and that the token has access to this project.");
        }
        catch (GitLabException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            _logger.Warning("GitLab validation failed: insufficient permissions for project {ProjectId}", numericProjectId); // NOSONAR S6667 — expected 403; the message says so
            return new GitLabValidationResult(false, null, null,
                $"Access denied for project {numericProjectId}. " +
                "The token lacks sufficient permissions to access this project.");
        }
        catch (HttpRequestException ex)
        {
            var truncatedUrl = apiUrl.Length > 200 ? apiUrl[..200] + "…" : apiUrl;
            _logger.Warning(ex, "GitLab validation failed: connectivity error for {ApiUrl}", truncatedUrl);
            return new GitLabValidationResult(false, null, null,
                $"Unable to connect to GitLab at '{truncatedUrl}'. Verify the URL is correct and the server is reachable.");
        }
        catch (TaskCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // Propagate user-initiated cancellation
        }
        catch (TaskCanceledException ex)
        {
            var truncatedUrl = apiUrl.Length > 200 ? apiUrl[..200] + "…" : apiUrl;
            _logger.Warning(ex, "GitLab validation timed out for {ApiUrl}", truncatedUrl);
            return new GitLabValidationResult(false, null, null,
                $"Request timed out connecting to GitLab at '{truncatedUrl}'.");
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "GitLab validation failed with unexpected error for project {ProjectId}", numericProjectId);
            return new GitLabValidationResult(false, null, null,
                $"Validation failed: {ex.Message}");
        }
    }

    /// <summary>
    /// The higher of the token user's project-level and group-level access; null when the project names neither.
    /// GitLab project metadata includes the current user's access level in the Permissions field.
    /// </summary>
    private static int? EffectiveLevel(Project project)
    {
        // NGitLab's Project model exposes Permissions with project_access and group_access.
        // Each contains an access_level integer:
        // 10=Guest, 20=Reporter, 30=Developer, 40=Maintainer, 50=Owner
        var projectAccess = project.Permissions?.ProjectAccess?.AccessLevel;
        var groupAccess = project.Permissions?.GroupAccess?.AccessLevel;

        // Use the higher of project-level or group-level access
        var effectiveLevel = (int?)null;
        if (projectAccess.HasValue) effectiveLevel = (int)projectAccess.Value;
        if (groupAccess.HasValue)
        {
            var groupLevel = (int)groupAccess.Value;
            effectiveLevel = effectiveLevel.HasValue
                ? Math.Max(effectiveLevel.Value, groupLevel)
                : groupLevel;
        }

        return effectiveLevel;
    }

    /// <summary>
    /// The access level of a token user whose group was invited to the project: the project's own answer names no role then.
    /// Null when the user is not a member either, as with a public project.
    /// </summary>
    private static async Task<int?> InvitedLevelAsync(IGitLabClient client, int projectId, CancellationToken ct)
    {
        try
        {
            var user = await client.Users.GetCurrentUserAsync(ct);
            return (await client.Members.GetMemberOfProjectAsync(projectId, user.Id, includeInheritedMembers: true, ct))?.AccessLevel;
        }
        catch (GitLabException ex) when (ex.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
        {
            return null;
        }
    }

    /// <summary>Maps an access level to a human-readable string.</summary>
    private static string MapAccessLevel(int? level) => level switch
    {
        >= 50 => "Owner",
        >= 40 => "Maintainer",
        >= 30 => "Developer",
        >= 20 => "Reporter",
        >= 10 => "Guest",
        _ => "Unknown"
    };
}
