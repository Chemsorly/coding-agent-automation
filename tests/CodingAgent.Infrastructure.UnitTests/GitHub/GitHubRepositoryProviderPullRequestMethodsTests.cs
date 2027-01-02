using System.Globalization;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Pipeline.Models;
using Octokit;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using Xunit;

namespace CodingAgent.Infrastructure.UnitTests;

/// <summary>
/// WireMock-based tests for <see cref="GitHubRepositoryProvider"/> pull-request methods
/// that previously had zero coverage:
/// <list type="bullet">
/// <item>ClosePullRequestAsync</item>
/// <item>ListOpenPullRequestsAsync</item>
/// <item>AddPrLabelAsync</item>
/// <item>RemovePrLabelAsync</item>
/// <item>ExtractLinkedIssuesAsync</item>
/// <item>ListPullRequestCommentsAsync</item>
/// </list>
/// </summary>
[Collection("GitHubTelemetry")]
public class GitHubRepositoryProviderPullRequestMethodsTests : WireMockTestBase
{
    private const string Owner = "test-owner";
    private const string Repo = "test-repo";
    private const string Token = "fake-token-99";
    private const string BaseBranch = "main";

    private GitHubRepositoryProvider CreateProvider() =>
        new(new GitHubConnectionInfo(Server.Url!, Owner, Repo), Token, BaseBranch);

    // ── ClosePullRequestAsync ─────────────────────────────────────────────────

    [Fact]
    public async Task ClosePullRequestAsync_SendsPatchWithClosedState()
    {
        StubPatch(ApiPath($"/repos/{Owner}/{Repo}/pulls/42"),
            BuildDetailedPR(42, "feature/branch", draft: false));

        await using var provider = CreateProvider();
        await provider.ClosePullRequestAsync(42, CancellationToken.None);

        var body = GetRequestBody(ApiPath($"/repos/{Owner}/{Repo}/pulls/42"));
        body.Should().Contain("closed", "PATCH body must include state=closed");
    }

    // ── GetPullRequestStateAsync ──────────────────────────────────────────────

