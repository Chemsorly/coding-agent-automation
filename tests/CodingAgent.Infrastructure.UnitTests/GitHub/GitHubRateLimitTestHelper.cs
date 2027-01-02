using System.Globalization;
using System.Text.Json;
using Octokit;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace CodingAgent.Infrastructure.UnitTests.GitHub;

/// <summary>
/// Shared fixtures for WireMock-backed GitHub rate-limit tests. The responses are sent through a
/// real Octokit client so Octokit maps the HTTP status/body to the exception types itself.
/// </summary>
internal static class GitHubRateLimitTestHelper
{
    public const string Owner = "test-owner";
    public const string Repo = "test-repo";
    public const string RepositoryPath = $"/api/v3/repos/{Owner}/{Repo}";

    public const string SecondaryRateLimitMessage =
        "You have exceeded a secondary rate limit. Please wait a few minutes before you try again.";
    public const string AbuseMessage =
        "You have triggered an abuse detection mechanism. Please wait a few minutes before you try again.";
    public const string PrimaryRateLimitMessage = "API rate limit exceeded for user ID 1.";
    public const string PlainForbiddenMessage = "Resource not accessible by integration";
    public const string TooManyRequestsMessage = "Too many requests";

    public const string RepositoryJson =
        """{"id":1,"name":"test-repo","full_name":"test-owner/test-repo","owner":{"login":"test-owner","id":1},"private":false,"html_url":"https://github.com/test-owner/test-repo"}""";

    public static GitHubClient CreateClient(WireMockServer server) =>
        new(new ProductHeaderValue("test-product"), new Uri(server.Url!));

    public static Dictionary<string, string> Headers(params (string Key, string Value)[] pairs) =>
        pairs.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);

    public static void StubGet(
        WireMockServer server,
        string path,
        int statusCode,
        string message,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        server.Given(Request.Create().WithPath(path).UsingGet())
            .RespondWith(JsonError(statusCode, message, headers));
    }

    public static IResponseBuilder JsonError(
        int statusCode,
        string message,
        IReadOnlyDictionary<string, string>? headers = null)
    {
        var response = Response.Create()
            .WithStatusCode(statusCode)
            .WithHeader("Content-Type", "application/json")
            .WithBody(JsonSerializer.Serialize(new { message }));

        if (headers is not null)
        {
            foreach (var header in headers)
                response = response.WithHeader(header.Key, header.Value);
        }

        return response;
    }

    /// <summary>
    /// Stubs a GET path to return the same status/message with per-attempt headers, using a WireMock
    /// scenario so early attempts can return a zero/past reset while the final attempt reports the
    /// reset value under test without making the retries wait.
    /// </summary>
    public static void StubResponseSequence(
        WireMockServer server,
        string path,
        int statusCode,
        string message,
        params IReadOnlyDictionary<string, string>[] headersPerAttempt)
    {
        var scenario = Guid.NewGuid().ToString("N");
        for (var attempt = 0; attempt < headersPerAttempt.Length; attempt++)
        {
            var state = attempt.ToString(CultureInfo.InvariantCulture);
            var stub = server.Given(Request.Create().WithPath(path).UsingGet()).InScenario(scenario);
            if (attempt > 0)
                stub = stub.WhenStateIs(state);
            if (attempt < headersPerAttempt.Length - 1)
                stub = stub.WillSetStateTo((attempt + 1).ToString(CultureInfo.InvariantCulture));

            stub.RespondWith(JsonError(statusCode, message, headersPerAttempt[attempt]));
        }
    }
}
