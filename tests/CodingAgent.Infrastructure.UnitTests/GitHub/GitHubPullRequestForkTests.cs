using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;

namespace CodingAgent.Infrastructure.UnitTests;

/// <summary>
/// Pull requests whose head branch lives in a fork: <see cref="GitHubRepositoryProvider"/> marks them
/// <c>IsFromFork</c> in its listings, and never returns them as agent pull requests, whatever their branch is called.
/// A pull request whose head repository was deleted counts as a fork.
/// </summary>
[Collection("GitHubTelemetry")]
public class GitHubPullRequestForkTests : WireMockTestBase
{
    private const string Owner = "test-owner";
    private const string Repo = "test-repo";
    private const string Token = "fake-token-12345";
    private const long BaseRepoId = 1;
    private const long ForkRepoId = 2;

    private static string PullPath(int number) => ApiPath($"/repos/{Owner}/{Repo}/pulls/{number}");
    private static string IssuesPath => ApiPath($"/repos/{Owner}/{Repo}/issues");

    private GitHubRepositoryProvider CreateProvider() =>
        new(new GitHubConnectionInfo(Server.Url!, Owner, Repo), Token, "main");

    /// <summary>A pull request as GitHub answers it; <paramref name="headRepoId"/> null = head repository deleted.</summary>
    private static object PullJson(int number, string headRef, long? headRepoId) => new
    {
        id = number * 100,
        number,
        title = $"Pull request {number}",
        body = "body",
        draft = false,
        state = "open",
        node_id = $"PR_node_{number}",
        head = new { @ref = headRef, sha = "abc123", repo = headRepoId is { } id ? new { id } : null },
        @base = new { @ref = "main", sha = "def456", repo = new { id = BaseRepoId } },
        html_url = $"https://github.com/{Owner}/{Repo}/pull/{number}",
        user = new { login = "pipeline-app[bot]", id = 1, type = "Bot" },
        created_at = "2026-01-01T00:00:00Z",
        updated_at = "2026-01-01T00:00:00Z",
        author_association = "CONTRIBUTOR"
    };

    private static object IssueWithPullRequest(int number) => new
    {
        id = number * 100,
        number,
        title = $"Pull request {number}",
        body = (string?)null,
        state = "open",
        user = new { login = "someone", id = 1 },
        labels = Array.Empty<object>(),
        pull_request = new { html_url = $"https://github.com/{Owner}/{Repo}/pull/{number}" },
        created_at = "2026-01-01T00:00:00Z",
        updated_at = "2026-01-01T00:00:00Z"
    };

    private void StubNoComments(int number)
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/{number}/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/{number}/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/{number}/reviews"), Array.Empty<object>());
    }

    // ─── ListOpenPullRequestsAsync / GetOpenPullRequestAsync ──────────────────

    [Fact]
    public async Task ListOpenPullRequestsAsync_MarksOnlyPullRequestsFromAnotherRepositoryAsForks()
    {
        StubGet(IssuesPath, new[] { IssueWithPullRequest(1), IssueWithPullRequest(2), IssueWithPullRequest(3) });
        StubGet(PullPath(1), PullJson(1, "feature/auto-42-own", BaseRepoId));
        StubGet(PullPath(2), PullJson(2, "feature/auto-42-fork", ForkRepoId));
        StubGet(PullPath(3), PullJson(3, "feature/auto-42-gone", headRepoId: null));

        await using var provider = CreateProvider();
        var page = await provider.ListOpenPullRequestsAsync(1, 10, null, CancellationToken.None);

        page.Items.Select(p => (p.Number, p.IsFromFork)).Should().Equal(
            (1, false), (2, true), (3, true));
    }

    [Fact]
    public async Task GetOpenPullRequestAsync_PullRequestFromAFork_IsMarkedAsFork()
    {
        StubGet(PullPath(7), PullJson(7, "feature/auto-42-fork", ForkRepoId));

        await using var provider = CreateProvider();
        var summary = await provider.GetOpenPullRequestAsync(7, CancellationToken.None);

        summary!.IsFromFork.Should().BeTrue();
    }

    // ─── GetAgentPullRequestsAsync ────────────────────────────────────────────

    [Fact]
    public async Task GetAgentPullRequestsAsync_PullRequestsFromForks_AreNotAgentPullRequests()
    {
        StubGet(ApiPath("/search/issues"), new
        {
            total_count = 3,
            incomplete_results = false,
            items = new[] { IssueWithPullRequest(10), IssueWithPullRequest(11), IssueWithPullRequest(12) }
        });
        StubGet(PullPath(10), PullJson(10, "feature/auto-42-own", BaseRepoId));
        StubGet(PullPath(11), PullJson(11, "feature/auto-42-fork", ForkRepoId));
        StubGet(PullPath(12), PullJson(12, "feature/auto-42-gone", headRepoId: null));
        StubNoComments(10);
        StubNoComments(11);
        StubNoComments(12);

        await using var provider = CreateProvider();
        var result = await provider.GetAgentPullRequestsAsync("42", CancellationToken.None);

        result.Should().ContainSingle().Which.Number.Should().Be(10);
        Server.LogEntries
            .Select(e => e.RequestMessage?.Path ?? string.Empty)
            .Should().NotContain(path => path.EndsWith("/11/comments") || path.EndsWith("/12/comments"),
                "the comments of a fork pull request are not read");
    }
}
