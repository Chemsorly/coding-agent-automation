using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>
/// Unit tests for <see cref="PostDecompositionSummaryStep"/>.
/// Tests all-failed → error, partial → epic, zero attempted → error, and summary post failure handling.
/// Feature: 027-epic-decomposition-pipeline, Requirements: 10.3, 10.4, 10.6
/// </summary>
public class PostDecompositionSummaryStepTests
{
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IAgentIssueOperations> _issueOps = new();
    private readonly Serilog.ILogger _logger = new Serilog.LoggerConfiguration().CreateLogger();

    private PipelineStepContext BuildContext(PipelineRun run)
    {
        return new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = "/tmp" },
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

    private PipelineRun CreateRun(IReadOnlyList<SubIssueCreationResult> results) => new()
    {
        RunId = Guid.NewGuid().ToString(),
        IssueIdentifier = "50",
        IssueTitle = "Test Epic",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow,
        RunType = PipelineRunType.Decomposition,
        WorkspacePath = "/tmp/test",
        SubIssueResults = results
    };

    [Fact]
    public async Task ExecuteAsync_AllSucceeded_SwapsLabelToEpic()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = true, Identifier = "102", Url = "https://github.com/test/102" }
        };

        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.EpicInProgress, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_AllFailed_SwapsLabelToError()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = false, FailureReason = "API error" },
            new() { Title = "Issue 2", Success = false, FailureReason = "Timeout" }
        };

        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.Error, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_ZeroAttempted_SwapsLabelToError()
    {
        var results = new List<SubIssueCreationResult>();

        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.Error, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_PartialSuccess_SwapsLabelToEpic()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = false, FailureReason = "API error" },
            new() { Title = "Issue 3", Success = true, Identifier = "103", Url = "https://github.com/test/103" }
        };

        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.EpicInProgress, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_SummaryPostFails_ProceedsWithLabelSwap()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" }
        };

        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Network error"));
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Should still succeed (non-fatal) and swap label
        result.Should().Be(StepResult.Continue);
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.EpicInProgress, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_PostsSummaryWithMarker()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" }
        };

        string? capturedBody = null;
        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => capturedBody = body)
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody.Should().Contain(CommentMarkers.DecompositionSummary);
    }

    [Fact]
    public void FormatSummaryComment_ZeroAttempted_ShowsWarning()
    {
        var results = new List<SubIssueCreationResult>();

        var summary = PostDecompositionSummaryStep.FormatSummaryComment(results, 0, 0, 0);

        summary.Should().Contain("No sub-issues were attempted");
        summary.Should().Contain(CommentMarkers.DecompositionSummary);
    }

    [Fact]
    public void FormatSummaryComment_MixedResults_ShowsTable()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = false, FailureReason = "Timeout" }
        };

        var summary = PostDecompositionSummaryStep.FormatSummaryComment(results, 2, 1, 1);

        summary.Should().Contain("Created:** 1/2");
        summary.Should().Contain("Failed:** 1/2");
        summary.Should().Contain("✅ Created");
        summary.Should().Contain("❌ Failed");
        summary.Should().Contain("Timeout");
    }

    // ── SkippedByCap rendering ────────────────────────────────────────────

    [Fact]
    public void FormatSummaryComment_SkippedByCap_ShowsNotCreatedCapStatus()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = true, Identifier = "102", Url = "https://github.com/test/102" },
            new() { Title = "Issue 3", Success = false, SkippedByCap = true, FailureReason = "Not created: exceeds the configured cap of 2 sub-issues" },
            new() { Title = "Issue 4", Success = false, SkippedByCap = true, FailureReason = "Not created: exceeds the configured cap of 2 sub-issues" }
        };

        var summary = PostDecompositionSummaryStep.FormatSummaryComment(results, attempted: 2, succeeded: 2, failed: 0, skippedByCap: 2);

        // The "Not created (cap)" status must appear
        summary.Should().Contain("⏭️ Not created (cap)");
        // The created count line
        summary.Should().Contain("Created:** 2/2");
        // A line about the cap
        summary.Should().Contain("Not created (cap):");
        summary.Should().Contain("2 sub-issue(s) exceeded");
    }

    [Fact]
    public void FormatSummaryComment_SkippedByCap_DoesNotCountAsFailures()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = false, SkippedByCap = true, FailureReason = "Not created: exceeds the configured cap of 1 sub-issues" }
        };

        var summary = PostDecompositionSummaryStep.FormatSummaryComment(results, attempted: 1, succeeded: 1, failed: 0, skippedByCap: 1);

        // No "Failed" line should appear since skipped-by-cap entries are not failures
        summary.Should().NotContain("**Failed:**");
        summary.Should().Contain("✅ Created");
        summary.Should().Contain("⏭️ Not created (cap)");
    }

    [Fact]
    public async Task ExecuteAsync_WithSkippedByCap_OutcomeLabelIsEpic_NotError()
    {
        // One created, two skipped by cap → outcome should be Epic (not Error)
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = false, SkippedByCap = true, FailureReason = "Not created: exceeds the configured cap of 1 sub-issues" },
            new() { Title = "Issue 3", Success = false, SkippedByCap = true, FailureReason = "Not created: exceeds the configured cap of 1 sub-issues" }
        };

        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        // Label should be Epic, not Error — skipped-by-cap does not trigger error
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.EpicInProgress, It.IsAny<CancellationToken>()), Times.Once);
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.Error, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_AllSkippedByCap_ZeroAttempted_SwapsLabelToError()
    {
        // All proposals were skipped (cap = 0 effectively) → no successes → Error
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = false, SkippedByCap = true, FailureReason = "Not created: exceeds the configured cap of 0 sub-issues" }
        };

        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        var result = await step.ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);
        // Zero actual creations → Error label
        _issueOps.Verify(x => x.SwapLabelAsync("50", AgentLabels.Error, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_SummaryBodyContainsSkippedByCap_WhenPresent()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = false, SkippedByCap = true, FailureReason = "Not created: exceeds the configured cap of 1 sub-issues" }
        };

        string? capturedBody = null;
        _issueOps.Setup(x => x.PostCommentAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => capturedBody = body)
            .ReturnsAsync((string?)null);
        _issueOps.Setup(x => x.SwapLabelAsync("50", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var run = CreateRun(results);
        var context = BuildContext(run);
        var step = new PostDecompositionSummaryStep();

        await step.ExecuteAsync(context, CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody.Should().Contain("⏭️ Not created (cap)");
        capturedBody.Should().Contain("Issue 2");
    }

    [Fact]
    public void Summary_SaysThatAReviewFollows_OnlyWhenSomethingWasCreated()
    {
        var created = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" }
        };
        var failed = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = false, FailureReason = "API error" }
        };
        var mixed = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" },
            new() { Title = "Issue 2", Success = false, FailureReason = "API error" }
        };

        var withCreation = PostDecompositionSummaryStep.FormatSummaryComment(created, 1, 1, 0);
        var partialCreation = PostDecompositionSummaryStep.FormatSummaryComment(mixed, 2, 1, 1);
        var withoutCreation = PostDecompositionSummaryStep.FormatSummaryComment(failed, 1, 0, 1);
        var zeroAttempted = PostDecompositionSummaryStep.FormatSummaryComment([], 0, 0, 0);
        const string sentence = "_When every sub-issue is closed, the epic is reviewed against its goals. To skip that, close the epic or replace `agent:state:epic` with `agent:state:done`._";

        withCreation.Should().Contain(sentence);
        partialCreation.Should().Contain(sentence);
        withoutCreation.Should().NotContain(sentence);
        zeroAttempted.Should().NotContain(sentence);
    }

    // ── Cell escaping ─────────────────────────────────────────────────────

    [Fact]
    public void FormatSummaryComment_TitleWithNewline_FlattenedInTableCell()
    {
        // EscapeMarkdownPipe (old code) did NOT flatten newlines — this test locks in
        // the correct behaviour after migration to MarkdownTableHelper.SanitizeTableCell.
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "First line\nSecond line", Success = true,
                    Identifier = "101", Url = "https://github.com/test/101" }
        };

        var summary = PostDecompositionSummaryStep.FormatSummaryComment(results, 1, 1, 0);

        // The newline must be replaced with a space so the markdown table cell stays on one line.
        summary.Should().NotContain("First line\nSecond line");
        summary.Should().Contain("First line Second line");
    }

    [Fact]
    public void FormatSummaryComment_WithFooter_EndsWithFooter()
    {
        var results = new List<SubIssueCreationResult>
        {
            new() { Title = "Issue 1", Success = true, Identifier = "101", Url = "https://github.com/test/101" }
        };
        const string footer = "---\n*Model: m · Cost so far: $1.00 · Automated decomposition via pipeline*";

        var summary = PostDecompositionSummaryStep.FormatSummaryComment(results, 1, 1, 0, footer: footer);

        summary.TrimEnd().Should().EndWith(footer);
    }

    [Fact]
    public void FormatSummaryComment_NoneAttempted_WithFooter_EndsWithFooter()
    {
        var results = new List<SubIssueCreationResult>();
        const string footer = "---\n*Model: m · Cost so far: $1.00 · Automated decomposition via pipeline*";

        var summary = PostDecompositionSummaryStep.FormatSummaryComment(results, 0, 0, 0, footer: footer);

        summary.TrimEnd().Should().EndWith(footer);
    }
}
