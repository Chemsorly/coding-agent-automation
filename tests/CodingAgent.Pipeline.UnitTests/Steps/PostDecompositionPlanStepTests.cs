using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Unit tests for <see cref="PostDecompositionPlanStep"/>.
/// Tests update vs post logic, failure handling, and marker identification.
/// Feature: 027-epic-decomposition-pipeline, Requirements: 3.8, 14.3
/// </summary>
public class PostDecompositionPlanStepTests : IDisposable
{
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IAgentIssueOperations> _issueOps = new();
    private readonly Serilog.ILogger _logger = new Serilog.LoggerConfiguration().CreateLogger();
    private readonly string _workspacePath;

    public PostDecompositionPlanStepTests()
    {
        _workspacePath = Path.Combine(Path.GetTempPath(), $"post-plan-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);
    }

    public void Dispose()
    {
        if (Directory.Exists(_workspacePath))
            Directory.Delete(_workspacePath, recursive: true);
        GC.SuppressFinalize(this);
    }

    private PipelineStepContext BuildContext(PipelineRun run)
        => BuildContext(run, maxSubIssues: 10);

    private PipelineStepContext BuildContext(PipelineRun run, int maxSubIssues)
    {
        return new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = "/tmp", MaxDecompositionSubIssues = maxSubIssues },
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = Mock.Of<IAgentProvider>(),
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
            Logger = _logger
        };
    }

    private PipelineRun CreateRun() => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "42",
        IssueTitle = "Test Epic",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow,
        RunType = PipelineRunType.DecompositionAnalysis,
        WorkspacePath = _workspacePath
    };

    private static IssueComment MakePlanComment(string id, int hoursAgo, bool? isVerified) => new()
    {
        Id = id,
        Body = $"{CommentMarkers.DecompositionPlan}\n\nPlan",
        Author = "someone",
        CreatedAt = DateTime.UtcNow.AddHours(-hoursAgo),
        IsVerified = isVerified
    };

    /// <summary>Runs the step with a valid plan file and the given comments on the epic.</summary>
    private async Task<StepResult> ExecuteWithCommentsAsync(params IssueComment[] comments)
    {
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(comments.ToList());
        _issueOps.Setup(x => x.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        return await new PostDecompositionPlanStep().ExecuteAsync(BuildContext(CreateRun()), CancellationToken.None);
    }

    private void WritePlanFile(string content)
    {
        var planPath = Path.Combine(_workspacePath, AgentWorkspacePaths.DecompositionPlanFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        File.WriteAllText(planPath, content);
    }

    [Fact]
    public async Task ExecuteAsync_PlanFileNotFound_ReturnsStop()
    {
        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
    }

    [Fact]
    public async Task ExecuteAsync_PlanFileTooShort_ReturnsStop()
    {
        WritePlanFile("Short");

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
    }

    [Fact]
    public async Task ExecuteAsync_NoExistingComment_PostsNewComment()
    {
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.PostCommentAsync("42",
            It.Is<string>(body => body.Contains(CommentMarkers.DecompositionPlan)),
            It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(x => x.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_ExistingPlanComment_UpdatesInsteadOfPosting()
    {
        // TODO: No test covers the case where existingComment.Id is non-numeric (e.g. "comment-99" —
        // the exact value used in this test before the long migration, visible in the diff context).
        // long.Parse in PostDecompositionPlanStep.cs:64 would throw FormatException inside TryCriticalAsync,
        // aborting the pipeline step rather than falling back to PostCommentAsync. A test asserting the
        // observable behavior (StepResult.Stop, or a FormatException-derived abort) would lock in this
        // behavior and prevent a silent-failure regression. See review finding on
        // PostDecompositionPlanStepTests.cs:131.
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        var existingComment = new IssueComment
        {
            Id = "99",
            Body = $"{CommentMarkers.DecompositionPlan}\n\nOld plan content",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-1)
        };

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment> { existingComment });
        _issueOps.Setup(x => x.UpdateCommentAsync("42", 99L, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.UpdateCommentAsync("42", 99L,
            It.Is<string>(body => body.Contains(CommentMarkers.DecompositionPlan)),
            It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(x => x.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_MultiplePlanComments_UsesMostRecent()
    {
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        var olderComment = new IssueComment
        {
            Id = "1",
            Body = $"{CommentMarkers.DecompositionPlan}\n\nOlder plan",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-2)
        };
        var newerComment = new IssueComment
        {
            Id = "5",
            Body = $"{CommentMarkers.DecompositionPlan}\n\nNewer plan",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-1)
        };

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment> { olderComment, newerComment });
        _issueOps.Setup(x => x.UpdateCommentAsync("42", 5L, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.UpdateCommentAsync("42", 5L, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_OnlyUnverifiedPlanComment_PostsNewComment()
    {
        var result = await ExecuteWithCommentsAsync(MakePlanComment("7", hoursAgo: 1, isVerified: false));

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.PostCommentAsync("42",
            It.Is<string>(body => body.Contains(CommentMarkers.DecompositionPlan)),
            It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(x => x.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NewestPlanCommentUnverified_UpdatesTheVerifiedOne()
    {
        var result = await ExecuteWithCommentsAsync(
            MakePlanComment("3", hoursAgo: 2, isVerified: true),
            MakePlanComment("9", hoursAgo: 1, isVerified: false));

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.UpdateCommentAsync("42", 3L, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(x => x.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(x => x.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_PostingFails_ReturnsStop()
    {
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API error"));

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Stop);
    }

    [Fact]
    public async Task ExecuteAsync_Success_SwapsLabelToEpicReview()
    {
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()), Times.Once);
        context.Run.FinalLabel.Should().Be(AgentLabels.Review);
    }

    [Fact]
    public async Task ExecuteAsync_SwapLabelThrows_ReturnsStepResultContinueAndSetsFinalLabel()
    {
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("transient API error"));

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        context.Run.FinalLabel.Should().Be(AgentLabels.Review);
    }

    [Fact]
    public async Task ExecuteAsync_SwapLabelThrowsOperationCanceledException_Propagates()
    {
        WritePlanFile("This is a valid decomposition plan with enough content to pass validation.");

        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var run = CreateRun();
        var context = BuildContext(run);
        var step = new PostDecompositionPlanStep();

        await Assert.ThrowsAsync<OperationCanceledException>(
            () => step.ExecuteAsync(context, CancellationToken.None));

        // TODO: also assert context.Run.FinalLabel == AgentLabels.Review here — FinalLabel is set before
        // the SwapLabelAsync call so it should be set even on the OCE path. Without this assertion, a regression
        // that moves FinalLabel assignment to after the call would go undetected on this path.
    }

    [Fact]
    public void FormatPlanComment_MarkerIsFirstLine()
    {
        var comment = PostDecompositionPlanStep.FormatPlanComment("Test plan content here");

        comment.Should().StartWith(CommentMarkers.DecompositionPlan);
    }

    [Fact]
    public void FormatPlanComment_ContainsApprovalInstructions()
    {
        var comment = PostDecompositionPlanStep.FormatPlanComment("Test plan content here");

        comment.Should().Contain("agent:epic-approved");
        comment.Should().Contain("agent:state:review");
    }

    [Fact]
    public void FindMostRecentPlanComment_NoComments_ReturnsNull()
    {
        var result = PostDecompositionPlanStep.FindMostRecentPlanComment(new List<IssueComment>());

        result.Should().BeNull();
    }

    [Fact]
    public void FindMostRecentPlanComment_NoMatchingComments_ReturnsNull()
    {
        var comments = new List<IssueComment>
        {
            new() { Id = "1", Body = "Regular comment", Author = "user", CreatedAt = DateTime.UtcNow }
        };

        var result = PostDecompositionPlanStep.FindMostRecentPlanComment(comments);

        result.Should().BeNull();
    }

    [Fact]
    public void FindMostRecentPlanComment_MultipleMatches_ReturnsMostRecent()
    {
        var comments = new List<IssueComment>
        {
            new() { Id = "1", Body = $"{CommentMarkers.DecompositionPlan}\nOld", Author = "bot", CreatedAt = DateTime.UtcNow.AddHours(-2) },
            new() { Id = "2", Body = "Regular comment", Author = "user", CreatedAt = DateTime.UtcNow.AddHours(-1) },
            new() { Id = "3", Body = $"{CommentMarkers.DecompositionPlan}\nNew", Author = "bot", CreatedAt = DateTime.UtcNow }
        };

        var result = PostDecompositionPlanStep.FindMostRecentPlanComment(comments);

        result.Should().NotBeNull();
        result!.Id.Should().Be("3");
    }

    private static IssueComment MakeReviewComment(string id, int hoursAgo, bool withPlanMarker) => new()
    {
        Id = id,
        Author = "bot",
        Body = withPlanMarker
            ? $"{CommentMarkers.EpicReview}\n{CommentMarkers.DecompositionPlan}\n\n### Missing sub-issues\n\n| # | Title |\n|---|---|\n| 1 | Missing |"
            : $"{CommentMarkers.EpicReview}\n\nNo missing sub-issues",
        CreatedAt = DateTime.UtcNow.AddHours(-hoursAgo),
        IsVerified = true
    };

    private async Task AssertOlderPlanAndNewerReviewPostsNewPlanAsync(IssueComment review)
    {
        var olderPlan = MakePlanComment("5", hoursAgo: 2, isVerified: true);

        var result = await ExecuteWithCommentsAsync(olderPlan, review);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.PostCommentAsync("42",
            It.Is<string>(body => body.Contains(CommentMarkers.DecompositionPlan)),
            It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(x => x.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "neither the review nor the superseded plan may be overwritten");
    }

    [Fact]
    public async Task ExecuteAsync_NewestPlanIsAnEpicReview_PostsANewComment_AndLeavesTheReview()
    {
        await AssertOlderPlanAndNewerReviewPostsNewPlanAsync(MakeReviewComment("9", hoursAgo: 1, withPlanMarker: true));
    }

    [Fact]
    public async Task ExecuteAsync_NewestReviewHasNoPlan_PostsANewComment_AndLeavesTheOlderPlan()
    {
        await AssertOlderPlanAndNewerReviewPostsNewPlanAsync(MakeReviewComment("9", hoursAgo: 1, withPlanMarker: false));
    }

    // ── Cap warning in plan comment ──────────────────────────────────────

    private static string BuildPlanWithSubIssueTable(int rowCount)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("## Strategy");
        sb.AppendLine();
        sb.AppendLine("Split the epic into sub-issues.");
        sb.AppendLine();
        sb.AppendLine("| # | Title | Scope | Files | Dependencies | Verification |");
        sb.AppendLine("|---|-------|-------|-------|--------------|--------------|");
        for (var i = 1; i <= rowCount; i++)
        {
            sb.AppendLine($"| {i} | Sub-issue {i} | Scope {i} | 3 | None | Test passes |");
        }
        return sb.ToString();
    }

    [Fact]
    public void FormatPlanComment_PlanExceedsCap_PrependsCriticalWarning()
    {
        var plan = BuildPlanWithSubIssueTable(rowCount: 15);

        var comment = PostDecompositionPlanStep.FormatPlanComment(plan, maxSubIssues: 10);

        comment.Should().StartWith(CommentMarkers.DecompositionPlan);
        comment.Should().Contain("Cap warning");
        comment.Should().Contain("15");
        comment.Should().Contain("10");
        comment.Should().Contain("Only the first **10**");
    }

    [Fact]
    public void FormatPlanComment_PlanAtCap_NoWarning()
    {
        var plan = BuildPlanWithSubIssueTable(rowCount: 10);

        var comment = PostDecompositionPlanStep.FormatPlanComment(plan, maxSubIssues: 10);

        comment.Should().StartWith(CommentMarkers.DecompositionPlan);
        comment.Should().NotContain("Cap warning");
    }

    [Fact]
    public void FormatPlanComment_PlanBelowCap_NoWarning()
    {
        var plan = BuildPlanWithSubIssueTable(rowCount: 5);

        var comment = PostDecompositionPlanStep.FormatPlanComment(plan, maxSubIssues: 10);

        comment.Should().StartWith(CommentMarkers.DecompositionPlan);
        comment.Should().NotContain("Cap warning");
    }

    [Fact]
    public void FormatPlanComment_NoParsableTable_NoWarning()
    {
        // Plan with no markdown table at all — fail-open
        var plan = "This is a plan without any markdown table.\n\nJust some text.";

        var comment = PostDecompositionPlanStep.FormatPlanComment(plan, maxSubIssues: 5);

        comment.Should().StartWith(CommentMarkers.DecompositionPlan);
        comment.Should().NotContain("Cap warning");
        comment.Should().Contain("## 🧩 Decomposition Plan");
    }

    [Fact]
    public void FormatPlanComment_TableMissingTitleColumn_NoWarning()
    {
        // Table with '#' but no 'Title' column — not the sub-issue table
        var plan = "| # | Scope | Files |\n|---|-------|-------|\n| 1 | Foo | 3 |";

        var comment = PostDecompositionPlanStep.FormatPlanComment(plan, maxSubIssues: 5);

        comment.Should().NotContain("Cap warning");
    }

    // ── TryCountSubIssuesInPlan ──────────────────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(15)]
    public void TryCountSubIssuesInPlan_ValidTable_ReturnsCorrectCount(int rows)
    {
        var plan = BuildPlanWithSubIssueTable(rows);

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().Be(rows);
    }

    [Fact]
    public void TryCountSubIssuesInPlan_NoTable_ReturnsNull()
    {
        var plan = "# Plan\n\nNo table here, just text.";

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().BeNull();
    }

    [Fact]
    public void TryCountSubIssuesInPlan_TableMissingHashColumn_ReturnsNull()
    {
        // Table with 'Title' but no '#' column
        var plan = "| Title | Scope |\n|-------|-------|\n| Sub-issue 1 | Scope |";

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().BeNull();
    }

    [Fact]
    public void TryCountSubIssuesInPlan_TableMissingTitleColumn_ReturnsNull()
    {
        var plan = "| # | Scope |\n|---|-------|\n| 1 | Scope |";

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().BeNull();
    }

    [Fact]
    public void TryCountSubIssuesInPlan_EmptyPlan_ReturnsNull()
    {
        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan("");

        count.Should().BeNull();
    }

    [Fact]
    public void TryCountSubIssuesInPlan_TableWithZeroDataRows_ReturnsZero()
    {
        // Valid header + separator but no data rows
        var plan = "| # | Title | Scope |\n|---|-------|-------|\n";

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().Be(0);
        // TODO: There is no integration-level ExecuteAsync test for the off-by-one boundary
        // (count == cap, i.e. count exactly equals maxSubIssues). FormatPlanComment_PlanAtCap_NoWarning
        // covers this for the pure formatting helper, but a change from > to >= in the step's call site
        // would not be caught by any ExecuteAsync-level test. Consider adding:
        //   ExecuteAsync_PlanExactlyAtCap_CommentHasNoCapWarning (rowCount == cap)
    }

    [Fact]
    public void TryCountSubIssuesInPlan_BlankLineInsideTheTable_CountsTheRowsBelowItToo()
    {
        var plan = "| # | Title |\n|---|-------|\n| 1 | First |\n\n| 2 | Second |\n| 3 | Third |\n\nMore text.";

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().Be(3);
    }

    [Fact]
    public void TryCountSubIssuesInPlan_AnotherTableBelowABlankLine_IsNotCounted()
    {
        var plan = "| # | Title |\n|---|-------|\n| 1 | First |\n| 2 | Second |\n\n| Title | Depends on |\n|-------|------------|\n| Second | First |";

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().Be(2);
    }

    [Theory]
    [InlineData("Note: a | b |")]  // ends like a row but does not start like one
    [InlineData("| unterminated")] // starts like a row but does not end like one
    public void TryCountSubIssuesInPlan_ALineThatIsNotARowBelowABlankLine_EndsTheTable(string line)
    {
        var plan = "| # | Title |\n|---|-------|\n| 1 | First |\n\n" + line + "\n\n| 2 | Later |";

        var count = PostDecompositionPlanStep.TryCountSubIssuesInPlan(plan);

        count.Should().Be(1, "a row below the end of the table does not count");
    }

    [Fact]
    public async Task ExecuteAsync_PlanExceedsCap_CommentIncludesCapWarning()
    {
        var plan = BuildPlanWithSubIssueTable(rowCount: 15);
        WritePlanFile(plan);

        string? capturedBody = null;
        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => capturedBody = body)
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        var context = BuildContext(run, maxSubIssues: 10);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        capturedBody.Should().NotBeNull();
        capturedBody.Should().Contain("Cap warning");
        capturedBody.Should().Contain("15");
        capturedBody.Should().Contain("10");
    }

    [Fact]
    public async Task ExecuteAsync_PlanWithinCap_CommentHasNoCapWarning()
    {
        var plan = BuildPlanWithSubIssueTable(rowCount: 5);
        WritePlanFile(plan);

        string? capturedBody = null;
        _issueOps.Setup(x => x.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<IssueComment>());
        _issueOps.Setup(x => x.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => capturedBody = body)
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("42", AgentLabels.Review, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun();
        var context = BuildContext(run, maxSubIssues: 10);
        var step = new PostDecompositionPlanStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        capturedBody.Should().NotContain("Cap warning");
    }

    // TODO [WARNING] tests/CodingAgent.Pipeline.UnitTests/Steps/PostDecompositionPlanStepTests.cs:602 — The new footer tests call FormatPlanComment/FormatSummaryComment/TriageCommentRenderer.Render/BuildNotReadyComment/BuildWontDoComment directly with a literal footer string, so the step-level wiring is never exercised. Reverting the footer argument at PostDecompositionPlanStep.cs:52, PostDecompositionSummaryStep.cs:43, ReportTriageResultStep.cs:65, AgentPhaseExecutor.Analysis.cs:473/500 or HubIssueOperations.cs:59 (or passing the wrong suffix/cost label there) still passes every test. Assert the captured posted body contains the footer in the existing ExecuteAsync tests for each post.
    [Fact]
    public void FormatPlanComment_WithFooter_EndsWithFooter()
    {
        const string footer = "---\n*Model: m · Cost so far: $1.00 · Automated decomposition via pipeline*";

        var comment = PostDecompositionPlanStep.FormatPlanComment("Test plan content here", maxSubIssues: 10, footer: footer);

        comment.TrimEnd().Should().EndWith(footer);
    }
}
