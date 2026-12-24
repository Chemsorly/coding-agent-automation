using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodingAgent.Pipeline.Interfaces;
using Serilog;

namespace CodingAgent.Orchestration;

/// <summary>
/// Reads issue states of public github.com and gitlab.com repositories without credentials, so it can never see a
/// private one. GitHub allows 60 such requests per hour and IP address, so every answer, also "cannot be read", is kept
/// for <see cref="CacheTime"/>.
/// </summary>
public sealed partial class PublicIssueReader : IPublicIssueReader
{
    internal const string HttpClientName = "PublicIssues";
    internal static readonly TimeSpan CacheTime = TimeSpan.FromMinutes(15);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<Uri, (bool? IsClosed, DateTimeOffset Until)> _cache = new();
    // Hosts that are left alone for a while: request limit used up, or not reachable.
    private readonly ConcurrentDictionary<string, DateTimeOffset> _limitedUntil = new(StringComparer.Ordinal);

    public PublicIssueReader(IHttpClientFactory httpClientFactory, TimeProvider timeProvider, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);
        _httpClientFactory = httpClientFactory;
        _timeProvider = timeProvider;
        _logger = logger;
    }

    /// <inheritdoc />
    public async Task<bool?> IsClosedAsync(string issueUrl, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(issueUrl);
        if (ApiUrlOf(issueUrl) is not { } apiUrl)
            return null;

        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(apiUrl, out var cached) && cached.Until > now)
            return cached.IsClosed;
        if (_limitedUntil.TryGetValue(apiUrl.Host, out var limitedUntil) && limitedUntil > now)
            return null;

        foreach (var expired in _cache.Where(e => e.Value.Until <= now).ToList())
            _cache.TryRemove(expired);

        var isClosed = await FetchAsync(apiUrl, ct);
        _cache[apiUrl] = (isClosed, now + CacheTime);
        return isClosed;
    }

    /// <summary>
    /// The API address of the issue, built only from the matched parts of <paramref name="issueUrl"/>. The text comes
    /// from an issue body, so the host is never taken from it.
    /// </summary>
    internal static Uri? ApiUrlOf(string issueUrl)
    {
        if (GitHubIssueUrl().Match(issueUrl) is { Success: true } gitHub)
            return new Uri($"https://api.github.com/repos/{gitHub.Groups["owner"].Value}/{gitHub.Groups["repo"].Value}/issues/{gitHub.Groups["number"].Value}");

        if (GitLabIssueUrl().Match(issueUrl) is { Success: true } gitLab)
            return new Uri($"https://gitlab.com/api/v4/projects/{Uri.EscapeDataString(gitLab.Groups["path"].Value)}/issues/{gitLab.Groups["number"].Value}");

        return null;
    }

    private async Task<bool?> FetchAsync(Uri apiUrl, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, apiUrl);
            request.Headers.UserAgent.ParseAdd("CodingAgentAutomation/1.0");
            // The client is owned by the factory and is not disposed here.
            using var response = await _httpClientFactory.CreateClient(HttpClientName)
                .SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Information("Public issue {ApiUrl} cannot be read: {StatusCode}", apiUrl, (int)response.StatusCode);
                if (IsRequestLimit(response))
                    _limitedUntil[apiUrl.Host] = _timeProvider.GetUtcNow() + CacheTime;
                return null;
            }

            await using var body = await response.Content.ReadAsStreamAsync(ct);
            using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
            return string.Equals(json.RootElement.GetProperty("state").GetString(), "closed", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _logger.Information(ex, "Public issue {ApiUrl} cannot be read", apiUrl);
            // Not reachable or timed out: do not spend the timeout again on every other issue of this host.
            if (ex is HttpRequestException or OperationCanceledException)
                _limitedUntil[apiUrl.Host] = _timeProvider.GetUtcNow() + CacheTime;
            return null;
        }
    }

    // A used-up limit is 429, or GitHub's 403 with "x-ratelimit-remaining: 0" or Retry-After. Any other 403 is about
    // this one issue (for example members-only issues of a public project).
    private static bool IsRequestLimit(HttpResponseMessage response) =>
        response.StatusCode == HttpStatusCode.TooManyRequests
        || (response.StatusCode == HttpStatusCode.Forbidden
            && (response.Headers.RetryAfter is not null
                || (response.Headers.TryGetValues("x-ratelimit-remaining", out var remaining) && remaining.FirstOrDefault() == "0")));

    [GeneratedRegex(@"^https://github\.com/(?<owner>[a-z0-9][a-z0-9_-]*)/(?!\.{1,2}/)(?<repo>[a-z0-9._-]+)/issues/(?<number>[0-9]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GitHubIssueUrl();

    [GeneratedRegex(@"^https://gitlab\.com/(?!groups/)(?<path>[a-z0-9_][a-z0-9._-]*(?:/[a-z0-9_.][a-z0-9._-]*)+)/-/(?:issues|work_items)/(?<number>[0-9]+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex GitLabIssueUrl();
}
