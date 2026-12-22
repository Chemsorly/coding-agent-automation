using System.Net;
using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.Resilience;
using NGitLab;
using Octokit;

namespace CodingAgent.Infrastructure.UnitTests.Resilience;

public class ProviderReadErrorClassifierTests
{
    public static TheoryData<string, Exception> MissingItems() => new()
    {
        { "GitHub: no such issue", new NotFoundException("Not Found", HttpStatusCode.NotFound) },
        { "GitHub: deleted issue", new ApiException("This issue was deleted", HttpStatusCode.Gone) },
        { "GitLab: no such issue", GitLab(HttpStatusCode.NotFound) },
        // GitLabIssueProvider.GetIssueAsync wraps its 404.
        { "GitLab: wrapped", new InvalidOperationException("Issue '1' was not found", GitLab(HttpStatusCode.NotFound)) },
    };

    public static TheoryData<string, Exception> ProviderFailures() => new()
    {
        { "server error", new ApiException("oops", HttpStatusCode.BadGateway) },
        { "GitLab server error", GitLab(HttpStatusCode.ServiceUnavailable) },
        { "network", new HttpRequestException("connection refused") },
        { "timeout", new TaskCanceledException() },
        { "rate limit", new CodingAgent.Pipeline.Models.RateLimitExceededException() },
        // The app is not installed any more: every item of the tracker fails, not one.
        {
            "token exchange", new GitHubAuthException(
                GitHubAuthErrorKind.TokenExchangeFailure, "failed", new NotFoundException("Not Found", HttpStatusCode.NotFound))
        },
    };

    [Theory]
    [MemberData(nameof(MissingItems), DisableDiscoveryEnumeration = true)]
    public void IsItemMissing_WhenTheProviderAnswersThatTheItemDoesNotExist_ShouldBeTrue(string error, Exception exception) =>
        ProviderReadErrorClassifier.IsItemMissing(exception).Should().BeTrue(error);

    [Theory]
    [MemberData(nameof(ProviderFailures), DisableDiscoveryEnumeration = true)]
    public void IsItemMissing_WhenTheProviderItselfFails_ShouldBeFalse(string error, Exception exception) =>
        ProviderReadErrorClassifier.IsItemMissing(exception).Should().BeFalse(error);

    private static GitLabException GitLab(HttpStatusCode status) => new("error") { StatusCode = status };
}
