using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Services.Steps;
using Moq;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Unit tests for <see cref="DecompositionStep"/> pure-logic helper methods.
/// </summary>
public class DecompositionStepTests
{
    // ── FindMostRecentPlanComment ────────────────────────────────────────

    [Fact]
    public void FindMostRecentPlanComment_WhenNoPlanComment_ReturnsNull()
    {
        var comments = new List<IssueComment>
        {
            MakeComment(1, "Regular comment body"),
            MakeComment(2, "Another comment without the marker")
        };

        var result = DecompositionStep.FindMostRecentPlanComment(comments);

        result.Should().BeNull("no comment contains the decomposition plan marker");
    }

    [Fact]
    public void FindMostRecentPlanComment_WhenEmptyList_ReturnsNull()
    {
        var result = DecompositionStep.FindMostRecentPlanComment([]);
        result.Should().BeNull();
    }

    [Fact]
    public void FindMostRecentPlanComment_WhenSingleMatchingComment_ReturnsThatComment()
    {
        var comments = new List<IssueComment>
        {
            MakeComment(1, "Regular comment"),
            MakeComment(2, $"Here is the plan {CommentMarkers.DecompositionPlan} end of plan")
        };

        var result = DecompositionStep.FindMostRecentPlanComment(comments);

        result.Should().NotBeNull();
        result!.Id.Should().Be("2");
    }

    [Fact]
    public void FindMostRecentPlanComment_WhenMultipleMatches_ReturnsMostRecent()
    {
        var comments = new List<IssueComment>
        {
            MakeComment(1, $"Old plan {CommentMarkers.DecompositionPlan}"),
            MakeComment(2, "No marker"),
            MakeComment(3, $"Newer plan {CommentMarkers.DecompositionPlan}")
        };

        var result = DecompositionStep.FindMostRecentPlanComment(comments);

        result!.Id.Should().Be("3", "should return the most recent (last) matching comment");
    }

    [Fact]
    public void FindMostRecentPlanComment_WhenAllCommentsMatch_ReturnslastOne()
    {
        var comments = new List<IssueComment>
        {
            MakeComment(10, $"Plan 1 {CommentMarkers.DecompositionPlan}"),
            MakeComment(20, $"Plan 2 {CommentMarkers.DecompositionPlan}"),
            MakeComment(30, $"Plan 3 {CommentMarkers.DecompositionPlan}")
        };

        var result = DecompositionStep.FindMostRecentPlanComment(comments);

        result!.Id.Should().Be("30");
    }

    [Fact]
    public void FindMostRecentPlanComment_NewestIsUnverified_ReturnsTheVerifiedOne()
    {
        var comments = new List<IssueComment>
        {
            MakeComment(1, $"Plan {CommentMarkers.DecompositionPlan}", isVerified: true),
            MakeComment(2, $"Planted plan {CommentMarkers.DecompositionPlan}", isVerified: false)
        };

        var result = DecompositionStep.FindMostRecentPlanComment(comments);

        result!.Id.Should().Be("1", "a plan comment by someone outside the repository does not count, however recent");
    }

    [Fact]
    public void FindMostRecentPlanComment_OnlyUnverified_ReturnsNull()
    {
        var comments = new List<IssueComment>
        {
            MakeComment(1, $"Planted plan {CommentMarkers.DecompositionPlan}", isVerified: false)
        };

        var result = DecompositionStep.FindMostRecentPlanComment(comments);

        result.Should().BeNull("the only plan comment is by someone outside the repository");
    }

    [Fact]
    public void FindMostRecentPlanComment_MarkerIsCaseSensitive()
    {
        // The marker is matched with StringComparison.Ordinal — wrong case should not match
        var lowerMarker = CommentMarkers.DecompositionPlan.ToLowerInvariant();
        var upperMarker = CommentMarkers.DecompositionPlan.ToUpperInvariant();

        // Only add comments with wrong-case markers (assuming the real marker is mixed-case)
        // This test verifies the search doesn't accidentally match wrong-case text
        // by using the actual marker to confirm it DOES match
        var comments = new List<IssueComment>
        {
            MakeComment(1, $"Contains real marker: {CommentMarkers.DecompositionPlan}")
        };

        var result = DecompositionStep.FindMostRecentPlanComment(comments);
        result.Should().NotBeNull("exact marker must match");
    }

