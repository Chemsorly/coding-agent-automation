using AwesomeAssertions;
using CodingAgent.Pipeline.CodeReview;
using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using CodingAgent.Pipeline.UnitTests.Services;
using Moq;
using Serilog.Events;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Unit tests for <see cref="PostReviewFindingsStep"/>.
/// Tests no-reviewer-match, existing review detection/update, and API failure handling.
/// Feature: 025-pr-review-pipeline, Requirements: Req 5, 7
/// </summary>
public class PostReviewFindingsStepTests : IDisposable
{
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IRepositoryProvider> _repoProvider = new();
    private readonly CaptureSink _sink = new();
    private readonly Serilog.ILogger _logger;
    private readonly List<CancellationTokenSource> _tokenSources = new();

    public PostReviewFindingsStepTests() =>
        _logger = new Serilog.LoggerConfiguration().WriteTo.Sink(_sink).CreateLogger();

    private PipelineStepContext BuildContext(PipelineRun run)
    {
        var cts = new CancellationTokenSource();
        _tokenSources.Add(cts);
        return new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = "/tmp" },
            RepoProvider = _repoProvider.Object,
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = cts,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = _callbacks.Object,
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_logger),
            Logger = _logger
        };
    }

    [Fact]
    public async Task ExecuteAsync_NoReviewerMatch_PostsNoApplicableReviewersComment()
    {
        // Fallback path: CodeReviewSkipReason is null → static NoReviewerMessage is used
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = Array.Empty<string>() // No reviewers matched, no skip reason set
        };

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(42, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // Fallback: CodeReviewSkipReason is null → falls back to static NoReviewerMessage
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42,
            It.Is<string>(body => body.Contains("No applicable reviewers found")),
            PullRequestReviewType.Comment,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_NoReviewerRan_PostsTheRecordedSkipReason()
    {
        const string reason = "The reviewer configurations that match this repository's labels define no review agents. Review skipped.";
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = Array.Empty<string>(),
            CodeReviewSkipReason = reason,
        };
        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(42, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        await new PostReviewFindingsStep().ExecuteAsync(BuildContext(run), CancellationToken.None);

        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42,
            // The marker lets the next run find and collapse this comment.
            It.Is<string>(body => body.StartsWith(CommentMarkers.PrReview, StringComparison.Ordinal) && body.Contains(reason) && !body.Contains("No applicable reviewers found")),
            PullRequestReviewType.Comment,
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ExistingReview_UpdatesInsteadOfPostingNew()
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "55",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "SecurityBot" }
        };
        run.SetCodeReviewCounts(1, 0, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "Found SQL injection";

        // Simulate existing review comment found on first call, then null (collapsed)
        var callCount = 0;
        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(55, CommentMarkers.PrReview, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => Interlocked.Increment(ref callCount) == 1 ? 12345L : null);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // Should collapse existing comment, then post new with RequestChanges (criticals present)
        _repoProvider.Verify(r => r.UpdateReviewCommentAsync(
            55, 12345L, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            55, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_NoExistingReview_PostsNewReview()
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "60",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "StyleBot" }
        };
        run.SetCodeReviewCounts(0, 2, 0);
        run.CodeReviewAgentFindings["StyleBot"] = "Naming convention issues";

        // No existing review found
        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(60, CommentMarkers.PrReview, It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        // Should post new review with RequestChanges (warnings present)
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            60, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), Times.Once);
        _repoProvider.Verify(r => r.UpdateReviewCommentAsync(
            It.IsAny<int>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ApiFailure_FailsRunAndStops()
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "70",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "Agent1" }
        };
        run.SetCodeReviewCounts(0, 0, 1);
        run.CodeReviewAgentFindings["Agent1"] = "Minor suggestion";

        // Simulate API failure
        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(70, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API rate limit exceeded"));

        _callbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>())).Returns(Task.CompletedTask);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
        run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        run.FailureReason.Should().StartWith("The review could not be posted to PR #70");
        run.FinalLabel.Should().Be(AgentLabels.Error);
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_TransitionsToPostingFindings()
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "80",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = Array.Empty<string>()
        };

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(80, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        _callbacks.Verify(c => c.TransitionTo(PipelineStep.PostingFindings), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_WithFindings_PostsFormattedBody()
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "90",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "SecurityBot", "StyleBot" }
        };
        run.SetCodeReviewCounts(2, 1, 0);
        run.CodeReviewAgentFindings["SecurityBot"] = "SQL injection found";
        run.CodeReviewAgentFindings["StyleBot"] = "Naming issues";

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(90, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        string? postedBody = null;
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            90, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()))
            .Callback<int, string, PullRequestReviewType, CancellationToken>((_, body, _, _) => postedBody = body)
            .Returns(Task.CompletedTask);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        postedBody.Should().NotBeNull();
        postedBody.Should().Contain(CommentMarkers.PrReview);
        postedBody.Should().Contain("Automated Code Review");
        postedBody.Should().Contain("[CRITICAL]");
    }

    [Fact]
    public async Task ExecuteAsync_SuggestionOnlyFindings_PostsCommentReview()
    {
        // DetermineReviewType: CriticalCount=0, WarningCount=0, SuggestionCount>0 → Comment (not RequestChanges)
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "100",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "LintBot" }
        };
        run.SetCodeReviewCounts(0, 0, 3); // suggestion-only
        run.CodeReviewAgentFindings["LintBot"] = "Minor style suggestions";

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(100, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        PullRequestReviewType? capturedType = null;
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            100, It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, PullRequestReviewType, CancellationToken>((_, _, type, _) => capturedType = type)
            .Returns(Task.CompletedTask);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        capturedType.Should().Be(PullRequestReviewType.Comment,
            "suggestion-only findings should use Comment, not RequestChanges");
    }

    [Fact]
    public async Task ExecuteAsync_NoFindings_PostsCommentReview()
    {
        // Zero criticals, warnings, and suggestions → Comment (not RequestChanges, not Approve)
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "101",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "CleanBot" }
        };
        run.SetCodeReviewCounts(0, 0, 0);
        run.CodeReviewAgentFindings["CleanBot"] = "All good";

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(101, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        PullRequestReviewType? capturedType = null;
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            101, It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, PullRequestReviewType, CancellationToken>((_, _, type, _) => capturedType = type)
            .Returns(Task.CompletedTask);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        capturedType.Should().Be(PullRequestReviewType.Comment,
            "zero findings should use Comment to avoid accidentally satisfying branch protection rules");
    }

    [Fact]
    public async Task ExecuteAsync_OwnPrError_DowngradesToCommentReview()
    {
        // SubmitWithOwnPrFallbackAsync: when RequestChanges throws "request changes on your own pull request",
        // it retries with Comment type.
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "102",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "CritBot" }
        };
        run.SetCodeReviewCounts(1, 0, 0); // critical → DetermineReviewType returns RequestChanges
        run.CodeReviewAgentFindings["CritBot"] = "Critical SQL injection";

        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(102, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((long?)null);

        var capturedTypes = new List<PullRequestReviewType>();
        _repoProvider.Setup(r => r.SubmitPullRequestReviewAsync(
            102, It.IsAny<string>(), It.IsAny<PullRequestReviewType>(), It.IsAny<CancellationToken>()))
            .Callback<int, string, PullRequestReviewType, CancellationToken>((_, _, type, _) => capturedTypes.Add(type))
            .Returns<int, string, PullRequestReviewType, CancellationToken>((_, _, type, _) =>
                type == PullRequestReviewType.RequestChanges
                    ? Task.FromException(new HttpRequestException("Can not request changes on your own pull request"))
                    : Task.CompletedTask);

        var context = BuildContext(run);
        var step = new PostReviewFindingsStep();

        // Should NOT throw — ownPR fallback is non-fatal
        await step.ExecuteAsync(context, CancellationToken.None);

        capturedTypes.Should().HaveCount(2, "first attempt RequestChanges, second attempt Comment");
        capturedTypes[0].Should().Be(PullRequestReviewType.RequestChanges);
        capturedTypes[1].Should().Be(PullRequestReviewType.Comment,
            "own-PR restriction should cause downgrade from RequestChanges to Comment");
    }

    // ─── Collapsing old reviews ───────────────────────────────────────────────

    private const string SupersededBody =
        "<!-- agent:pr-review-superseded -->\n<details>\n<summary>⏳ Superseded by newer review (click to expand)</summary>\n\n" +
        "_This review has been superseded by a newer run below._\n\n</details>";

    private static PipelineRun BuildReviewRunWithWarning()
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            CodeReviewAgentsRun = new[] { "StyleBot" }
        };
        run.SetCodeReviewCounts(0, 1, 0);
        run.CodeReviewAgentFindings["StyleBot"] = "[WARNING] Naming issues";
        return run;
    }

    private void VerifyNewReviewPosted(Times times) =>
        _repoProvider.Verify(r => r.SubmitPullRequestReviewAsync(
            42, It.IsAny<string>(), PullRequestReviewType.RequestChanges, It.IsAny<CancellationToken>()), times);

    [Theory]
    [InlineData(20)]
    [InlineData(21)]
    public async Task ExecuteAsync_ManyOldReviews_CollapsesAtMostTwentyAndPostsTheNewOne(int oldReviews)
    {
        // A review stays findable until it is collapsed, as on a real provider.
        var open = Enumerable.Range(101, oldReviews).Select(i => (long)i).ToList();
        var updates = new List<(long Id, string Body)>();
        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(42, CommentMarkers.PrReview, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => open.Count > 0 ? open[0] : null);
        _repoProvider.Setup(r => r.UpdateReviewCommentAsync(
                42, It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<int, long, string, CancellationToken>((_, id, body, _) =>
            {
                open.Remove(id);
                updates.Add((id, body));
            })
            .Returns(Task.CompletedTask);

        await new PostReviewFindingsStep().ExecuteAsync(BuildContext(BuildReviewRunWithWarning()), CancellationToken.None);

        updates.Select(u => u.Id).Should().Equal(Enumerable.Range(101, 20).Select(i => (long)i));
        updates.Should().OnlyContain(u => u.Body == SupersededBody);
        open.Should().Equal(Enumerable.Range(121, oldReviews - 20).Select(i => (long)i));
        _repoProvider.Verify(r => r.FindExistingReviewCommentAsync(
            42, CommentMarkers.PrReview, It.IsAny<CancellationToken>()), Times.Exactly(21));
        VerifyNewReviewPosted(Times.Once());

        // With exactly 20 the warning is logged too, although none remain, so only the case with a leftover asserts it.
        if (oldReviews > 20)
        {
            _sink.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning
                && e.MessageTemplate.Text.Contains("Reached max collapse iterations", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(true)]  // looking for the old review fails
    [InlineData(false)] // updating it fails
    public async Task ExecuteAsync_CollapsingFails_StillPostsTheNewReview(bool lookupFails)
    {
        var failure = new HttpRequestException("502 Bad Gateway");
        var lookup = _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(
            42, CommentMarkers.PrReview, It.IsAny<CancellationToken>()));
        if (lookupFails)
            lookup.ThrowsAsync(failure);
        else
            lookup.ReturnsAsync(101L);
        _repoProvider.Setup(r => r.UpdateReviewCommentAsync(
                42, It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);
        var run = BuildReviewRunWithWarning();

        var result = await new PostReviewFindingsStep().ExecuteAsync(BuildContext(run), CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        run.FailureReason.Should().BeNull();
        _repoProvider.Verify(r => r.UpdateReviewCommentAsync(
            42, 101L, It.IsAny<string>(), It.IsAny<CancellationToken>()), lookupFails ? Times.Never() : Times.Once());
        VerifyNewReviewPosted(Times.Once());
        _sink.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning && e.Exception == failure);
    }

    [Fact]
    public async Task ExecuteAsync_CancelledWhileCollapsing_LeavesTheStepWithoutPostingAReview()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _repoProvider.Setup(r => r.FindExistingReviewCommentAsync(42, CommentMarkers.PrReview, cts.Token))
            .ThrowsAsync(new OperationCanceledException(cts.Token));
        var context = BuildContext(BuildReviewRunWithWarning());

        var act = () => new PostReviewFindingsStep().ExecuteAsync(context, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        VerifyNewReviewPosted(Times.Never());
    }

    public void Dispose()
    {
        foreach (var cts in _tokenSources)
            cts.Dispose();
        (_logger as IDisposable)?.Dispose();
        GC.SuppressFinalize(this);
    }
}