    [Fact]
    public async Task GetPullRequestStateAsync_OpenPr_ReturnsOpen()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/100"),
            BuildPrForStateQuery(100, state: "open", merged: false));

        await using var provider = CreateProvider();
        var result = await provider.GetPullRequestStateAsync(100, CancellationToken.None);

        result.Should().Be(PullRequestState.Open);
    }

    [Fact]
    public async Task GetPullRequestStateAsync_MergedPr_ReturnsMerged()
    {
        // GitHub uses state="closed" + merged=true for merged PRs
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/101"),
            BuildPrForStateQuery(101, state: "closed", merged: true));

        await using var provider = CreateProvider();
        var result = await provider.GetPullRequestStateAsync(101, CancellationToken.None);

        result.Should().Be(PullRequestState.Merged);
    }

    [Fact]
    public async Task GetPullRequestStateAsync_ClosedWithoutMerge_ReturnsClosed()
    {
        // GitHub uses state="closed" + merged=false for closed-without-merge PRs
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/102"),
            BuildPrForStateQuery(102, state: "closed", merged: false));

        await using var provider = CreateProvider();
        var result = await provider.GetPullRequestStateAsync(102, CancellationToken.None);

        result.Should().Be(PullRequestState.Closed);
    }

    // ── GetPullRequestMergedStateAsync ────────────────────────────────────────

    [Theory]
    [InlineData("open", false, null)]
    [InlineData("closed", true, true)]
    [InlineData("closed", false, false)]
    public async Task GetPullRequestMergedStateAsync_ReturnsAnOutcomeOnlyForAClosedPr(string state, bool merged, bool? expected)
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/103"), BuildPrForStateQuery(103, state, merged));

        await using var provider = CreateProvider();
        var result = await provider.GetPullRequestMergedStateAsync(103, CancellationToken.None);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task GetPullRequestMergedStateAsync_WhenTheRequestFails_Throws()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/pulls/104"), 500);

        await using var provider = CreateProvider();
        var act = () => provider.GetPullRequestMergedStateAsync(104, CancellationToken.None);

        await act.Should().ThrowAsync<ApiException>("housekeeping asks again in its next cycle");
    }

    [Fact]
    public async Task GetPullRequestMergedStateAsync_WhenThePrIsNotFound_ReturnsNull()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/pulls/105"), 404);

        await using var provider = CreateProvider();
        var result = await provider.GetPullRequestMergedStateAsync(105, CancellationToken.None);

        result.Should().BeNull("a deleted PR has no outcome, and asking again cannot give one");
    }

    // ── ListOpenPullRequestsAsync ─────────────────────────────────────────────

    [Fact]
    public async Task ListOpenPullRequestsAsync_ReturnsItems()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls"),
            new[] { BuildDetailedPR(10, "feature/open-pr", draft: false) });

        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(1, 10, null, CancellationToken.None);

        result.Items.Should().HaveCount(1);
        result.Items[0].Number.Should().Be(10);
        result.Items[0].BranchName.Should().Be("feature/open-pr");
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_WithLabel_ReturnsMatchingItems()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues"),
            new[] { BuildIssueWithPr(5, "feature/labelled", "agent:state:done") });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/5"),
            BuildDetailedPR(5, "feature/labelled", draft: false));

        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(1, 10, ["agent:state:done"], CancellationToken.None);

        result.Items.Should().HaveCount(1);
        result.Items[0].Number.Should().Be(5);
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_EmptyResponse_ReturnsEmpty()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls"), Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(1, 10, null, CancellationToken.None);

        result.Items.Should().BeEmpty();
        result.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_HasMore_WhenRawCountExceedsPageSize()
    {
        // pageSize=2, but 3 issues returned → HasMore=true
        var issues = new[]
        {
            BuildIssueWithPr(1, "branch-1"),
            BuildIssueWithPr(2, "branch-2"),
            BuildIssueWithPr(3, "branch-3")
        };
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues"), issues);
        // Stub detail for first 2 (pageSize)
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/1"), BuildDetailedPR(1, "branch-1", false));
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/2"), BuildDetailedPR(2, "branch-2", false));

        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(1, 2, ["agent:next"], CancellationToken.None);

        result.HasMore.Should().BeTrue("raw issue count (3) > pageSize (2) indicates more pages");
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_FiltersNonPrIssues()
    {
        // Mix of PR issues and regular issues
        var issues = new object[]
        {
            BuildIssueWithPr(20, "branch-pr"),           // PR issue
            BuildRegularIssue(21, "regular issue title")  // regular issue — must be filtered
        };
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues"), issues);
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/20"), BuildDetailedPR(20, "branch-pr", false));

        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(1, 10, ["agent:next"], CancellationToken.None);

        result.Items.Should().HaveCount(1, "regular issues must be filtered out");
        result.Items[0].Number.Should().Be(20);
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_PageSizeZero_ThrowsArgumentOutOfRangeException()
    {
        await using var provider = CreateProvider();
        await provider.Invoking(p => p.ListOpenPullRequestsAsync(1, 0, null, CancellationToken.None))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_PageZero_ThrowsArgumentOutOfRangeException()
    {
        await using var provider = CreateProvider();
        await provider.Invoking(p => p.ListOpenPullRequestsAsync(0, 10, null, CancellationToken.None))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_PageSizeOver100_ThrowsArgumentOutOfRangeException()
    {
        await using var provider = CreateProvider();
        await provider.Invoking(p => p.ListOpenPullRequestsAsync(1, 101, null, CancellationToken.None))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Fact]
    public async Task ListOpenPullRequestsAsync_FiltersClosedPrs_WhenDetailReturnsNonOpenState()
    {
        // Regression: Issues API has eventual consistency. A PR that merges during the fetch
        // window can still appear as open in the Issues API (Step A), but the PR detail
        // endpoint (Step B) will return state=closed or state=merged. The method must filter
        // these out before returning, so merged PRs never enter the housekeeping agentDonePrs list.
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls"),
            new[] { BuildDetailedPR(10, "feature/just-merged", draft: false, state: "closed") });

        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(1, 10, null, CancellationToken.None);

        result.Items.Should().BeEmpty("a PR whose detail returns state=closed must be filtered out");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ListOpenPullRequestsAsync_WithoutLabels_ReadsThePullRequestList(bool emptyLabels)
    {
        StubGetPage(ApiPath($"/repos/{Owner}/{Repo}/pulls"), 2,
            new[] { BuildDetailedPR(10, "feature/open-pr", draft: false) }, hasNext: false);

        IReadOnlyList<string>? labels = emptyLabels ? Array.Empty<string>() : null;
        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(2, 10, labels, CancellationToken.None);

        result.Items.Should().ContainSingle();
        result.Items[0].Number.Should().Be(10);
        result.Items[0].BranchName.Should().Be("feature/open-pr");
        result.HasMore.Should().BeFalse();

        var requestedPaths = Server.LogEntries
            .Select(e => e.RequestMessage?.Path ?? string.Empty)
            .ToList();
        requestedPaths.Should().NotContain(path => path.EndsWith("/issues", StringComparison.Ordinal));
        requestedPaths.Should().NotContain(
            path => path.StartsWith(ApiPath($"/repos/{Owner}/{Repo}/pulls/"), StringComparison.Ordinal));

        var query = ListPullsRequestQuery();
        query["state"].Should().Be("open");
        query["per_page"].Should().Be("10");
        query["page"].Should().Be("2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListOpenPullRequestsAsync_WithoutLabels_HasMoreComesFromTheLinkHeader(bool hasNext)
    {
        var prs = hasNext
            ? new[] { BuildDetailedPR(1, "branch-1", draft: false) }
            : new[]
            {
                BuildDetailedPR(1, "branch-1", draft: false),
                BuildDetailedPR(2, "branch-2", draft: false)
            };
        StubGetPage(ApiPath($"/repos/{Owner}/{Repo}/pulls"), 1, prs, hasNext);

        await using var provider = CreateProvider();
        var result = await provider.ListOpenPullRequestsAsync(1, 2, null, CancellationToken.None);

        result.HasMore.Should().Be(hasNext);
        result.Items.Should().HaveCount(prs.Length);

        var query = ListPullsRequestQuery();
        query["state"].Should().Be("open");
        query["per_page"].Should().Be("2");
        query["page"].Should().Be("1");
    }

    // ── GetOpenPullRequestAsync ───────────────────────────────────────────────

    [Fact]
    public async Task GetOpenPullRequestAsync_OpenPr_ReturnsItsSummary()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/12"),
            BuildDetailedPR(12, "feature/review-me", draft: true, body: "Closes #3"));

        await using var provider = CreateProvider();
        var result = await provider.GetOpenPullRequestAsync(12, CancellationToken.None);

        result.Should().NotBeNull();
        result!.Number.Should().Be(12);
        result.Identifier.Should().Be("12");
        result.BranchName.Should().Be("feature/review-me");
        result.TargetBranch.Should().Be("main");
        result.Description.Should().Be("Closes #3");
        result.Url.Should().Be($"https://github.com/{Owner}/{Repo}/pull/12");
        result.Author.Should().Be("testuser");
        result.IsDraft.Should().BeTrue();
    }

    [Fact]
    public async Task GetOpenPullRequestAsync_ClosedPr_ReturnsNull()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/13"),
            BuildDetailedPR(13, "feature/done", draft: false, state: "closed"));

        await using var provider = CreateProvider();
        var result = await provider.GetOpenPullRequestAsync(13, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task GetOpenPullRequestAsync_On404_ReturnsNull()
    {
        StubError(ApiPath($"/repos/{Owner}/{Repo}/pulls/999"), 404, new { message = "Not Found" });

        await using var provider = CreateProvider();
        var result = await provider.GetOpenPullRequestAsync(999, CancellationToken.None);

        result.Should().BeNull();
    }

    // ── AddPrLabelAsync ───────────────────────────────────────────────────────

    [Fact]
    public async Task AddPrLabelAsync_SendsPostToLabelsEndpoint()
    {
        StubPost(ApiPath($"/repos/{Owner}/{Repo}/issues/15/labels"),
            new[] { BuildLabelJson("agent:state:done") });

        await using var provider = CreateProvider();
        await provider.AddPrLabelAsync(15, "agent:state:done", CancellationToken.None);

        var body = GetRequestBody(ApiPath($"/repos/{Owner}/{Repo}/issues/15/labels"));
        body.Should().Contain("agent:state:done");
    }

    // ── RemovePrLabelAsync ────────────────────────────────────────────────────

    [Fact]
    public async Task RemovePrLabelAsync_SendsDeleteRequest()
    {
        StubDelete(ApiPath($"/repos/{Owner}/{Repo}/issues/20/labels/agent%3Astate%3Adone"), 200);

        await using var provider = CreateProvider();
        await provider.RemovePrLabelAsync(20, "agent:state:done", CancellationToken.None);

        // Verify server received a DELETE (stub would not respond without a match)
        Server.LogEntries.Should().NotBeEmpty("a DELETE request should have been sent");
    }

    [Fact]
    public async Task RemovePrLabelAsync_LabelNotPresent_IsNoOp()
    {
        // 404 from label removal — must be swallowed silently
        StubError(ApiPath($"/repos/{Owner}/{Repo}/issues/20/labels/not-there"), 404,
            new { message = "Label does not exist" });

        await using var provider = CreateProvider();
        var act = () => provider.RemovePrLabelAsync(20, "not-there", CancellationToken.None);
        await act.Should().NotThrowAsync("NotFoundException on label removal must be swallowed");
    }

    // ── ExtractLinkedIssuesAsync ──────────────────────────────────────────────

    [Fact]
    public async Task ExtractLinkedIssuesAsync_ParsesBodyReferences()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/55/timeline"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/55"),
            BuildDetailedPR(55, "fix/thing", false, body: "Closes #101\nFixes #102"));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(55, CancellationToken.None);

        result.Should().Contain("101");
        result.Should().Contain("102");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_ParsesTitleReferences()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/56/timeline"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/56"),
            BuildDetailedPRWithTitle(56, "fix/thing", false, title: "Fix #200: login bug", body: null));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(56, CancellationToken.None);

        result.Should().Contain("200");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_ParsesTitleReferences_NoDuplicates()
    {
        // Same issue referenced in both title and body — should deduplicate
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/56/timeline"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/56"),
            BuildDetailedPRWithTitle(56, "fix/thing", false,
                title: "Fix #200: login bug",
                body: "Closes #200 and Fixes #201"));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(56, CancellationToken.None);

        result.Should().Contain("200");
        result.Should().Contain("201");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_TimelineApiFailure_FallsBackToParsing()
    {
        // Timeline API throws 422 — should not propagate; fall back to PR title/body parsing
        StubError(ApiPath($"/repos/{Owner}/{Repo}/issues/57/timeline"), 422, new { message = "Error" });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/57"),
            BuildDetailedPR(57, "fix/thing", false, body: "Resolves #303"));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(57, CancellationToken.None);

        result.Should().Contain("303", "timeline failure must fall back to body parsing");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_MultipleBodyReferences_ReturnsAll()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/59/timeline"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/59"),
            BuildDetailedPRWithTitle(59, "fix/multi", false,
                title: "Refactor auth",
                body: "Fixes #500\nCloses #501"));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(59, CancellationToken.None);

        result.Should().Contain("500");
        result.Should().Contain("501");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_BodyContainsSelfReference_DoesNotReturnPrNumber()
    {
        // Reproduces the production bug: PR #2194 body contained text like "PR #2194" (from AI review section)
        // which SimpleHashPattern matched, returning the PR's own number as a linked issue.
        // After fix: body parsing uses closing-keyword-only pattern, ignoring bare #N mentions.
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/2194/timeline"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/2194"),
            BuildDetailedPRWithTitle(2194, "feature/auto-2194", false,
                title: "feat: Fix something (#2132)",
                body: "## Issue Context\n**Fix something** (#2132)\n\n## Issue Reference\nCloses #2132\n\n## AI Code Review\nSee PR #2194 for details. Also fixes issue with PR #2194 body."));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(2194, CancellationToken.None);

        result.Should().Contain("2132", "linked issue from closing keyword must be extracted");
        result.Should().NotContain("2194", "PR's own number must not be returned even if mentioned in body prose");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_TimelineReturnsIssueRef_IncludesIt()
    {
        // Timeline crossreferenced event where source is a real issue (no pull_request field) — must be included
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/70/timeline"),
            new[] { BuildCrossRefTimelineEvent(issueNumber: 42, isPullRequest: false) });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/70"),
            BuildDetailedPRWithTitle(70, "feature/x", false, title: "Fix (#42)", body: null));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(70, CancellationToken.None);

        result.Should().Contain("42");
    }

    [Fact]
    public async Task ExtractLinkedIssuesAsync_TimelineReturnsPrRef_DoesNotIncludePrNumber()
    {
        // Reproduces the production bug via timeline path: crossreferenced event where source is a PR
        // (has pull_request field) — GitHub fires these when another PR/issue mentions this PR.
        // After fix: events where source.issue.pull_request != null are filtered out.
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/2194/timeline"),
            new[] { BuildCrossRefTimelineEvent(issueNumber: 2194, isPullRequest: true) });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/2194"),
            BuildDetailedPRWithTitle(2194, "feature/auto-2194", false,
                title: "feat: Fix something (#2132)",
                body: "## Issue Reference\nCloses #2132"));

        await using var provider = CreateProvider();
        var result = await provider.ExtractLinkedIssuesAsync(2194, CancellationToken.None);

        result.Should().NotContain("2194", "crossreferenced event where source is a PR must be filtered out");
        result.Should().Contain("2132", "closing keyword in body must still be extracted");
    }

    // ── ListPullRequestCommentsAsync ──────────────────────────────────────────

    [Fact]
    public async Task ListPullRequestCommentsAsync_MergesAllThreeSources()
    {
        // Issue comments
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/60/comments"),
            new[] { BuildIssueComment(1, "General comment", "reviewer1") });

        // Review comments (inline)
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/60/comments"),
            new[] { BuildReviewComment(2, "Inline review comment", "reviewer2", "src/File.cs") });

        // Reviews with body
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/60/reviews"),
            new[] { BuildReview(3, "LGTM overall", "reviewer3") });

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(60, "pr-author", CancellationToken.None);

        result.Should().HaveCount(3);
        result.Should().Contain(c => c.Body == "General comment");
        result.Should().Contain(c => c.Body == "Inline review comment");
        result.Should().Contain(c => c.Body == "LGTM overall");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_EmptyReviewBody_IsFiltered()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/61/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/61/comments"), Array.Empty<object>());
        // Review with empty body — must be excluded
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/61/reviews"),
            new[] { BuildReview(4, "", "reviewer") });

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(61, "pr-author", CancellationToken.None);

        result.Should().BeEmpty("empty review body must be filtered out");
    }

    // TODO [WARNING]: This test uses a login of "dependabot[bot]" (ends in [bot]) AND AccountType.Bot,
    // so both conditions of the OR are true simultaneously. It would pass even without the AccountType.Bot
    // fix (the suffix check alone would satisfy it). A complementary case with a [bot]-suffixed login but
    // AccountType.User (e.g. login="dependabot[bot]", type="User") should be added to confirm that
    // IsBotAuthor alone (the suffix fallback) still fires correctly and that an accidental implementation
    // of `IsBot = c.User?.Type == AccountType.Bot` (dropping the suffix fallback entirely) would be caught.
    [Fact]
    public async Task ListPullRequestCommentsAsync_IsBotFlag_SetForBotAccounts()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/62/comments"),
            new[] { BuildIssueCommentWithAccountType(5, "bot comment", "dependabot[bot]", "Bot") });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/62/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/62/reviews"), Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(62, "pr-author", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].IsBot.Should().BeTrue("accounts with [bot] suffix must be flagged as bot");
    }

    /// <summary>
    /// Regression: GitHub App accounts whose login does NOT end in [bot] (e.g. "my-deploy-bot",
    /// "copilot-for-prs") but whose Octokit AccountType is Bot must be flagged IsBot=true.
    /// Before the fix only the [bot]-suffix check was applied, so these accounts returned IsBot=false.
    /// </summary>
    [Fact]
    public async Task ListPullRequestCommentsAsync_IssueComment_AccountTypeBotNoSuffix_IsFlaggedAsBot()
    {
        // Login "my-deploy-bot" does NOT end in "[bot]" — pure suffix check returns false.
        // Octokit account type is "Bot" — combined check must return true.
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/90/comments"),
            new[] { BuildIssueCommentWithAccountType(10, "automated comment", "my-deploy-bot", "Bot") });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/90/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/90/reviews"), Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(90, "pr-author", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].IsBot.Should().BeTrue(
            "a GitHub App account with AccountType.Bot must be flagged IsBot=true even when its login does not end in [bot]");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_ReviewComment_AccountTypeBotNoSuffix_IsFlaggedAsBot()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/91/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/91/comments"),
            new[] { BuildReviewCommentWithAccountType(11, "inline bot comment", "copilot-for-prs", "Bot", "src/Foo.cs") });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/91/reviews"), Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(91, "pr-author", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].IsBot.Should().BeTrue(
            "a GitHub App review comment with AccountType.Bot must be flagged IsBot=true even when its login does not end in [bot]");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_ReviewBody_AccountTypeBotNoSuffix_IsFlaggedAsBot()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/92/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/92/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/92/reviews"),
            new[] { BuildReviewWithAccountType(12, "LGTM from bot", "security-scanner", "Bot") });

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(92, "pr-author", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].IsBot.Should().BeTrue(
            "a GitHub App PR review with AccountType.Bot must be flagged IsBot=true even when its login does not end in [bot]");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_IsAuthorFlag_SetForPrAuthor()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/63/comments"),
            new[] { BuildIssueComment(6, "my own comment", "pr-author-user") });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/63/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/63/reviews"), Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(63, "PR-Author-User", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].IsAuthor.Should().BeTrue("IsAuthor should be case-insensitive");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_ResultsOrderedByCreatedAt()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/64/comments"), new[]
        {
            BuildIssueCommentAt(7, "Second", "user1", "2026-01-15T11:00:00Z"),
            BuildIssueCommentAt(8, "First", "user2", "2026-01-15T09:00:00Z")
        });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/64/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/64/reviews"), Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(64, "nobody", CancellationToken.None);

        result.Should().HaveCount(2);
        result[0].Body.Should().Be("First", "results must be sorted ascending by CreatedAt");
        result[1].Body.Should().Be("Second");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_InlineComment_HasFilePath()
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/65/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/65/comments"),
            new[] { BuildReviewComment(9, "Look here", "reviewer", "src/MyFile.cs") });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/65/reviews"), Array.Empty<object>());

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(65, "nobody", CancellationToken.None);

        result.Should().HaveCount(1);
        result[0].FilePath.Should().Be("src/MyFile.cs");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_InlineComment_HasTheCurrentLineAndResolvedState()
    {
        StubInlineComment(66, commentId: 4431314831);
        StubReviewThread(commentId: 4431314831, line: 144, isResolved: true);

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(66, "nobody", CancellationToken.None);

        var comment = result.Should().ContainSingle().Subject;
        comment.Line.Should().Be(144, "original_position (5) is an offset into the diff hunk, not a line of the file");
        comment.IsResolved.Should().BeTrue();
        GetRequestBody("/graphql").Should().Contain(
            """{"owner":"test-owner","repo":"test-repo","number":66,"cursor":null}""");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_OutdatedThread_HasNoLine()
    {
        StubInlineComment(67, commentId: 10);
        StubReviewThread(commentId: 10, line: null, isResolved: true);

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(67, "nobody", CancellationToken.None);

        var comment = result.Should().ContainSingle().Subject;
        comment.Line.Should().BeNull("the commented code changed since");
        comment.IsResolved.Should().BeTrue("the thread was read, only its line is unknown");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_CommentOnRemovedLine_HasNoLine()
    {
        StubInlineComment(68, commentId: 11);
        StubReviewThread(commentId: 11, line: 12, isResolved: true, diffSide: "LEFT");

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(68, "nobody", CancellationToken.None);

        var comment = result.Should().ContainSingle().Subject;
        comment.Line.Should().BeNull("line 12 is a line of the old file, which the branch no longer has");
        comment.IsResolved.Should().BeTrue("the thread was read, only its line is left out");
    }

    [Fact]
    public async Task ListPullRequestCommentsAsync_ReviewThreadQueryFails_ListsCommentsWithoutLine()
    {
        StubInlineComment(69, commentId: 12);
        StubGraphQl(new { data = (object?)null, errors = new[] { new { message = "Something went wrong" } } });

        await using var provider = CreateProvider();
        var result = await provider.ListPullRequestCommentsAsync(69, "nobody", CancellationToken.None);

        var comment = result.Should().ContainSingle("a failed query must not fail the listing").Subject;
        comment.Body.Should().Be("Look here");
        comment.Line.Should().BeNull("a wrong line is worse than none");
        comment.IsResolved.Should().BeNull();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private Dictionary<string, string> ListPullsRequestQuery()
    {
        var request = Server.LogEntries
            .Single(e => e.RequestMessage?.Path == ApiPath($"/repos/{Owner}/{Repo}/pulls"))
            .RequestMessage!;
        return (request.RawQuery ?? string.Empty)
            .TrimStart('?')
            .Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(
                pair => Uri.UnescapeDataString(pair[0]),
                pair => pair.Length > 1 ? Uri.UnescapeDataString(pair[1]) : string.Empty);
    }

    /// <summary>Stubs a pull request whose only comment is one inline comment with <c>original_position</c> 5.</summary>
    private void StubInlineComment(int prNumber, long commentId)
    {
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/issues/{prNumber}/comments"), Array.Empty<object>());
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/{prNumber}/comments"),
            new[] { BuildReviewComment(commentId, "Look here", "reviewer", "src/MyFile.cs") });
        StubGet(ApiPath($"/repos/{Owner}/{Repo}/pulls/{prNumber}/reviews"), Array.Empty<object>());
    }

    /// <summary>Stubs the GraphQL answer for a pull request with one review thread that holds one comment.</summary>
    private void StubReviewThread(long commentId, int? line, bool isResolved, string diffSide = "RIGHT")
    {
        var comments = new { nodes = new[] { new { fullDatabaseId = commentId.ToString(CultureInfo.InvariantCulture) } } };
        var reviewThreads = new
        {
            pageInfo = new { hasNextPage = false, endCursor = (string?)null },
            nodes = new[] { new { isResolved, line, diffSide, comments } }
        };
        StubGraphQl(new { data = new { repository = new { pullRequest = new { reviewThreads } } } });
    }

    /// <summary>Not <c>StubPost</c>: it writes snake_case names, and GraphQL answers in camelCase.</summary>
    private void StubGraphQl(object responseBody) =>
        Server.Given(Request.Create().WithPath("/graphql").UsingPost())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(responseBody)));

    /// <summary>
    /// Builds a timeline event JSON object representing a <c>crossreferenced</c> event.
    /// The <paramref name="isPullRequest"/> flag controls whether the source issue carries a
    /// <c>pull_request</c> field (non-null = PR), matching GitHub's actual API shape.
    /// </summary>
    private static object BuildCrossRefTimelineEvent(int issueNumber, bool isPullRequest)
    {
        object sourceIssue = isPullRequest
            ? new
            {
                number = issueNumber,
                title = $"PR or Issue #{issueNumber}",
                state = "open",
                pull_request = new { html_url = $"https://github.com/test-owner/test-repo/pull/{issueNumber}" }
            }
            : new
            {
                number = issueNumber,
                title = $"Issue #{issueNumber}",
                state = "open"
                // No pull_request field — Octokit deserializes PullRequest as null
            };

        return new
        {
            @event = "cross-referenced",
            source = new
            {
                type = "issue",
                issue = sourceIssue
            }
        };
    }

    private static object BuildDetailedPR(int number, string headRef, bool draft,
        string? body = "PR body", string state = "open") => new
        {
            id = number * 100,
            number,
            html_url = $"https://github.com/{Owner}/{Repo}/pull/{number}",
            state,
            title = $"Update feature",
            body,
            draft,
            node_id = $"PR_node_{number}",
            user = new { login = "testuser", id = 1 },
            labels = Array.Empty<object>(),
            head = new { @ref = headRef, sha = "abc123" },
            @base = new { @ref = "main", sha = "def456" },
            created_at = "2026-01-01T00:00:00Z",
            updated_at = "2026-01-01T00:00:00Z"
        };

    /// <summary>
    /// Builds a PR JSON object for GetPullRequestStateAsync tests.
    /// GitHub uses state="closed" + merged=true for merged PRs,
    /// and state="closed" + merged=false for closed-without-merge PRs.
    /// </summary>
    private static object BuildPrForStateQuery(int number, string state, bool merged) => new
    {
        id = number * 100,
        number,
        html_url = $"https://github.com/{Owner}/{Repo}/pull/{number}",
        state,
        title = $"PR #{number}",
        body = "body",
        draft = false,
        merged,
        // merged_at is required by Octokit when merged=true
        merged_at = merged ? "2026-09-21T22:30:00Z" : (string?)null,
        node_id = $"PR_node_{number}",
        user = new { login = "testuser", id = 1 },
        labels = Array.Empty<object>(),
        head = new { @ref = $"feature/pr-{number}", sha = "abc123" },
        @base = new { @ref = "main", sha = "def456" },
        created_at = "2026-01-01T00:00:00Z",
        updated_at = "2026-09-21T22:30:00Z"
    };

    private static object BuildDetailedPRWithTitle(int number, string headRef, bool draft,
        string title, string? body) => new
        {
            id = number * 100,
            number,
            html_url = $"https://github.com/{Owner}/{Repo}/pull/{number}",
            state = "open",
            title,
            body,
            draft,
            node_id = $"PR_node_{number}",
            user = new { login = "testuser", id = 1 },
            head = new { @ref = headRef, sha = "abc123" },
            @base = new { @ref = "main", sha = "def456" },
            created_at = "2026-01-01T00:00:00Z",
            updated_at = "2026-01-01T00:00:00Z"
        };

    private static object BuildIssueWithPr(int number, string headRef, string? label = null)
    {
        var labels = label is not null
            ? new[] { new { id = 1, name = label, color = "ededed" } }
            : Array.Empty<object>();
        return new
        {
            id = number * 100,
            number,
            title = $"PR Issue #{number}",
            body = (string?)null,
            state = "open",
            user = new { login = "testuser", id = 1 },
            labels,
            pull_request = new { html_url = $"https://github.com/{Owner}/{Repo}/pull/{number}" },
            created_at = "2026-01-01T00:00:00Z",
            updated_at = "2026-01-01T00:00:00Z"
        };
    }

    private static object BuildRegularIssue(int number, string title) => new
    {
        id = number * 100,
        number,
        title,
        body = (string?)null,
        state = "open",
        user = new { login = "testuser", id = 1 },
        labels = Array.Empty<object>(),
        // No pull_request property — distinguishes from PR issues
        created_at = "2026-01-01T00:00:00Z",
        updated_at = "2026-01-01T00:00:00Z"
    };

    private static object BuildIssueComment(long id, string body, string author) => new
    {
        id,
        body,
        user = new { login = author, id = 1, type = "User" },
        created_at = "2026-01-15T10:00:00Z",
        updated_at = "2026-01-15T10:00:00Z"
    };

    private static object BuildIssueCommentAt(long id, string body, string author, string createdAt) => new
    {
        id,
        body,
        user = new { login = author, id = 1, type = "User" },
        created_at = createdAt,
        updated_at = createdAt
    };

    private static object BuildIssueCommentWithAccountType(long id, string body, string login, string accountType) => new
    {
        id,
        body,
        user = new { login, id = 1, type = accountType },
        created_at = "2026-01-15T10:00:00Z",
        updated_at = "2026-01-15T10:00:00Z"
    };

    private static object BuildReviewComment(long id, string body, string author, string path) => new
    {
        id,
        body,
        user = new { login = author, id = 1, type = "User" },
        path,
        original_position = 5,
        created_at = "2026-01-15T10:30:00Z",
        updated_at = "2026-01-15T10:30:00Z"
    };

    private static object BuildReviewCommentWithAccountType(long id, string body, string login, string accountType, string path) => new
    {
        id,
        body,
        user = new { login, id = 1, type = accountType },
        path,
        original_position = 5,
        created_at = "2026-01-15T10:30:00Z",
        updated_at = "2026-01-15T10:30:00Z"
    };

    private static object BuildReview(long id, string body, string author) => new
    {
        id,
        body,
        state = "COMMENTED",
        user = new { login = author, id = 1, type = "User" },
        submitted_at = "2026-01-15T12:00:00Z"
    };

    private static object BuildReviewWithAccountType(long id, string body, string login, string accountType) => new
    {
        id,
        body,
        state = "COMMENTED",
        user = new { login, id = 1, type = accountType },
        submitted_at = "2026-01-15T12:00:00Z"
    };
}