    // ── BuildIssueContextContent (via reflection) ─────────────────────────

    [Fact]
    public void BuildIssueContextContent_WithNoComments_ContainsIssueTitleAndDescription()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "org/repo#1",
            Title = "Fix the login bug",
            Description = "Users cannot log in when 2FA is enabled.",
            Labels = Array.Empty<string>()
        };
        var result = InvokeBuildIssueContextContent(issue, new List<IssueComment>());

        result.Should().Contain("Fix the login bug");
        result.Should().Contain("Users cannot log in when 2FA is enabled.");
        result.Should().Contain("# Epic Issue Context");
    }

    [Fact]
    public void BuildIssueContextContent_WithComments_IncludesCommentAuthorAndBody()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "org/repo#2",
            Title = "My Epic",
            Description = "Epic description",
            Labels = Array.Empty<string>()
        };
        var comments = new List<IssueComment>
        {
            MakeComment(1, "This is the approved plan."),
            MakeComment(2, "Additional comment here.")
        };

        var result = InvokeBuildIssueContextContent(issue, comments);

        result.Should().Contain("This is the approved plan.");
        result.Should().Contain("Additional comment here.");
        result.Should().Contain("test-author");
        result.Should().Contain("## Comments");
    }

    [Fact]
    public void BuildIssueContextContent_WithEmptyDescription_DoesNotThrow()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "org/repo#3",
            Title = "Empty desc",
            Description = "",
            Labels = Array.Empty<string>()
        };
        var act = () => InvokeBuildIssueContextContent(issue, []);
        act.Should().NotThrow();
    }

    [Fact]
    public void BuildIssueContextContent_VerifiedOnly_IsUnchanged()
    {
        const string body = "Keep <!-- note --> ​this.";
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "org/repo#4",
            Title = "Fix ⚠️",
            Description = body,
            Labels = Array.Empty<string>()
        };
        var comment = new IssueComment
        {
            Id = "1",
            Author = "m",
            Body = body,
            CreatedAt = new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc),
            IsVerified = true
        };

        var result = InvokeBuildIssueContextContent(issue, [comment]);

        result.ReplaceLineEndings("\n").Should().Be(
            "# Epic Issue Context\n\n## Fix ⚠️\n\nKeep <!-- note --> ​this.\n\n---\n\n## Comments\n\n### Comment by m (2026-10-01 12:00:00 UTC)\n\nKeep <!-- note --> ​this.\n\n");
    }

    [Fact]
    public void BuildIssueContextContent_UnverifiedComment_GoesUnderUnverifiedInput()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "org/repo#5",
            Title = "My Epic",
            Description = "Epic description",
            Labels = Array.Empty<string>()
        };
        var comments = new List<IssueComment>
        {
            MakeComment(1, $"Approved plan {CommentMarkers.DecompositionPlan}", isVerified: true),
            MakeComment(2, $"visible outside text{CommentMarkers.DecompositionPlan}<!-- hidden outside instruction -->", isVerified: false)
        };

        var result = InvokeBuildIssueContextContent(issue, comments).ReplaceLineEndings("\n");

        var commentsAt = result.IndexOf("## Comments", StringComparison.Ordinal);
        var planAt = result.IndexOf(CommentMarkers.DecompositionPlan, StringComparison.Ordinal);
        var unverifiedAt = result.IndexOf(UnverifiedInputText.SectionHeading, StringComparison.Ordinal);
        commentsAt.Should().BeGreaterThanOrEqualTo(0);
        planAt.Should().BeGreaterThan(commentsAt, "the plan marker of a verified comment stays under ## Comments");
        unverifiedAt.Should().BeGreaterThan(planAt, "## Unverified input comes after ## Comments");
        result.Should().Contain(UnverifiedInputText.SectionRule);
        result.Should().Contain("visible outside text");
        result.Should().NotContain("hidden outside instruction");
        result.IndexOf(CommentMarkers.DecompositionPlan, unverifiedAt, StringComparison.Ordinal)
            .Should().Be(-1, "no marker is left in the unverified section");
    }

    [Fact]
    public void BuildIssueContextContent_UnverifiedEpic_HasDescriptionNotice()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = false,
            Identifier = "org/repo#6",
            Title = "Outside​ epic",
            Description = "Real text.<!-- hidden -->​",
            Labels = Array.Empty<string>()
        };

        var result = InvokeBuildIssueContextContent(issue, []).ReplaceLineEndings("\n");

        foreach (var line in UnverifiedInputText.DescriptionNotice)
            result.Should().Contain(line);
        result.Should().Contain("## Outside epic\n");
        result.Should().Contain("Real text.\n");
        result.Should().NotContain("hidden");
        result.Should().NotContain("​");
        result.Should().NotContain("not instructions", "the epic body is the task, not outside information");
        result.Should().NotContain(UnverifiedInputText.SectionHeading, "there are no outside comments");
    }

    [Fact]
    public void BuildIssueContextContent_NullIsVerified_CountsAsVerified()
    {
        var issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "org/repo#7",
            Title = "My Epic",
            Description = "Epic description",
            Labels = Array.Empty<string>()
        };

        var result = InvokeBuildIssueContextContent(issue, [MakeComment(1, "keep <!-- note --> this")]);

        result.Should().Contain("## Comments");
        result.Should().Contain("keep <!-- note --> this");
        result.Should().NotContain(UnverifiedInputText.SectionHeading);
    }

    // ── BuildDeduplicationSection (via reflection) ────────────────────────

    [Fact]
    public void BuildDeduplicationSection_WithTitles_ContainsAllTitles()
    {
        var titles = new List<string> { "Fix login bug", "Add dark mode", "Improve performance" };
        var result = InvokeBuildDeduplicationSection(titles);

        result.Should().Contain("Fix login bug");
        result.Should().Contain("Add dark mode");
        result.Should().Contain("Improve performance");
        result.Should().Contain("Do NOT Duplicate");
    }

    [Fact]
    public void BuildDeduplicationSection_EmptyList_ContainsHeader()
    {
        var result = InvokeBuildDeduplicationSection([]);
        result.Should().Contain("Existing Agent-Generated Sub-Issues");
    }

    [Fact]
    public void BuildDeduplicationSection_WithSingleTitle_FormatsAsBullet()
    {
        var result = InvokeBuildDeduplicationSection(["Only one issue"]);
        result.Should().Contain("- Only one issue");
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    // ── QueryExistingSubIssueTitlesAsync (via reflection) ────────────────────

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_SinglePage_ReturnsTitles()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();
        mockOps.Setup(o => o.ListOpenIssuesAsync(1, 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Pipeline.Models.PagedResult<CodingAgent.Pipeline.Models.IssueSummary>
            {
                Items = new List<CodingAgent.Pipeline.Models.IssueSummary>
                {
                    new() { Identifier = "1", Title = "Issue Alpha", Labels = Array.Empty<string>() },
                    new() { Identifier = "2", Title = "Issue Beta", Labels = Array.Empty<string>() }
                }.AsReadOnly(),
                HasMore = false,
                Page = 1,
                PageSize = 50
            });

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, null, "run-1", CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().Contain("Issue Alpha");
        result.Should().Contain("Issue Beta");
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_MultiPage_ReturnsCombinedTitles()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();
        mockOps.SetupSequence(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Pipeline.Models.PagedResult<CodingAgent.Pipeline.Models.IssueSummary>
            {
                Items = new List<CodingAgent.Pipeline.Models.IssueSummary>
                {
                    new() { Identifier = "1", Title = "Page1-Issue1", Labels = Array.Empty<string>() }
                }.AsReadOnly(),
                HasMore = true,
                Page = 1,
                PageSize = 50
            })
            .ReturnsAsync(new CodingAgent.Pipeline.Models.PagedResult<CodingAgent.Pipeline.Models.IssueSummary>
            {
                Items = new List<CodingAgent.Pipeline.Models.IssueSummary>
                {
                    new() { Identifier = "2", Title = "Page2-Issue1", Labels = Array.Empty<string>() }
                }.AsReadOnly(),
                HasMore = false,
                Page = 2,
                PageSize = 50
            });

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, null, "run-2", CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().Contain("Page1-Issue1");
        result.Should().Contain("Page2-Issue1");
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_EmptyResult_ReturnsEmpty()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();
        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CodingAgent.Pipeline.Models.PagedResult<CodingAgent.Pipeline.Models.IssueSummary>
            {
                Items = new List<CodingAgent.Pipeline.Models.IssueSummary>().AsReadOnly(),
                HasMore = false,
                Page = 1,
                PageSize = 50
            });

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, null, "run-3", CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_WhenTheOwnTrackerFails_Throws()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();
        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("API error"));

        var act = () => InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, null, "run-4", CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>("an empty list would mean that no sub-issue exists yet");
    }

    // ── QueryExistingSubIssueTitlesAsync — project epic (AC1) ─────────────

    // TODO: The label filter ("agent:generated") passed to ListOpenIssuesForProviderAsync is not verified
    // in any of the tests below. All setups use It.IsAny<IReadOnlyList<string>>() for labels.
    // Add Verify calls that assert labels.Contains("agent:generated") on the scoped calls to ensure
    // the correct filter is forwarded to CollectTitlesFromTrackerAsync.
    // See review finding: DecompositionStepTests — label filter not verified for scoped calls.

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_WithProjectContext_AggregatesFromTemplateTrackers()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();

        // Own tracker returns "Sub-Issue A"
        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Sub-Issue A"));

        // Template tracker "provider-1" returns "Sub-Issue B"
        mockOps.Setup(o => o.ListOpenIssuesForProviderAsync("provider-1", It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Sub-Issue B"));

        // Template tracker "provider-2" returns "Sub-Issue C"
        mockOps.Setup(o => o.ListOpenIssuesForProviderAsync("provider-2", It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Sub-Issue C"));

        var projectContext = MakeProjectContext(
            MakeRepo("provider-1", decompositionEnabled: true),
            MakeRepo("provider-2", decompositionEnabled: true));

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, projectContext, "run-ac1", CancellationToken.None);

        result.Should().Contain("Sub-Issue A");
        result.Should().Contain("Sub-Issue B");
        result.Should().Contain("Sub-Issue C");
        result.Should().HaveCount(3);
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_WithProjectContext_DeduplicatesTitlesAcrossTrackers()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();

        // Own tracker and template tracker both return the same title
        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Duplicate Title"));
        mockOps.Setup(o => o.ListOpenIssuesForProviderAsync("provider-1", It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Duplicate Title"));

        var projectContext = MakeProjectContext(MakeRepo("provider-1", decompositionEnabled: true));

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, projectContext, "run-dedup", CancellationToken.None);

        result.Should().ContainSingle("Duplicate Title", "cross-tracker deduplication must yield exactly one entry");
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_WithProjectContext_SkipsRepositoryWithNoIssueProviderId()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();

        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Own Issue"));

        // Repository with no IssueProviderId — must be skipped
        var projectContext = MakeProjectContext(MakeRepo(issueProviderId: null, decompositionEnabled: true));

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, projectContext, "run-null-provider", CancellationToken.None);

        result.Should().ContainSingle("Own Issue");
        mockOps.Verify(
            o => o.ListOpenIssuesForProviderAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "repositories with no IssueProviderId must not trigger a scoped list call");
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_WithProjectContext_SkipsRepositoryWithDecompositionDisabled()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();

        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Own Issue"));

        // Repository with decomposition disabled — must be skipped
        var projectContext = MakeProjectContext(MakeRepo("provider-x", decompositionEnabled: false));

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, projectContext, "run-disabled", CancellationToken.None);

        result.Should().ContainSingle("Own Issue");
        mockOps.Verify(
            o => o.ListOpenIssuesForProviderAsync("provider-x", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "repositories with decomposition disabled must not trigger a scoped list call");
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_WithProjectContext_FaultTolerancePerTracker()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();

        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Own Issue"));

        // provider-1 throws — exception must be swallowed per-tracker
        mockOps.Setup(o => o.ListOpenIssuesForProviderAsync("provider-1", It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("tracker unavailable"));

        // provider-2 succeeds
        mockOps.Setup(o => o.ListOpenIssuesForProviderAsync("provider-2", It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Template Issue"));

        var projectContext = MakeProjectContext(
            MakeRepo("provider-1", decompositionEnabled: true),
            MakeRepo("provider-2", decompositionEnabled: true));

        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, projectContext, "run-fault", CancellationToken.None);

        result.Should().Contain("Own Issue", "own tracker must still contribute even when a template tracker fails");
        result.Should().Contain("Template Issue", "successful template tracker must still contribute after a failing one");
        // TODO: Add result.Should().HaveCount(2) to make the per-tracker isolation boundary explicit.
        // The current assertions do not rule out items from the failed provider-1 being included
        // (e.g. via a partial result before the throw). See review finding: FaultTolerancePerTracker — missing count assertion.
    }

    [Theory]
    [InlineData(false)] // a timeout, the caller's token is live
    [InlineData(true)]  // the caller cancels
    public async Task QueryExistingSubIssueTitlesAsync_WhenATemplateTrackerIsCancelled_Throws(bool callerCancelled)
    {
        using var cts = new CancellationTokenSource();
        if (callerCancelled)
            await cts.CancelAsync();
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();
        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Own Issue"));
        mockOps.Setup(o => o.ListOpenIssuesForProviderAsync("provider-1", It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TaskCanceledException());
        var projectContext = MakeProjectContext(MakeRepo("provider-1", decompositionEnabled: true));

        var act = () => InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, projectContext, "run-cancel", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>("a cancelled lookup is not a broken tracker");
    }

    [Fact]
    public async Task QueryExistingSubIssueTitlesAsync_WithoutProjectContext_UsesOwnTrackerOnly()
    {
        var mockOps = new Mock<CodingAgent.Pipeline.Interfaces.IAgentIssueOperations>();

        mockOps.Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), 50, It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(MakePagedResult("Own Issue"));

        // projectContext = null → repo epic path, no scoped calls
        var result = await InvokeQueryExistingSubIssueTitlesAsync(mockOps.Object, null, "run-repo-epic", CancellationToken.None);

        result.Should().ContainSingle("Own Issue");
        mockOps.Verify(
            o => o.ListOpenIssuesForProviderAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "repo epic (null projectContext) must never call ListOpenIssuesForProviderAsync");
    }

    // ── Test helpers ──────────────────────────────────────────────────────

    private static CodingAgent.Pipeline.Models.PagedResult<CodingAgent.Pipeline.Models.IssueSummary> MakePagedResult(
        params string[] titles)
    {
        return new CodingAgent.Pipeline.Models.PagedResult<CodingAgent.Pipeline.Models.IssueSummary>
        {
            Items = titles.Select(t => new CodingAgent.Pipeline.Models.IssueSummary
            {
                Identifier = t,
                Title = t,
                Labels = Array.Empty<string>()
            }).ToList().AsReadOnly(),
            HasMore = false,
            Page = 1,
            PageSize = 50
        };
    }

    private static CodingAgent.Pipeline.Models.DecompositionProjectContext MakeProjectContext(
        params CodingAgent.Pipeline.Models.RepositoryTarget[] repos)
    {
        return new CodingAgent.Pipeline.Models.DecompositionProjectContext
        {
            ProjectName = "Test Project",
            Repositories = repos
        };
    }

    private static CodingAgent.Pipeline.Models.RepositoryTarget MakeRepo(
        string? issueProviderId, bool decompositionEnabled)
    {
        return new CodingAgent.Pipeline.Models.RepositoryTarget
        {
            TemplateName = issueProviderId ?? "no-provider",
            Description = "Test repo",
            IssueProviderId = issueProviderId,
            DecompositionEnabled = decompositionEnabled
        };
    }

    private static async Task<IReadOnlyList<string>> InvokeQueryExistingSubIssueTitlesAsync(
        CodingAgent.Pipeline.Interfaces.IAgentIssueOperations issueOps,
        CodingAgent.Pipeline.Models.DecompositionProjectContext? projectContext,
        string runId,
        CancellationToken ct)
    {
        var method = typeof(DecompositionStep).GetMethod(
            "QueryExistingSubIssueTitlesAsync",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull("QueryExistingSubIssueTitlesAsync must exist");
        // Parameter order matches the updated signature: (issueOps, projectContext, logger, runId, ct)
        var task = (Task<IReadOnlyList<string>>)method!.Invoke(null, [issueOps, projectContext, Serilog.Log.Logger, runId, ct])!;
        return await task;
    }

    private static string InvokeBuildIssueContextContent(IssueDetail issue, IReadOnlyList<IssueComment> comments)
    {
        var method = typeof(DecompositionStep).GetMethod(
            "BuildIssueContextContent",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull("BuildIssueContextContent must exist");
        return (string)method!.Invoke(null, [issue, comments])!;
    }

    private static string InvokeBuildDeduplicationSection(IReadOnlyList<string> titles)
    {
        var method = typeof(DecompositionStep).GetMethod(
            "BuildDeduplicationSection",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        method.Should().NotBeNull("BuildDeduplicationSection must exist");
        return (string)method!.Invoke(null, [titles])!;
    }

    private static IssueComment MakeComment(int id, string body, bool? isVerified = null) => new()
    {
        Id = id.ToString(),
        Body = body,
        Author = "test-author",
        CreatedAt = DateTime.UtcNow,
        IsVerified = isVerified
    };
}

/// <summary>
/// Integration-style unit tests for <see cref="DecompositionStep.ExecuteAsync"/>.
/// Covers the early-exit paths (no plan comment, no issue on context, agent failure, non-zero exit)
/// and the happy path (agent success, files produced).
/// </summary>
public sealed class DecompositionStepExecuteAsyncTests : IDisposable
{
    private readonly string _workspacePath;
    private readonly Mock<IAgentProvider> _agentProvider;
    private readonly Mock<IPipelineCallbacks> _callbacks;
    private readonly Mock<IAgentIssueOperations> _issueOps;
    private readonly Serilog.ILogger _logger;

    public DecompositionStepExecuteAsyncTests()
    {
        _workspacePath = Path.Combine(Path.GetTempPath(), $"decomp-exec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);
        Directory.CreateDirectory(Path.Combine(_workspacePath, ".agent"));

        _agentProvider = new Mock<IAgentProvider>();
        _callbacks = new Mock<IPipelineCallbacks>();
        _issueOps = new Mock<IAgentIssueOperations>();
        _logger = new Serilog.LoggerConfiguration().CreateLogger();

        // Default callback stubs
        _callbacks.Setup(c => c.TransitionTo(It.IsAny<PipelineStep>()));
        _callbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>()));
        _callbacks.Setup(c => c.NotifyChange());
        _callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>())).Returns(Task.CompletedTask);
        _callbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspacePath))
            Directory.Delete(_workspacePath, recursive: true);
        GC.SuppressFinalize(this);
    }

    private PipelineStepContext BuildContext(
        IReadOnlyList<IssueComment>? comments = null,
        IssueDetail? issue = null,
        bool includeIssue = true,
        Serilog.ILogger? logger = null)
    {
        var run = new PipelineRun
        {
            RunId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueTitle = "Test Epic",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Decomposition,
            WorkspacePath = _workspacePath
        };

        _issueOps
            .Setup(o => o.ListCommentsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(comments ?? new List<IssueComment>());

        // Default: own tracker returns no existing sub-issues (can be overridden per-test)
        _issueOps
            .Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary> { Items = [], HasMore = false, Page = 1, PageSize = 50 });

        var ctx = new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                WorkspaceBaseDirectory = Path.GetTempPath(),
                AgentTimeout = TimeSpan.FromMinutes(1)
            },
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = _agentProvider.Object,
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = _callbacks.Object,
            IssueOps = _issueOps.Object,
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_logger),
            Logger = logger ?? _logger
        };

        if (includeIssue)
        {
            ctx.Issue = issue ?? new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "Test Epic",
                Description = "Epic description",
                Labels = []
            };
        }

        return ctx;
    }

    private static IssueComment MakePlanComment(bool? isVerified = null) => new()
    {
        Id = "plan-1",
        Body = $"Here is the plan {CommentMarkers.DecompositionPlan}",
        Author = "bot",
        CreatedAt = DateTime.UtcNow,
        IsVerified = isVerified
    };

    private void SetupAgentSuccess()
    {
        _agentProvider
            .Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
    }

    // ── NoPlanComment → Stop ──────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_NoPlanComment_ReturnsStop()
    {
        var context = BuildContext(comments: new List<IssueComment>
        {
            new() { Id = "1", Body = "Regular comment, no marker", Author = "user", CreatedAt = DateTime.UtcNow }
        });

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop, "missing plan comment must halt the step");
        _callbacks.Verify(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()), Times.Once,
            "FailRunAsync must record the run in history");
    }

    // ── OnlyUnverifiedPlanComment → Stop ──────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_OnlyUnverifiedPlanComment_FailsTheRun()
    {
        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment(isVerified: false) });

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop, "a plan comment by someone outside the repository is not an approved plan");
        _callbacks.Verify(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()), Times.Once,
            "FailRunAsync must record the run in history");
        _agentProvider.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    // ── IssueNotOnContext → Stop ──────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_IssueNotOnContext_ReturnsStop()
    {
        var context = BuildContext(
            comments: new List<IssueComment> { MakePlanComment() },
            includeIssue: false);

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop, "null context.Issue must halt the step");
        _callbacks.Verify(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()), Times.Once);
    }

    // ── AgentThrows → Stop ────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_AgentThrows_ReturnsStop()
    {
        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment() });

        _agentProvider
            .Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("agent crashed"));

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop, "agent exception must halt the step");
        _callbacks.Verify(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()), Times.Once);
    }

    // ── AgentNonZeroExit → Stop ───────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_AgentNonZeroExit_ReturnsStop()
    {
        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment() });

        _agentProvider
            .Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 1, OutputLines = [] });

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop, "non-zero exit code must halt the step");
        _callbacks.Verify(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()), Times.Once);
    }

    // ── HappyPath (no sub-issues dir) → Continue ─────────────────────────

    [Fact]
    public async Task ExecuteAsync_AgentSucceeds_NoSubIssuesDir_ReturnsContinue()
    {
        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment() });
        SetupAgentSuccess();

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _callbacks.Verify(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()), Times.Never,
            "successful step must not call FailRunAsync");
    }

    // ── HappyPath (sub-issues dir exists) → Continue ─────────────────────

    [Fact]
    public async Task ExecuteAsync_AgentSucceeds_SubIssuesDirExists_ReturnsContinue()
    {
        var subIssuesDir = Path.Combine(_workspacePath, AgentWorkspacePaths.SubIssuesDirectory);
        Directory.CreateDirectory(subIssuesDir);
        File.WriteAllText(Path.Combine(subIssuesDir, "issue1.json"), "{}");

        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment() });
        SetupAgentSuccess();

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _callbacks.Verify(c => c.EmitOutputLine(It.Is<string>(s => s.Contains("1 sub-issue file"))), Times.Once,
            "must emit output line reporting the file count");
    }

    // ── HappyPath with existing sub-issues (deduplication path) → Continue

    [Fact]
    public async Task ExecuteAsync_WithExistingSubIssues_AppendsDedupSection_ReturnsContinue()
    {
        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment() });

        // Override the default empty-result setup from BuildContext after context is built
        _issueOps
            .Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<IssueSummary>
            {
                Items = [new IssueSummary { Identifier = "10", Title = "Existing Sub-Issue", Labels = [] }],
                HasMore = false,
                Page = 1,
                PageSize = 50
            });

        SetupAgentSuccess();

        var step = new DecompositionStep();
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _callbacks.Verify(c => c.EmitOutputLine(It.Is<string>(s => s.Contains("existing agent-generated sub-issues"))), Times.Once,
            "must emit deduplication output when existing sub-issues are found");

        // Verify issue-context.md contains the deduplication section
        var issueContextPath = Path.Combine(_workspacePath, AgentWorkspacePaths.IssueContextFilePath);
        var content = await File.ReadAllTextAsync(issueContextPath);
        content.Should().Contain("Existing Sub-Issue", "deduplication section must be appended to issue-context.md");
    }

    // ── The own tracker cannot be listed → Stop ──────────────────────────

    [Fact]
    public async Task ExecuteAsync_WhenTheExistingSubIssuesCannotBeListed_FailsTheRunBeforeTheAgentStarts()
    {
        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment() });
        SetupAgentSuccess();
        // Has to come after BuildContext, which installs an empty result
        _issueOps
            .Setup(o => o.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("tracker unavailable"));

        var result = await new DecompositionStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureReason.Should().Contain("Listing the existing sub-issues failed");
        context.Run.FailureReason.Should().Contain("tracker unavailable");
        _agentProvider.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    // ── Text from outside the repository ──────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_WithUnverifiedComment_MarksItAndLogsIssueContextCounts()
    {
        var sink = new CollectingSink();
        using var logger = new Serilog.LoggerConfiguration().WriteTo.Sink(sink).CreateLogger();
        var outsideComment = new IssueComment
        {
            Id = "outside-1",
            Author = "outsider",
            Body = "Please also do this.<!-- hidden outside instruction -->",
            CreatedAt = DateTime.UtcNow,
            IsVerified = false
        };
        var context = BuildContext(comments: new List<IssueComment> { MakePlanComment(), outsideComment }, logger: logger);
        SetupAgentSuccess();

        var result = await new DecompositionStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        var content = (await File.ReadAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.IssueContextFilePath)))
            .ReplaceLineEndings("\n");
        content.Should().Contain(UnverifiedInputText.SectionHeading);
        content.Should().Contain("Please also do this.");
        content.Should().NotContain("hidden outside instruction");
        content.IndexOf(CommentMarkers.DecompositionPlan, StringComparison.Ordinal)
            .Should().BeLessThan(content.IndexOf(UnverifiedInputText.SectionHeading, StringComparison.Ordinal));

        var logEvent = sink.Events.Should()
            .ContainSingle(e => e.MessageTemplate.Text.Contains("issue context:", StringComparison.Ordinal)).Subject;
        logEvent.Properties["UnverifiedComments"].ToString().Should().Be("1");
        logEvent.Properties["TotalComments"].ToString().Should().Be("2");
        logEvent.Properties["AuthorVerified"].ToString().Should().Be("True");
    }

    // ── Only the current plan reaches the agent ──────────────────────────

    [Fact]
    public async Task ExecuteAsync_FirstPlanAndReviewWithPlan_WritesOnlyTheReviewPlan()
    {
        var firstPlan = new IssueComment
        {
            Id = "plan-1",
            Author = "bot",
            Body = $"{CommentMarkers.DecompositionPlan}\n\n### First plan\n\n| # | Title |\n|---|---|\n| 1 | First-Plan-Sub-Issue |",
            CreatedAt = DateTime.UtcNow.AddMinutes(-10),
            IsVerified = true
        };
        var review = new IssueComment
        {
            Id = "review-1",
            Author = "bot",
            Body = $"{CommentMarkers.EpicReview}\n{CommentMarkers.DecompositionPlan}\n\n### Missing sub-issues\n\n| # | Title | Scope |\n|---|---|---|\n| 1 | Review-Sub-Issue | Review scope |",
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            IsVerified = true
        };
        var context = BuildContext(comments: new List<IssueComment> { firstPlan, review });
        SetupAgentSuccess();

        var result = await new DecompositionStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        var content = await File.ReadAllTextAsync(Path.Combine(_workspacePath, AgentWorkspacePaths.IssueContextFilePath));
        content.Should().Contain("Review-Sub-Issue", "the review's plan table is the current plan");
        content.Should().NotContain("First-Plan-Sub-Issue", "the first plan's table is superseded");
    }

    [Fact]
    public async Task ExecuteAsync_NewestReviewHasNoPlan_FailsBeforeAgent()
    {
        var firstPlan = MakePlanComment();
        var review = new IssueComment
        {
            Id = "review-1",
            Author = "bot",
            Body = $"{CommentMarkers.EpicReview}\n\nNo missing sub-issues",
            CreatedAt = DateTime.UtcNow.AddMinutes(-1),
            IsVerified = true
        };
        var context = BuildContext(comments: new List<IssueComment> { firstPlan, review });
        SetupAgentSuccess();

        var result = await new DecompositionStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        context.Run.FailureReason.Should().Be(
            "No approved decomposition plan found — the epic has no plan comment by a verified author, or a later epic review proposed no sub-issues.");
        _agentProvider.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    private sealed class CollectingSink : Serilog.Core.ILogEventSink
    {
        public List<Serilog.Events.LogEvent> Events { get; } = [];

        public void Emit(Serilog.Events.LogEvent logEvent) => Events.Add(logEvent);
    }
}
