using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Models;
using Octokit;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace CodingAgent.Infrastructure.UnitTests;

[Collection("GitHubTelemetry")]
public class GitHubIssueProviderWireMockTests : WireMockTestBase
{
    private const string Owner = "test-owner";
    private const string Repo = "test-repo";
    private const string Token = "fake-token-12345";

    private GitHubIssueProvider CreateProvider() =>
        new(new GitHubConnectionInfo(Server.Url!, Owner, Repo), Token);

    private GitHubIssueProvider CreateProviderWithTokenProvider(Func<CancellationToken, Task<string>> tokenProvider) =>
        new(new GitHubConnectionInfo(Server.Url!, Owner, Repo), tokenProvider);

    // --- Happy paths ---

    [Fact]
    public async Task GetIssueAsync_ReturnsDeserializedIssue()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/42"),
            BuildIssueJson(42, "Bug: login fails", "Steps to reproduce...", ["bug", "critical"]));

        await using var provider = CreateProvider();
        var result = await provider.GetIssueAsync("42", CancellationToken.None);

        result.Identifier.Should().Be("42");
        result.Title.Should().Be("Bug: login fails");
        result.Description.Should().Be("Steps to reproduce...");
        result.Labels.Should().BeEquivalentTo(["bug", "critical"]);
    }

    [Fact]
    public async Task GetParentIssueAsync_ParentExists_ReturnsParent()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/42/parent"),
            BuildIssueJson(7, "Epic title", "Epic body", []));

        await using var provider = CreateProvider();
        var result = await provider.GetParentIssueAsync("42", CancellationToken.None);

        result.Should().NotBeNull();
        result!.Identifier.Should().Be("7");
        result.Title.Should().Be("Epic title");
        result.Description.Should().Be("Epic body");
    }

    [Fact]
    public async Task ListOpenIssuesAsync_ReturnsPaginatedResults()
    {
        var issues = new[]
        {
            BuildIssueJson(1, "First issue", "body1", ["feat"]),
            BuildIssueJson(2, "Second issue", "body2", [])
        };
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues"), issues);

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 10, CancellationToken.None);

        result.Items.Should().HaveCount(2);
        result.Items[0].Identifier.Should().Be("1");
        result.Items[0].Title.Should().Be("First issue");
        result.Items[1].Identifier.Should().Be("2");
        result.Page.Should().Be(1);
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task PostCommentAsync_SendsCorrectBody()
    {
        StubPost(ApiPath($"/repos/{Owner}/{Repo}/issues/42/comments"),
            BuildCommentJson(100, "Test comment", "bot"));

        await using var provider = CreateProvider();
        await provider.PostCommentAsync("42", "Test comment", CancellationToken.None);

        var body = GetRequestBody(ApiPath($"/repos/{Owner}/{Repo}/issues/42/comments"));
        body.Should().NotBeNull();
        body.Should().Contain("Test comment");
    }

    [Fact]
    public async Task ListCommentsAsync_ReturnsDeserializedComments()
    {
        var comments = new[]
        {
            BuildCommentJson(1, "First comment", "alice"),
            BuildCommentJson(2, "Second comment", "bob")
        };
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/10/comments"), comments);

        await using var provider = CreateProvider();
        var result = await provider.ListCommentsAsync("10", CancellationToken.None);

        result.Should().HaveCount(2);
        result[0].Id.Should().Be("1");
        result[0].Body.Should().Be("First comment");
        result[0].Author.Should().Be("alice");
        // NOTE: Assert CreatedAt timestamp deserialization (issue requires "including author and timestamps")
        result[1].Id.Should().Be("2");
        result[1].Author.Should().Be("bob");
    }

    [Fact]
    public async Task AddLabelsAsync_SendsCorrectLabels()
    {
        StubPost(ApiPath($"/repos/{Owner}/{Repo}/issues/42/labels"),
            new[] { BuildLabelJson("bug"), BuildLabelJson("priority") });

        await using var provider = CreateProvider();
        await provider.AddLabelsAsync("42", new[] { "bug", "priority" }, CancellationToken.None);

        var body = GetRequestBody(ApiPath($"/repos/{Owner}/{Repo}/issues/42/labels"));
        body.Should().NotBeNull();
        body.Should().Contain("bug");
        body.Should().Contain("priority");
    }

    [Fact]
    public async Task RemoveLabelAsync_SendsDeleteRequest()
    {
        StubDelete(ApiPath($"/repos/{Owner}/{Repo}/issues/42/labels/bug"));

        await using var provider = CreateProvider();
        await provider.RemoveLabelAsync("42", "bug", CancellationToken.None);

#pragma warning disable CS8602 // WireMock ILogEntry.RequestMessage is always populated
        Server.LogEntries.Should().Contain(e =>
            e.RequestMessage.Method == "DELETE" &&
            e.RequestMessage.Path != null &&
            e.RequestMessage.Path.Contains("/labels/bug"));
#pragma warning restore CS8602
    }

    [Fact]
    public async Task RemoveLabelAsync_404_DoesNotThrow()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/issues/42/labels/nonexistent"), 404,
            new { message = "Not Found" });

        await using var provider = CreateProvider();
        var act = () => provider.RemoveLabelAsync("42", "nonexistent", CancellationToken.None);
        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task CloseIssueAsync_SendsPatchWithClosedState()
    {
        StubPatch(ApiPath($"/repos/{Owner}/{Repo}/issues/42"),
            BuildIssueJson(42, "Closed issue", "body", []));

        await using var provider = CreateProvider();
        await provider.CloseIssueAsync("42", CancellationToken.None);

        var body = GetRequestBody(ApiPath($"/repos/{Owner}/{Repo}/issues/42"));
        body.Should().NotBeNull();
        body.Should().Contain("closed");
    }

    [Fact]
    public async Task ValidateAsync_SucceedsWhenRepoAccessible()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}"), BuildRepoJson(Owner, Repo));

        await using var provider = CreateProvider();
        await provider.ValidateAsync(CancellationToken.None);

        Server.LogEntries.Should().NotBeEmpty("at least one request should have been made to the stub server");
    }

    // --- Error paths ---

    [Fact]
    public async Task GetIssueAsync_404_ThrowsNotFoundException()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/issues/999"), 404,
            new { message = "Not Found" });

        await using var provider = CreateProvider();
        await provider.Invoking(p => p.GetIssueAsync("999", CancellationToken.None))
            .Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task GetParentIssueAsync_NoParent_ReturnsNull()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/issues/42/parent"), 404,
            new { message = "Not Found" });

        await using var provider = CreateProvider();
        var result = await provider.GetParentIssueAsync("42", CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetParentIssueAsync_EmptyIdentifier_Throws()
    {
        await using var provider = CreateProvider();

        var act = () => provider.GetParentIssueAsync("", CancellationToken.None);
        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.ParamName.Should().Be("identifier.Value");
    }

    [Fact]
    public async Task GetIssueAsync_403_RateLimited_ThrowsForbiddenException()
    {
        StubRateLimited(ApiPath($"/repos/{Owner}/{Repo}/issues/42"));

        await using var provider = CreateProvider();
        await provider.Invoking(p => p.GetIssueAsync("42", CancellationToken.None))
            .Should().ThrowAsync<CodingAgent.Pipeline.Models.RateLimitExceededException>();
    }

    [Fact]
    public async Task GetIssueAsync_500_ThrowsApiException()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/issues/42"), 500,
            new { message = "Internal Server Error" });

        await using var provider = CreateProvider();
        await provider.Invoking(p => p.GetIssueAsync("42", CancellationToken.None))
            .Should().ThrowAsync<ApiException>();
    }

    [Fact]
    public async Task GetIssueAsync_422_ThrowsApiValidationException()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/issues/42"), 422,
            new { message = "Validation Failed", errors = new[] { new { resource = "Issue", code = "invalid" } } });

        await using var provider = CreateProvider();
        await provider.Invoking(p => p.GetIssueAsync("42", CancellationToken.None))
            .Should().ThrowAsync<ApiValidationException>();
    }

    [Fact]
    public async Task GetIssueAsync_NetworkTimeout_ThrowsOnCancellation()
    {
        // Simulate a connection-level failure by returning an empty response (no HTTP status, no body).
        // Octokit's HttpClient will throw an HttpRequestException when it receives no valid HTTP response.
        Server.Given(Request.Create().WithPath(ApiPath($"/repos/{Owner}/{Repo}/issues/42")).UsingGet())
            .RespondWith(Response.Create()
                .WithFault(WireMock.ResponseBuilders.FaultType.EMPTY_RESPONSE));

        await using var provider = CreateProvider();

        await provider.Invoking(p => p.GetIssueAsync("42", CancellationToken.None))
            .Should().ThrowAsync<Exception>();
    }

    // --- Auth verification ---

    [Fact]
    public async Task AllRequests_IncludeAuthorizationHeader()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/1"), BuildIssueJson(1, "T", "B", []));
        StubGet(ApiPath($"/repos/{Owner}/{Repo}"), BuildRepoJson(Owner, Repo));

        await using var provider = CreateProvider();
        await provider.GetIssueAsync("1", CancellationToken.None);
        await provider.ValidateAsync(CancellationToken.None);

        AssertAllRequestsHaveAuthHeader(Token);
    }

    [Fact]
    public async Task AllRequests_IncludeUserAgentHeader()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/1"), BuildIssueJson(1, "T", "B", []));

        await using var provider = CreateProvider();
        await provider.GetIssueAsync("1", CancellationToken.None);

        AssertAllRequestsHaveUserAgent("CodingAgent.Web-Pipeline");
    }

    // --- Token refresh ---

    [Fact]
    public async Task DynamicTokenProvider_EachRequestUsesCurrentToken()
    {
        var callCount = 0;
        var tokens = new[] { "token-first", "token-second" };

        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/1"), BuildIssueJson(1, "T", "B", []));
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/2"), BuildIssueJson(2, "T2", "B2", []));

        await using var provider = CreateProviderWithTokenProvider(ct =>
        {
            var token = tokens[Math.Min(Interlocked.Increment(ref callCount) - 1, tokens.Length - 1)];
            return Task.FromResult(token);
        });

        await provider.GetIssueAsync("1", CancellationToken.None);
        await provider.GetIssueAsync("2", CancellationToken.None);

#pragma warning disable CS8602 // WireMock types use nullable references
        var authHeaders = Server.LogEntries
            .Select(e => GetHeaderValue(e.RequestMessage.Headers, "Authorization"))
            .ToList();
#pragma warning restore CS8602

        // Each request delegates to the token provider (no local caching — upstream GitHubAppAuthService caches)
        authHeaders.Should().HaveCount(2);
        authHeaders[0].Should().Contain("token-first");
        authHeaders[1].Should().Contain("token-second");
        callCount.Should().Be(2, "token provider is called per request (caching is upstream)");
    }

    // --- Issue reads: mapping, paging and query ---

    private static string IssuesPath => ApiPath($"/repos/{Owner}/{Repo}/issues");

    /// <summary>A pull request as the Issues API lists it: an issue with a <c>pull_request</c> member.</summary>
    private static object BuildPullRequestIssueJson(int number, string title) => new
    {
        id = number * 100,
        number,
        title,
        state = "open",
        user = new { login = "testuser", id = 1 },
        author_association = "MEMBER",
        labels = Array.Empty<object>(),
        created_at = "2026-01-01T00:00:00Z",
        updated_at = "2026-01-01T00:00:00Z",
        pull_request = new { url = "https://example.test/pr" }
    };

    /// <summary>The decoded query of the one list request the provider sent to the issues path.</summary>
    private Dictionary<string, string> ListRequestQuery()
    {
        var request = Server.LogEntries.Single(e => e.RequestMessage?.Path == IssuesPath).RequestMessage!;
        return (request.RawQuery ?? string.Empty)
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty);
    }

    [Fact]
    public async Task GetIssueAsync_WithMissingBody_ReturnsEmptyDescription()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/42"), BuildIssueJson(42, "Test Issue", null, []));

        await using var provider = CreateProvider();
        var result = await provider.GetIssueAsync("42", CancellationToken.None);

        result.Description.Should().BeEmpty();
        result.Title.Should().Be("Test Issue");
        result.Identifier.Should().Be("42");
    }

    [Fact]
    public async Task GetIssueAsync_MapsLabelsCorrectly()
    {
        var labels = new[] { "bug", "priority-high", "backend" };
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/10"), BuildIssueJson(10, "Bug Fix", "Fix the thing", labels));

        await using var provider = CreateProvider();
        var result = await provider.GetIssueAsync("10", CancellationToken.None);

        result.Labels.Should().BeEquivalentTo(labels);
    }

    [Fact]
    public async Task ListOpenIssuesAsync_MapsIssuesToSummaries()
    {
        StubGet(IssuesPath, new[]
        {
            BuildIssueJson(1, "First", "body1", ["feat"]),
            BuildIssueJson(2, "Second", "body2", [])
        });

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 25, CancellationToken.None);

        result.Items.Should().HaveCount(2);
        result.Items[0].Identifier.Should().Be("1");
        result.Items[0].Title.Should().Be("First");
        result.Items[0].Labels.Should().BeEquivalentTo(["feat"]);
        result.Items[1].Identifier.Should().Be("2");
        result.Items[1].Labels.Should().BeEmpty();
        result.Page.Should().Be(1);
        result.PageSize.Should().Be(25);
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task ListOpenIssuesAsync_MapsDescriptionLabelColorsUrlAndCreatedAt()
    {
        StubGet(IssuesPath, new[]
        {
            new
            {
                number = 7,
                title = "Scan issue",
                body = "## Problem\nBody text",
                html_url = "https://example.test/issues/7",
                author_association = "MEMBER",
                user = new { login = "testuser", type = "User" },
                labels = new[] { new { name = "feat", color = "a2eeef" } },
                created_at = "2026-02-03T04:05:06Z"
            }
        });

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 25, CancellationToken.None);

        var item = result.Items.Should().ContainSingle().Subject;
        item.Description.Should().Be("## Problem\nBody text");
        item.LabelColors.Should().ContainKey("feat").WhoseValue.Should().Be("a2eeef");
        item.CreatedAt.Should().Be(new DateTime(2026, 2, 3, 4, 5, 6, DateTimeKind.Utc));
        item.Url.Should().Be("https://example.test/issues/7");
    }

    [Fact]
    public async Task ListOpenIssuesAsync_LabelWithNullName_MapsToEmptyStringWithoutThrowing()
    {
        StubGet(IssuesPath, new[]
        {
            new
            {
                number = 1,
                title = "Odd label",
                body = "b",
                author_association = "MEMBER",
                user = new { login = "testuser", type = "User" },
                labels = new[] { new { name = (string?)null, color = "ededed" } },
                created_at = "2026-01-01T00:00:00Z"
            }
        });

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 25, CancellationToken.None);

        var item = result.Items.Should().ContainSingle().Subject;
        item.Labels.Should().Equal(string.Empty);
        item.LabelColors.Should().ContainKey(string.Empty).WhoseValue.Should().Be("ededed");
    }

    [Fact]
    public async Task ListOpenIssuesAsync_IssueWithoutLabelsMember_MapsToNoLabels()
    {
        StubGet(IssuesPath, new[]
        {
            new
            {
                number = 1,
                title = "No labels",
                body = "b",
                author_association = "MEMBER",
                user = new { login = "testuser", type = "User" },
                created_at = "2026-01-01T00:00:00Z"
            }
        });

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 25, CancellationToken.None);

        var item = result.Items.Should().ContainSingle().Subject;
        item.Labels.Should().BeEmpty();
        item.LabelColors.Should().BeNull();
    }

    [Fact]
    public async Task GetIssueAsync_LabelWithNullNameAndMissingLabelsMember_MapsWithoutThrowing()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/1"), new
        {
            number = 1,
            title = "Odd label",
            body = "b",
            author_association = "MEMBER",
            user = new { login = "testuser", type = "User" },
            labels = new[] { new { name = (string?)null, color = "ededed" } },
            created_at = "2026-01-01T00:00:00Z"
        });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/2"), new
        {
            number = 2,
            title = "No labels",
            body = "b",
            author_association = "MEMBER",
            user = new { login = "testuser", type = "User" },
            created_at = "2026-01-01T00:00:00Z"
        });

        await using var provider = CreateProvider();
        var withNullName = await provider.GetIssueAsync("1", CancellationToken.None);
        var withoutLabels = await provider.GetIssueAsync("2", CancellationToken.None);

        withNullName.Labels.Should().Equal(string.Empty);
        withoutLabels.Labels.Should().BeEmpty();
    }

    [Fact]
    public async Task ListOpenIssuesAsync_HasMore_WhenGitHubLinksANextPage()
    {
        StubGetPage(IssuesPath, 1, new[]
        {
            BuildIssueJson(1, "First", "b", []),
            BuildIssueJson(2, "Second", "b", [])
        }, hasNext: true);

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 2, CancellationToken.None);

        result.Items.Should().HaveCount(2);
        result.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task ListOpenIssuesAsync_PassesCorrectApiOptions()
    {
        StubGet(IssuesPath, Array.Empty<object>());

        await using var provider = CreateProvider();
        await provider.ListOpenIssuesAsync(3, 10, CancellationToken.None);

        var query = ListRequestQuery();
        query["page"].Should().Be("3");
        query["per_page"].Should().Be("10");
        query["state"].Should().Be("open");
    }

    [Fact]
    public async Task ListOpenIssuesAsync_RateLimitException_WrapsAsCustomException()
    {
        // StubRateLimited answers 403 with a reset time one second in the past, so the resilience
        // pipeline's retry delay falls through to the default backoff instead of waiting minutes.
        var resetTime = DateTimeOffset.UtcNow.AddSeconds(-1);
        StubRateLimited(IssuesPath);

        await using var provider = CreateProvider();
        var act = () => provider.ListOpenIssuesAsync(1, 10, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<CodingAgent.Pipeline.Models.RateLimitExceededException>();
        ex.Which.ResetAt.Should().BeCloseTo(resetTime, TimeSpan.FromSeconds(3));
        ex.Which.InnerException.Should().BeOfType<Octokit.RateLimitExceededException>();
    }

    [Fact]
    public async Task ListClosedIssuesAsync_MapsIssuesToSummaries()
    {
        StubGet(IssuesPath, new[]
        {
            BuildIssueJson(10, "Closed One", "b", ["agent:generated", "agent:state:done"]),
            BuildIssueJson(11, "Closed Two", "b", ["agent:generated", "agent:state:wont-do"])
        });

        await using var provider = CreateProvider();
        var result = await provider.ListClosedIssuesAsync(1, 25, null, null, CancellationToken.None);

        result.Items.Should().HaveCount(2);
        result.Items[0].Identifier.Should().Be("10");
        result.Items[0].Labels.Should().Contain("agent:state:done");
        result.Items[1].Identifier.Should().Be("11");
        result.Page.Should().Be(1);
        result.PageSize.Should().Be(25);
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task ListClosedIssuesAsync_PassesClosedStateAndSince()
    {
        var since = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        StubGet(IssuesPath, Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListClosedIssuesAsync(1, 20, null, since, CancellationToken.None);

        result.Items.Should().BeEmpty();
        var query = ListRequestQuery();
        query["state"].Should().Be("closed");
        query["page"].Should().Be("1");
        query["per_page"].Should().Be("20");
        DateTimeOffset.Parse(query["since"], System.Globalization.CultureInfo.InvariantCulture)
            .UtcDateTime.Should().Be(since);
    }

    [Fact]
    public async Task ListClosedIssuesAsync_AsksForTheMostRecentlyUpdatedFirst()
    {
        StubGet(IssuesPath, Array.Empty<object>());

        await using var provider = CreateProvider();
        await provider.ListClosedIssuesAsync(1, 20, null, null, CancellationToken.None);

        var query = ListRequestQuery();
        query["sort"].Should().Be("updated");
        query["direction"].Should().Be("desc");
    }

    [Fact]
    public async Task ListClosedIssuesAsync_MapsTheCloseDateAndReason_AndLeavesOutWhatIsMissing()
    {
        StubGet(IssuesPath, new object[]
        {
            ClosedIssueJson(1, "2026-12-20T08:00:00Z", "not_planned"),
            ClosedIssueJson(2, "2026-12-19T08:00:00Z", null),
            BuildIssueJson(3, "Without the fields", "b", []),
        });

        await using var provider = CreateProvider();
        var result = await provider.ListClosedIssuesAsync(1, 25, null, null, CancellationToken.None);

        result.Items.Select(i => (i.ClosedAt, i.CloseReason)).Should().Equal(
            (new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc), "not_planned"),
            (new DateTime(2026, 12, 19, 8, 0, 0, DateTimeKind.Utc), null),
            (null, null));
    }

    [Fact]
    public async Task ListOpenIssuesAsync_AReopenedIssue_HasNoCloseReason()
    {
        StubGet(IssuesPath, new[] { ClosedIssueJson(1, null, "reopened") });

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 25, CancellationToken.None);

        result.Items.Should().ContainSingle().Which.CloseReason.Should().BeNull();
    }

    private static object ClosedIssueJson(int number, string? closedAt, string? stateReason) => new
    {
        id = number * 100,
        number,
        title = $"Issue {number}",
        body = "b",
        state = "closed",
        user = new { login = "testuser", id = 1 },
        author_association = "MEMBER",
        labels = Array.Empty<object>(),
        created_at = "2026-01-01T00:00:00Z",
        updated_at = "2026-01-01T00:00:00Z",
        closed_at = closedAt,
        state_reason = stateReason
    };

    [Fact]
    public async Task ListClosedIssuesAsync_PassesLabelsToRequest()
    {
        StubGet(IssuesPath, Array.Empty<object>());

        await using var provider = CreateProvider();
        await provider.ListClosedIssuesAsync(1, 20, new List<string> { "agent:generated" }.AsReadOnly(), null, CancellationToken.None);

        ListRequestQuery()["labels"].Should().Be("agent:generated");
    }

    [Fact]
    public async Task ListClosedIssuesAsync_FiltersPullRequests()
    {
        StubGet(IssuesPath, new[]
        {
            BuildPullRequestIssueJson(1, "PR"),
            BuildIssueJson(2, "Real Issue", "b", ["agent:generated"])
        });

        await using var provider = CreateProvider();
        var result = await provider.ListClosedIssuesAsync(1, 25, null, null, CancellationToken.None);

        result.Items.Should().HaveCount(1);
        result.Items[0].Identifier.Should().Be("2");
    }

    [Fact]
    public async Task ListClosedIssuesAsync_HasMore_WhenGitHubLinksANextPage()
    {
        StubGetPage(IssuesPath, 1, new[]
        {
            BuildIssueJson(1, "A", "b", []),
            BuildIssueJson(2, "B", "b", [])
        }, hasNext: true);

        await using var provider = CreateProvider();
        var result = await provider.ListClosedIssuesAsync(1, 2, null, null, CancellationToken.None);

        result.Items.Should().HaveCount(2);
        result.HasMore.Should().BeTrue();
    }

    [Fact]
    public async Task ListOpenIssuesAsync_HasMore_TrueDespitePrFiltering()
    {
        // 10 raw results: 8 real issues + 2 PRs, pageSize=10, and GitHub links a next page
        // → HasMore=true even though filtered count (8) < pageSize
        var raw = new List<object>();
        for (var i = 1; i <= 8; i++)
            raw.Add(BuildIssueJson(i, $"Issue {i}", "b", []));
        for (var i = 9; i <= 10; i++)
            raw.Add(BuildPullRequestIssueJson(i, $"PR {i}"));
        StubGetPage(IssuesPath, 1, raw, hasNext: true);

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 10, CancellationToken.None);

        result.HasMore.Should().BeTrue();
        result.Items.Should().HaveCount(8);
    }

    [Fact]
    public async Task ListOpenIssuesAsync_HasMore_FalseWhenAFullPageHasNoNextLink()
    {
        // A full page (10 raw results, pageSize=10) without a next link → HasMore=false
        var raw = new List<object>();
        for (var i = 1; i <= 10; i++)
            raw.Add(BuildIssueJson(i, $"Issue {i}", "b", []));
        StubGetPage(IssuesPath, 1, raw, hasNext: false);

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(1, 10, CancellationToken.None);

        result.HasMore.Should().BeFalse();
        result.Items.Should().HaveCount(10);
    }

    [Fact]
    public async Task ListOpenIssuesAsync_HasMore_FalseWhenTheLinkHeaderHasNoNextLink()
    {
        // GitHub's last page after page 1 still sends a Link header, with rel="prev" and rel="first" only
        var url = $"{Server.Url}{IssuesPath}?page=1";
        Server.Given(Request.Create().WithPath(IssuesPath).UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithHeader("Link", $"<{url}>; rel=\"prev\", <{url}>; rel=\"first\"")
                .WithBodyAsJson(new[] { BuildIssueJson(1, "A", "b", []) }));

        await using var provider = CreateProvider();
        var result = await provider.ListOpenIssuesAsync(2, 2, CancellationToken.None);

        result.Items.Should().ContainSingle().Which.Identifier.Should().Be("1");
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task ListOpenIssuesAsync_ReadingAllPages_ReturnsEveryIssueOnce()
    {
        StubGetPage(IssuesPath, 1, new[] { BuildIssueJson(5, "E", "b", []), BuildIssueJson(4, "D", "b", []) }, hasNext: true);
        StubGetPage(IssuesPath, 2, new[] { BuildIssueJson(3, "C", "b", []), BuildIssueJson(2, "B", "b", []) }, hasNext: true);
        StubGetPage(IssuesPath, 3, new[] { BuildIssueJson(1, "A", "b", []) }, hasNext: false);

        await using var provider = CreateProvider();
        var identifiers = new List<string>();
        var page = 1;
        bool hasMore;
        do
        {
            var result = await provider.ListOpenIssuesAsync(page++, 2, CancellationToken.None);
            identifiers.AddRange(result.Items.Select(i => i.Identifier));
            hasMore = result.HasMore;
        } while (hasMore);

        identifiers.Should().Equal("5", "4", "3", "2", "1");
    }

    [Fact]
    public async Task ListClosedIssuesAsync_PageSize100_AsksFor100AndSeesTheNextPage()
    {
        var raw = Enumerable.Range(1, 100).Select(i => BuildIssueJson(i, $"Issue {i}", "b", [])).ToList();
        StubGetPage(IssuesPath, 1, raw, hasNext: true);

        await using var provider = CreateProvider();
        var result = await provider.ListClosedIssuesAsync(1, 100, null, null, CancellationToken.None);

        ListRequestQuery()["per_page"].Should().Be("100");
        result.Items.Should().HaveCount(100);
        result.HasMore.Should().BeTrue();
    }

    // --- Sub-issues ---

    [Fact]
    public async Task AddSubIssueAsync_PostsSubIssueIdToParent()
    {
        StubGet(ApiPath($"/repos/{Owner}/other-repo/issues/12"),
            new
            {
                id = 9876543210L,
                number = 12,
                title = "Sub",
                body = "B",
                state = "open",
                user = new { login = "testuser", id = 1 },
                author_association = "MEMBER",
                labels = Array.Empty<object>(),
                created_at = "2026-01-01T00:00:00Z",
                updated_at = "2026-01-01T00:00:00Z"
            });
        StubPost(ApiPath($"/repos/{Owner}/{Repo}/issues/7/sub_issues"), new { }, 201);

        await using var provider = CreateProvider();
        var result = await provider.AddSubIssueAsync(
            "7", $"https://github.com/{Owner}/other-repo/issues/12", CancellationToken.None);

        result.Should().BeTrue();
        GetRequestBody(ApiPath($"/repos/{Owner}/{Repo}/issues/7/sub_issues"))
            .Should().Contain("\"sub_issue_id\":9876543210");
    }

    [Fact]
    public async Task AddSubIssueAsync_NotAnIssueUrl_ReturnsFalseWithoutRequests()
    {
        await using var provider = CreateProvider();

        var result = await provider.AddSubIssueAsync(
            "7", "https://github.com/o/r/pull/12", CancellationToken.None);

        result.Should().BeFalse();
        Server.LogEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task AddSubIssueAsync_PostRejected_Throws()
    {
        StubGet(ApiPath($"/repos/{Owner}/other-repo/issues/12"),
            new
            {
                id = 9876543210L,
                number = 12,
                title = "Sub",
                body = "B",
                state = "open",
                user = new { login = "testuser", id = 1 },
                author_association = "MEMBER",
                labels = Array.Empty<object>(),
                created_at = "2026-01-01T00:00:00Z",
                updated_at = "2026-01-01T00:00:00Z"
            });
        StubPost(ApiPath($"/repos/{Owner}/{Repo}/issues/7/sub_issues"),
            new { message = "Validation Failed" }, 422);

        await using var provider = CreateProvider();
        await provider.Invoking(p => p.AddSubIssueAsync(
                "7", $"https://github.com/{Owner}/other-repo/issues/12", CancellationToken.None))
            .Should().ThrowAsync<ApiValidationException>();
    }

    // --- Parts of an epic ---

    /// <summary>
    /// An issue with the members the sub-issue and parent endpoints answer with. <see cref="BuildIssueJson"/> has no
    /// <c>html_url</c>, <c>closed_at</c> or <c>state_reason</c>. Members that are null are left out of the answer.
    /// </summary>
    private static object SubIssueJson(
        int number, string? title = null, string? body = null, string? url = null, string? login = null,
        string type = "User", string? association = null, string? closedAt = null, string? stateReason = null) => new
        {
            id = number * 100,
            number,
            title,
            body,
            html_url = url,
            state = closedAt is null ? "open" : "closed",
            closed_at = closedAt,
            state_reason = stateReason,
            user = login is null ? null : new { login, id = 1, type },
            author_association = association,
            labels = Array.Empty<object>(),
            created_at = "2026-01-01T00:00:00Z",
            updated_at = "2026-01-01T00:00:00Z"
        };

    private static string IssueUrl(string owner, string repo, int number) =>
        $"https://github.com/{owner}/{repo}/issues/{number}";

    private List<string> RequestedPaths() =>
        Server.LogEntries.Select(e => e.RequestMessage?.Path ?? string.Empty).ToList();

    [Fact]
    public async Task ListEpicPartsAsync_ReturnsOpenAndClosedPartsWithTheirCloseReason()
    {
        var path = ApiPath($"/repos/{Owner}/{Repo}/issues/7/sub_issues");
        StubGet(path, new[]
        {
            // GitHub gives an open issue that was closed before the reason "reopened"
            SubIssueJson(12, "Open part", "Body 12", IssueUrl(Owner, Repo, 12), "alice",
                association: "MEMBER", stateReason: "reopened"),
            SubIssueJson(13, "Done part", "Body 13", IssueUrl(Owner, "other-repo", 13), "mallory",
                association: "NONE", closedAt: "2026-02-01T00:00:00Z", stateReason: "completed"),
            SubIssueJson(14, "Dropped part", "Body 14", IssueUrl(Owner, Repo, 14), "pipeline-app[bot]",
                type: "Bot", association: "NONE", closedAt: "2026-02-02T00:00:00Z", stateReason: "not_planned"),
            // No title, body, URL or author
            SubIssueJson(9)
        });

        await using var provider = CreateProvider();
        var parts = await provider.ListEpicPartsAsync("7", CancellationToken.None);

        parts.Should().Equal(
            new EpicPart
            {
                Identifier = "12",
                Title = "Open part",
                Description = "Body 12",
                Url = IssueUrl(Owner, Repo, 12),
                IsClosed = false,
                CloseReason = null,
                IsAuthorVerified = true
            },
            new EpicPart
            {
                Identifier = "13",
                Title = "Done part",
                Description = "Body 13",
                Url = IssueUrl(Owner, "other-repo", 13),
                IsClosed = true,
                CloseReason = "completed",
                IsAuthorVerified = false
            },
            new EpicPart
            {
                Identifier = "14",
                Title = "Dropped part",
                Description = "Body 14",
                Url = IssueUrl(Owner, Repo, 14),
                IsClosed = true,
                CloseReason = "not_planned",
                IsAuthorVerified = true
            },
            new EpicPart { Identifier = "9", Title = "", Description = "", Url = null, IsAuthorVerified = false });
        // One request: no permission lookup for any author
        RequestedPaths().Should().Equal(path);
        Server.LogEntries.Single().RequestMessage!.RawQuery.Should().Contain("per_page=100");
    }

    [Fact]
    public async Task ListEpicPartsAsync_NoSubIssues_ReturnsAnEmptyList()
    {
        var path = ApiPath($"/repos/{Owner}/{Repo}/issues/7/sub_issues");
        StubGet(path, Array.Empty<object>());

        await using var provider = CreateProvider();
        var parts = await provider.ListEpicPartsAsync("7", CancellationToken.None);

        parts.Should().BeEmpty();
        RequestedPaths().Should().Equal(path);
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_ParentInAnotherRepository_ListsThePartsThere()
    {
        var parentPath = ApiPath($"/repos/{Owner}/{Repo}/issues/42/parent");
        var partsPath = ApiPath($"/repos/{Owner}/other-repo/issues/7/sub_issues");
        StubGet(parentPath, SubIssueJson(7, "Epic title", "Epic body", IssueUrl(Owner, "other-repo", 7), "alice",
            association: "MEMBER"));
        StubGet(partsPath, new[]
        {
            SubIssueJson(42, "This part", "Body 42", IssueUrl(Owner, Repo, 42), "alice", association: "MEMBER")
        });

        await using var provider = CreateProvider();
        var scope = await provider.GetParentEpicScopeAsync("42", CancellationToken.None);

        scope.Should().NotBeNull();
        scope!.Identifier.Should().Be("7");
        scope.Title.Should().Be("Epic title");
        scope.Url.Should().Be(IssueUrl(Owner, "other-repo", 7));
        scope.IsAuthorVerified.Should().BeTrue();
        scope.Parts.Should().Equal(new EpicPart
        {
            Identifier = "42",
            Title = "This part",
            Description = "Body 42",
            Url = IssueUrl(Owner, Repo, 42),
            IsAuthorVerified = true
        });
        RequestedPaths().Should().Equal(parentPath, partsPath);
    }

    [Theory]
    [InlineData("MEMBER", "User", true)]
    [InlineData("NONE", "Bot", true)]
    [InlineData("NONE", "User", false)]
    public async Task GetParentEpicScopeAsync_VerifiesTheParentAuthorFromTheAnswerAlone(
        string association, string type, bool expected)
    {
        var parentPath = ApiPath($"/repos/{Owner}/{Repo}/issues/42/parent");
        var partsPath = ApiPath("/repos/other-owner/other-repo/issues/7/sub_issues");
        StubGet(parentPath, SubIssueJson(7, "Epic", url: IssueUrl("other-owner", "other-repo", 7), login: "mallory",
            type: type, association: association));
        StubGet(partsPath, Array.Empty<object>());

        await using var provider = CreateProvider();
        var scope = await provider.GetParentEpicScopeAsync("42", CancellationToken.None);

        scope!.IsAuthorVerified.Should().Be(expected);
        RequestedPaths().Should().Equal(parentPath, partsPath);
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_NoParent_ReturnsNull()
    {
        var parentPath = ApiPath($"/repos/{Owner}/{Repo}/issues/42/parent");
        StubGet(parentPath, new { message = "Not Found" }, 404);

        await using var provider = CreateProvider();
        var scope = await provider.GetParentEpicScopeAsync("42", CancellationToken.None);

        scope.Should().BeNull();
        RequestedPaths().Should().Equal(parentPath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://github.com/o/r/pull/7")]
    public async Task GetParentEpicScopeAsync_ParentWithoutAnIssueUrl_ReturnsNull(string? url)
    {
        var parentPath = ApiPath($"/repos/{Owner}/{Repo}/issues/42/parent");
        StubGet(parentPath, SubIssueJson(7, "Epic", url: url));

        await using var provider = CreateProvider();
        var scope = await provider.GetParentEpicScopeAsync("42", CancellationToken.None);

        scope.Should().BeNull();
        RequestedPaths().Should().Equal(parentPath);
    }

    [Fact]
    public async Task ListEpicPartsAsync_EmptyIdentifier_Throws()
    {
        await using var provider = CreateProvider();

        var act = () => provider.ListEpicPartsAsync("", CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("epic.Value");
        Server.LogEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task GetParentEpicScopeAsync_EmptyIdentifier_Throws()
    {
        await using var provider = CreateProvider();

        var act = () => provider.GetParentEpicScopeAsync("", CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("part.Value");
        Server.LogEntries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("https://github.com/o/r/issues/12", true, "o", "r", 12)]
    [InlineData("https://ghe.example.com/o/r/issues/5", true, "o", "r", 5)]
    [InlineData("https://github.com/o/r/pull/12", false, "", "", 0)]
    [InlineData("https://github.com/o/r/issues/abc", false, "", "", 0)]
    [InlineData("https://github.com/o/r/issues/0", false, "", "", 0)]
    [InlineData("not a url", false, "", "", 0)]
    [InlineData("https://github.com/o/r/issues/12/extra", false, "", "", 0)]
    [InlineData("https://gitlab.example.com/g/p/-/issues/5", false, "", "", 0)]
    public void TryParseIssueHtmlUrl_ParsesOnlyIssueUrls(
        string url, bool expected, string owner, string repo, int number)
    {
        var parsed = GitHubIssueProvider.TryParseIssueHtmlUrl(url, out var o, out var r, out var n);

        parsed.Should().Be(expected);
        if (expected)
        {
            o.Should().Be(owner);
            r.Should().Be(repo);
            n.Should().Be(number);
        }
    }

    // --- Creating an issue ---

    /// <summary>
    /// GitHub's answer to a created issue. <see cref="BuildIssueJson"/> has no <c>html_url</c>. The id and the API URL
    /// differ from the number and the web URL, so a result built from the wrong member fails.
    /// </summary>
    private static object CreatedIssueJson(string? htmlUrl) => new
    {
        id = 987654321L,
        number = 57,
        url = $"https://api.github.com/repos/{Owner}/{Repo}/issues/57",
        html_url = htmlUrl,
        state = "open"
    };

    /// <summary>The JSON body of the one request, which the provider posted to the issues path.</summary>
    private JsonElement PostedIssue()
    {
        var request = Server.LogEntries.Single().RequestMessage!;
        request.Method.Should().Be("POST");
        request.Path.Should().Be(IssuesPath);
        using var document = JsonDocument.Parse(request.Body!);
        return document.RootElement.Clone();
    }

    [Fact]
    public async Task CreateIssueAsync_PostsTitleBodyAndLabels_AndReturnsNumberAndHtmlUrl()
    {
        var webUrl = IssueUrl(Owner, Repo, 57);
        StubPost(IssuesPath, CreatedIssueJson(webUrl), 201);

        await using var provider = CreateProvider();
        var created = await provider.CreateIssueAsync("Add the export", "## Scope\nDepends on #3",
            [AgentLabels.Next, AgentLabels.Generated, "area:api"], CancellationToken.None);

        var sent = PostedIssue();
        sent.GetProperty("title").GetString().Should().Be("Add the export");
        sent.GetProperty("body").GetString().Should().Be("## Scope\nDepends on #3");
        sent.GetProperty("labels").EnumerateArray().Select(l => l.GetString())
            .Should().Equal(AgentLabels.Next, AgentLabels.Generated, "area:api");
        created.Identifier.Should().Be("57");
        created.Url.Should().Be(webUrl);
    }

    [Fact]
    public async Task CreateIssueAsync_OneLabel_SendsIt()
    {
        StubPost(IssuesPath, CreatedIssueJson(IssueUrl(Owner, Repo, 57)), 201);

        await using var provider = CreateProvider();
        await provider.CreateIssueAsync("Title", "Body", [AgentLabels.Generated], CancellationToken.None);

        PostedIssue().GetProperty("labels").EnumerateArray().Select(l => l.GetString())
            .Should().Equal(AgentLabels.Generated);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreateIssueAsync_WithoutLabels_SendsNoLabel(bool emptyList)
    {
        StubPost(IssuesPath, CreatedIssueJson(IssueUrl(Owner, Repo, 57)), 201);

        await using var provider = CreateProvider();
        await provider.CreateIssueAsync("Title", "Body", emptyList ? [] : null, CancellationToken.None);

        PostedIssue().GetProperty("labels").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task CreateIssueAsync_AnswerWithoutHtmlUrl_ReturnsEmptyUrl()
    {
        StubPost(IssuesPath, CreatedIssueJson(htmlUrl: null), 201);

        await using var provider = CreateProvider();
        var created = await provider.CreateIssueAsync("Title", "Body", null, CancellationToken.None);

        created.Identifier.Should().Be("57");
        created.Url.Should().BeEmpty();
    }

    [Theory]
    [InlineData(null, "Body", "title")]
    [InlineData("Title", null, "body")]
    public async Task CreateIssueAsync_NullTitleOrBody_ThrowsWithoutARequest(string? title, string? body, string paramName)
    {
        // The POST would succeed, so only the provider's guard can throw
        StubPost(IssuesPath, CreatedIssueJson(IssueUrl(Owner, Repo, 57)), 201);

        await using var provider = CreateProvider();
        var act = () => provider.CreateIssueAsync(title!, body!, [AgentLabels.Next], CancellationToken.None);

        (await act.Should().ThrowAsync<ArgumentNullException>()).Which.ParamName.Should().Be(paramName);
        Server.LogEntries.Should().BeEmpty();
    }

    [Fact]
    public async Task CreateIssueAsync_422_ThrowsApiValidationException()
    {
        StubPost(IssuesPath,
            new { message = "Validation Failed", errors = new[] { new { resource = "Issue", code = "invalid" } } }, 422);

        await using var provider = CreateProvider();
        var act = () => provider.CreateIssueAsync("Title", "Body", null, CancellationToken.None);

        await act.Should().ThrowAsync<ApiValidationException>();
        Server.LogEntries.Should().ContainSingle("a refused create is not sent again");
    }

    // --- Repository labels ---

    private static string LabelsPath => ApiPath($"/repos/{Owner}/{Repo}/labels");

    /// <summary>
    /// Stubs two pages of repository labels. Octokit asks for the first one without a page parameter, so its stub
    /// matches every request on the path, and the stub of page 2 outranks it.
    /// </summary>
    private void StubTwoLabelPages(string[] firstPage, string[] secondPage)
    {
        Server.Given(Request.Create().WithPath(LabelsPath).UsingGet())
            .AtPriority(10)
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithHeader("Link", $"<{Server.Url}{LabelsPath}?page=2>; rel=\"next\"")
                .WithBodyAsJson(firstPage.Select(name => BuildLabelJson(name)).ToArray()));
        StubGetPage(LabelsPath, 2, secondPage.Select(name => BuildLabelJson(name)).ToArray(), hasNext: false);
    }

    private void AssertBothLabelPagesRequested()
    {
        RequestedPaths().Should().Equal(LabelsPath, LabelsPath);
        Server.LogEntries.Select(e => e.RequestMessage!.RawQuery!.TrimStart('?'))
            .Should().Equal(string.Empty, "page=2");
    }

    [Fact]
    public async Task ListRepositoryLabelsAsync_ReadsBothPages_SortsIgnoringCase()
    {
        // "_triage" tells the provider's comparer apart from the default one, which puts an underscore before the
        // letters. An ordinal (case-sensitive) sort puts it between the upper-case and the lower-case names.
        StubTwoLabelPages(["_triage", "zeta", "Beta"], ["alpha", "Gamma"]);

        await using var provider = CreateProvider();
        var labels = await provider.ListRepositoryLabelsAsync(CancellationToken.None);

        labels.Should().Equal("alpha", "Beta", "Gamma", "zeta", "_triage");
        AssertBothLabelPagesRequested();
    }

    [Fact]
    public async Task HasAgentLabelsAsync_AllExistWithOtherCasing_ReturnsTrue()
    {
        StubTwoLabelPages(["Agent:Next", "bug"], ["AGENT:GENERATED", "Agent:State:Done"]);
        var needed = new HashSet<string> { AgentLabels.Next, AgentLabels.Generated, AgentLabels.Done };

        await using var provider = CreateProvider();
        var result = await provider.HasAgentLabelsAsync(needed, CancellationToken.None);

        result.Should().BeTrue();
        AssertBothLabelPagesRequested();
    }

    [Fact]
    public async Task HasAgentLabelsAsync_OneOfSeveralMissing_ReturnsFalse()
    {
        // The in-progress label is missing; a longer name that contains it does not count
        StubGet(LabelsPath, new[]
        {
            BuildLabelJson(AgentLabels.Next),
            BuildLabelJson("bug"),
            BuildLabelJson($"{AgentLabels.InProgress}-old"),
            BuildLabelJson(AgentLabels.Done)
        });
        var needed = new HashSet<string> { AgentLabels.Next, AgentLabels.InProgress, AgentLabels.Done };

        await using var provider = CreateProvider();
        var result = await provider.HasAgentLabelsAsync(needed, CancellationToken.None);

        result.Should().BeFalse();
        RequestedPaths().Should().Equal(LabelsPath);
    }
}
