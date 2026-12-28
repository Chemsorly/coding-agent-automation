using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.UnitTests.Helpers;
using Moq;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Isolated unit tests for <see cref="AgentPhaseExecutor.ExecuteAnalysisPhaseAsync"/>.
/// Tests warm-up, prompt dispatch, retry logic, confidence gate assessment, and the existing-analysis skip path.
/// </summary>
public class AgentPhaseExecutorAnalysisTests : IDisposable
{
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly PipelineConfiguration _config;
    private readonly AgentPhaseExecutor _executor;
    private readonly string _workspacePath;

    public AgentPhaseExecutorAnalysisTests()
    {
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _workspacePath = Path.Combine(Path.GetTempPath(), $"test-analysis-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_workspacePath);

        _run = new PipelineRun
        {
            RunId = "test-run-analysis",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = _workspacePath
        };

        _config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1),
            MaxAnalysisRetries = 1,
            AnalysisReviewEnabled = false
        };

        _executor = new AgentPhaseExecutor(_mockLogger.Object);

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        _mockAgent.Setup(a => a.EnsureSessionAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockIssueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockIssueOps.Setup(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);
    }

    public void Dispose()
    {
        try { Directory.Delete(_workspacePath, recursive: true); } catch { }
        GC.SuppressFinalize(this);
    }

    [Fact]
    public async Task Analysis_WarmUpCalled_BeforeExecution()
    {
        SetupAgentWithValidAnalysis("ready");

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        _mockAgent.Verify(a => a.EnsureSessionAsync(_workspacePath, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Analysis_ReadyAssessment_ReturnsTrue()
    {
        SetupAgentWithValidAnalysis("ready");

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task Analysis_NotReadyAssessment_ReturnsFalseAndSwapsLabel()
    {
        SetupAgentWithValidAnalysis("not_ready", blockingIssues: new[] { "Missing API spec" });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.NeedsRefinement, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Analysis_WontDoAssessment_ReturnsFalseAndSwapsLabel()
    {
        SetupAgentWithValidAnalysis("wont_do");

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.WontDo, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Analysis_ReadyWithBlockingIssues_TriggersNotReadyPath()
    {
        // Even if recommendation is "ready", non-empty BlockingIssues forces not_ready
        SetupAgentWithValidAnalysis("ready", blockingIssues: new[] { "Depends on #123" });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.NeedsRefinement, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task HandleNotReadyGate_EndsRunWithCompletedStep()
    {
        SetupAgentWithValidAnalysis("not_ready", blockingIssues: new[] { "Missing API spec" });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Completed), Times.Once);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Never);
        _run.FinalLabel.Should().Be(AgentLabels.NeedsRefinement);
    }

    [Theory]
    [InlineData("ready")]
    [InlineData("wont_do")]
    public async Task HandleNotReadyGate_BlockingIssues_StopsForRefinementAndRecordsNotReady(string recommendation)
    {
        // Blocking issues force the not-ready path whatever the recommendation.
        SetupAgentWithValidAnalysis(recommendation, blockingIssues: new[] { "Depends on #123" });
        // The run holds the verdict from the start of the gate path, not only after a later correction.
        AnalysisGateResult? verdictWhenPosting = null;
        _mockCallbacks.Setup(c => c.TransitionTo(PipelineStep.PostingAnalysis))
            .Callback(() => verdictWhenPosting = _run.AnalysisRecommendation);

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        verdictWhenPosting.Should().Be(AnalysisGateResult.NotReady);
        _run.AnalysisRecommendation.Should().Be(AnalysisGateResult.NotReady);
        _run.FinalLabel.Should().Be(AgentLabels.NeedsRefinement);
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.NeedsRefinement, It.IsAny<CancellationToken>()), Times.Once);
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.WontDo, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Analysis_ExplicitNullConcernsAndBlockingIssues_ProceedsWithEmptyLists()
    {
        // An explicit JSON null overrides the property initializers of AnalysisAssessment.
        SetupAgentWritingAssessment("""{"recommendation":"ready","concerns":null,"blockingIssues":null}""");

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue();
        _run.AnalysisRecommendation.Should().Be(AnalysisGateResult.Ready);
        _run.AnalysisConcerns.Should().NotBeNull().And.BeEmpty();
        _run.AnalysisBlockingIssues.Should().NotBeNull().And.BeEmpty();
    }

    [Fact]
    public async Task Analysis_FileNotFound_RetriesThenFails()
    {
        // Agent executes but produces no output files — triggers retry
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("Analysis failed");
    }

    [Fact]
    public async Task Analysis_FileTooShort_RetriesThenFails()
    {
        // Agent writes a file that's too short
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath), "short");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("Analysis failed");
    }

    [Fact]
    public async Task Analysis_NonZeroExitWithValidFiles_Succeeds()
    {
        // Non-zero exit code does NOT trigger retry if files are valid
        SetupAgentWithValidAnalysis("ready", exitCode: 1);

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task Analysis_NullRecommendation_RetriesThenFails()
    {
        // Agent writes assessment file with explicit null recommendation — treated as incomplete
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string('x', PipelineConstants.MinAnalysisLength + 100));
                // Write assessment with explicit null recommendation value
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
                    """{"recommendation": null, "reason": "some analysis", "concerns": []}""");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("Analysis failed");
        _run.FailureReason.Should().Contain("recommendation");
    }

    [Fact]
    public async Task Analysis_EmptyRecommendation_RetriesThenFails()
    {
        // Agent writes assessment with empty string recommendation — treated as incomplete
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string('x', PipelineConstants.MinAnalysisLength + 100));
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
                    """{"recommendation": "", "reason": "forgot to fill this in"}""");
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("Analysis failed");
        _run.FailureReason.Should().Contain("recommendation");
    }

    [Fact]
    public async Task Analysis_RetryExhausted_SwapsErrorLabel()
    {
        // Agent executes but produces no output files on any attempt — exhausts all retries.
        // With MaxAnalysisRetries = 1 (set in the test constructor), ExecuteAsync is called
        // twice (attempt 0 and attempt 1). The mock returns the same result for both calls.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("Analysis failed");
        // TODO [WARNING]: Missing Times.Exactly(2) verification on ExecuteAsync. MaxAnalysisRetries=1 means the loop
        // runs for attempt 0 and attempt 1 (two calls). Without asserting the call count, a premature exit on attempt 0
        // that still reaches RunFailure.FailAsync (e.g. via a different early-exit code path) would pass all assertions below
        // without actually exhausting both retries. Add:
        //   _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Exactly(2));
        // Retry exhaustion means the agent could not produce the analysis; the gate never ran, so
        // this is an agent error, not a verdict on the issue.
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.Error, It.IsAny<CancellationToken>()), Times.Once);
        // Note: The Times.Never assertion below is a weak guard — it only proves AgentLabels.NeedsRefinement
        // was not called, but would pass even if the production code used a third label constant.
        // The meaningful safety net is the Times.Once check on Error above. If stronger
        // exclusivity is needed, enumerate all other AgentLabels constants and assert Times.Never
        // for each, or capture the actual label argument and assert strict equality.
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.NeedsRefinement, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Analysis_RetryExhausted_SetsFinalLabelError()
    {
        // Same exhaustion setup as Analysis_RetryExhausted_SwapsErrorLabel: the agent exits 0
        // and writes no files on either attempt.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FinalLabel.Should().Be(AgentLabels.Error);
        _run.AnalysisRecommendation.Should().BeNull("the gate never ran, so there is no recommendation to record");
    }

    [Fact]
    public async Task Analysis_RecordsHowManyCommentsAreFromUnverifiedAuthors()
    {
        SetupAgentWithValidAnalysis("ready");
        var comments = new[]
        {
            new IssueComment { Id = "1", Body = "from a maintainer", Author = "maintainer", CreatedAt = DateTime.UtcNow, IsVerified = true },
            new IssueComment { Id = "2", Body = "from an older API", Author = "someone", CreatedAt = DateTime.UtcNow },
            new IssueComment { Id = "3", Body = "from outside", Author = "outsider", CreatedAt = DateTime.UtcNow, IsVerified = false }
        };

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, false, CancellationToken.None);

        _mockLogger.Verify(l => l.Information(
            It.Is<string>(template => template.Contains("issue context:")), "test-run-analysis", 1, 3, true), Times.Once);
    }

    [Fact]
    public async Task Analysis_ExistingAnalysisComment_SkipsAgentExecution()
    {
        var comments = new[]
        {
            new IssueComment { Id = "1", Body = $"{CommentMarkers.AnalysisHeader}\nExisting analysis content that is long enough to satisfy checks", Author = "bot", CreatedAt = DateTime.UtcNow }
        };

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, false, CancellationToken.None);

        // EnsureSessionAsync called (warm-up) but ExecuteAsync never called
        _mockAgent.Verify(a => a.EnsureSessionAsync(_workspacePath, It.IsAny<CancellationToken>()), Times.Once);
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _run.AnalysisSkipped.Should().BeTrue();
    }

    [Fact]
    public async Task ExistingAnalysis_WritesAnalysisFile()
    {
        const string analysisBody = "This is the existing analysis content.";
        var commentBody = $"{CommentMarkers.AnalysisHeader}\n{analysisBody}";
        var comments = new[]
        {
            new IssueComment { Id = "1", Body = commentBody, Author = "bot", CreatedAt = DateTime.UtcNow }
        };

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, false, CancellationToken.None);

        result.Should().BeTrue();
        var analysisFilePath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath);
        File.Exists(analysisFilePath).Should().BeTrue();
        var written = await File.ReadAllTextAsync(analysisFilePath);
        written.Should().Be(commentBody);
    }

    [Fact]
    public async Task ExistingAnalysis_WriteFails_RunContinues()
    {
        // Block directory creation by placing a regular file at the .agent path
        File.WriteAllText(Path.Combine(_workspacePath, ".agent"), "blocker");

        var commentBody = $"{CommentMarkers.AnalysisHeader}\nExisting analysis that cannot be written.";
        var comments = new[]
        {
            new IssueComment { Id = "1", Body = commentBody, Author = "bot", CreatedAt = DateTime.UtcNow }
        };

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, false, CancellationToken.None);

        result.Should().BeTrue("run must continue even when the file write fails");
        _run.AnalysisSkipped.Should().BeTrue();
        _run.AnalysisContent.Should().Be(commentBody, "AnalysisContent must be set even when the file write fails");
        _mockAgent.Verify(a => a.EnsureSessionAsync(_workspacePath, It.IsAny<CancellationToken>()), Times.Once);
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task Analysis_ForceRefresh_ExistingComment_UpdatesInsteadOfPosting()
    {
        // Existing analysis comment present + force-refresh → should update, not post new
        // TODO: No test covers the case where existingComment.Id is non-numeric (e.g. "c1").
        // long.Parse in AgentPhaseExecutor.Analysis.cs:505 would throw FormatException, propagating
        // uncaught through the catch block (which only handles non-OperationCanceledException) and
        // aborting the analysis phase. A test with a non-numeric Id should assert the observable
        // behavior (exception propagates or fallback fires). See review finding on
        // AgentPhaseExecutorAnalysisTests.cs:276.
        var comments = new[]
        {
            new IssueComment { Id = "42", Body = $"{CommentMarkers.AnalysisHeader}\nOld analysis content", Author = "bot", CreatedAt = DateTime.UtcNow.AddHours(-1) }
        };

        SetupAgentWithValidAnalysis("ready");
        _mockIssueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, forceRefreshFromDispatch: true, CancellationToken.None);

        result.Should().BeTrue();
        _mockIssueOps.Verify(o => o.UpdateCommentAsync(
            "42", 42L,
            It.Is<string>(body => body.Contains("<!-- agent:analysis-body-hash:")),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockIssueOps.Verify(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Pipeline markers count only on verified comments ─────────────────────

    [Fact]
    public async Task Analysis_VerifiedAnalysisComment_SkipsAgentExecution()
    {
        var comments = new[] { MakeAnalysisComment(isVerified: true) };

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, false, CancellationToken.None);

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _run.AnalysisSkipped.Should().BeTrue();
    }

    [Fact]
    public async Task Analysis_UnverifiedAnalysisComment_RunsAgentAnalysis()
    {
        var comment = MakeAnalysisComment(isVerified: false);
        SetupAgentWithValidAnalysis("ready");

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), new[] { comment }, false, CancellationToken.None);

        result.Should().BeTrue();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Once);
        _run.AnalysisSkipped.Should().BeFalse();
        _run.AnalysisContent.Should().NotBe(comment.Body, "the text of a comment by someone outside the repository is not an existing analysis");
        _mockIssueOps.Verify(o => o.PostCommentAsync("42", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockIssueOps.Verify(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Analysis_UnverifiedGateRejectionNewerThanAnalysis_KeepsExistingAnalysis()
    {
        await ExecuteWithNewerGateCommentAsync(CommentMarkers.GateRejection, gateVerified: false);

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _run.AnalysisSkipped.Should().BeTrue();
    }

    [Fact]
    public async Task Analysis_VerifiedGateRejectionNewerThanAnalysis_RunsAgentAnalysis()
    {
        await ExecuteWithNewerGateCommentAsync(CommentMarkers.GateRejection, gateVerified: true);

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Once);
        _run.AnalysisSkipped.Should().BeFalse();
    }

    [Fact]
    public async Task Analysis_UnverifiedGateWontDoNewerThanAnalysis_KeepsExistingAnalysis()
    {
        await ExecuteWithNewerGateCommentAsync(CommentMarkers.GateWontDo, gateVerified: false);

        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
        _run.AnalysisSkipped.Should().BeTrue();
    }

    [Fact]
    public async Task Analysis_ForceRefresh_UnverifiedHeaderComment_PostsNewComment()
    {
        await ExecuteForceRefreshWithHeaderCommentAsync(isVerified: false);

        _mockIssueOps.Verify(o => o.PostCommentAsync(
            "42",
            It.Is<string>(body => body.Contains("<!-- agent:analysis-body-hash:")),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockIssueOps.Verify(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Analysis_ForceRefresh_VerifiedHeaderComment_Updates()
    {
        await ExecuteForceRefreshWithHeaderCommentAsync(isVerified: true);

        _mockIssueOps.Verify(o => o.UpdateCommentAsync("42", 42L, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
        _mockIssueOps.Verify(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Analysis_NoExistingComment_PostsNewComment()
    {
        // No existing analysis comment → should post new, not update
        SetupAgentWithValidAnalysis("ready");

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue();
        _mockIssueOps.Verify(o => o.PostCommentAsync(
            "42",
            It.Is<string>(body => body.Contains("<!-- agent:analysis-body-hash:")),
            It.IsAny<CancellationToken>()), Times.Once);
        _mockIssueOps.Verify(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Analysis_NoExistingComment_PostedBodyContainsFooter()
    {
        SetupAgentWithValidAnalysis("ready");

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue();
        var expectedFooter = AgentPostFooter.Format(
            _run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedAnalysisSuffix);
        _mockIssueOps.Verify(o => o.PostCommentAsync(
            "42",
            It.Is<string>(body => body.Contains(expectedFooter)
                && body.Contains("<!-- agent:analysis-body-hash:")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Analysis_Cancellation_ThrowsOperationCancelledException()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _mockAgent.Setup(a => a.EnsureSessionAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, cts.Token));

        ex.Should().NotBeNull();
    }

    // --- Rework context wiring tests ---

    [Fact]
    public async Task Analysis_WithLinkedPullRequest_PromptContainsReworkContext()
    {
        _run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 99,
            BranchName = "feature/rework-branch",
            IsDraft = false,
            Url = "https://github.com/test/repo/pull/99"
        };

        string? capturedPrompt = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedPrompt = req.Prompt;
                WriteValidAnalysisFiles();
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        capturedPrompt.Should().NotBeNull();
        capturedPrompt.Should().Contain("## Rework Context");
        capturedPrompt.Should().Contain("99");
        capturedPrompt.Should().Contain("feature/rework-branch");
    }

    [Fact]
    public async Task Analysis_WithLinkedPullRequestAndForceResolvedFiles_PromptListsConflictFiles()
    {
        _run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 100,
            BranchName = "feature/conflict-branch",
            IsDraft = false,
            Url = "https://github.com/test/repo/pull/100"
        };
        _run.MergeConflictFiles = new[] { "src/Foo.cs", "src/Bar.cs" };
        _run.MergeForceResolved = true;

        string? capturedPrompt = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedPrompt = req.Prompt;
                WriteValidAnalysisFiles();
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        capturedPrompt.Should().Contain("src/Foo.cs");
        capturedPrompt.Should().Contain("src/Bar.cs");
        capturedPrompt.Should().Contain("force-resolved");
    }

    [Fact]
    public async Task Analysis_WithLinkedPullRequest_NoForceResolved_PromptExcludesConflictList()
    {
        _run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 101,
            BranchName = "feature/clean-branch",
            IsDraft = false,
            Url = "https://github.com/test/repo/pull/101"
        };
        _run.MergeConflictFiles = new[] { "src/Foo.cs" }; // conflicted but NOT force-resolved
        _run.MergeForceResolved = false;

        string? capturedPrompt = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedPrompt = req.Prompt;
                WriteValidAnalysisFiles();
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        capturedPrompt.Should().NotContain("force-resolved");
        capturedPrompt.Should().Contain("## Rework Context"); // rework section still present
    }

    [Fact]
    public async Task Analysis_WithLinkedPullRequestAndReviewComments_PromptReferencesConversationFile()
    {
        _run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 102,
            BranchName = "feature/reviewed-branch",
            IsDraft = false,
            Url = "https://github.com/test/repo/pull/102",
            ReviewComments = new[]
            {
                new PullRequestReviewComment
                {
                    Id = "c1",
                    Author = "reviewer",
                    Body = "Please fix the null check here.",
                    CreatedAt = DateTime.UtcNow
                }
            }
        };

        string? capturedPrompt = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedPrompt = req.Prompt;
                WriteValidAnalysisFiles();
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        capturedPrompt.Should().Contain("pr-conversation-context.md");
    }

    [Fact]
    public async Task Analysis_LargeConversationFileWithoutVerifiedComments_HasNoHumanFeedbackPreamble()
    {
        _run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 103,
            BranchName = "feature/outside-comment",
            IsDraft = false,
            Url = "https://github.com/test/repo/pull/103",
            ReviewComments = Array.Empty<PullRequestReviewComment>()
        };
        // The file is text that comment authors control: its size must not decide the preamble.
        Directory.CreateDirectory(Path.Combine(_workspacePath, ".agent"));
        File.WriteAllText(
            Path.Combine(_workspacePath, AgentWorkspacePaths.PrConversationContextFilePath), new string('x', 500));
        _run.HasVerifiedPrComments.Should().BeFalse();

        var capturedPrompt = await CaptureAnalysisPromptAsync();

        capturedPrompt.Should().Contain("## Rework Context");
        capturedPrompt.Should().NotContain("has human review feedback");
    }

    [Fact]
    public async Task Analysis_HasVerifiedPrComments_HasHumanFeedbackPreamble()
    {
        _run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 104,
            BranchName = "feature/verified-comment",
            IsDraft = false,
            Url = "https://github.com/test/repo/pull/104",
            ReviewComments = Array.Empty<PullRequestReviewComment>()
        };
        _run.HasVerifiedPrComments = true;

        var capturedPrompt = await CaptureAnalysisPromptAsync();

        capturedPrompt.Should().Contain("has human review feedback");
    }

    private async Task<string?> CaptureAnalysisPromptAsync(PipelineRun? run = null)
    {
        string? capturedPrompt = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedPrompt = req.Prompt;
                WriteValidAnalysisFiles();
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(run), Array.Empty<IssueComment>(), false, CancellationToken.None);

        return capturedPrompt;
    }

    private PipelineRun CreateRunWithLinkedIssues() => new()
    {
        RunId = _run.RunId,
        IssueIdentifier = _run.IssueIdentifier,
        IssueTitle = _run.IssueTitle,
        IssueProviderConfigId = _run.IssueProviderConfigId,
        RepoProviderConfigId = _run.RepoProviderConfigId,
        WorkspacePath = _workspacePath,
        LinkedIssueContexts =
        [
            new LinkedIssueContext
            {
                Identifier = "3",
                Title = "Parent issue",
                Description = "Parent body",
                IsAuthorVerified = true
            }
        ]
    };

    [Fact]
    public async Task Analysis_WithLinkedIssues_ContainsLinkedIssueHints()
    {
        var capturedPrompt = await CaptureAnalysisPromptAsync(CreateRunWithLinkedIssues());

        capturedPrompt.Should().Contain(PromptBuilder.LinkedIssueContextHint);
        capturedPrompt.Should().Contain(PromptBuilder.LinkedIssueReadinessHint);
    }

    [Fact]
    public async Task Analysis_ReworkWithLinkedIssues_HasNoLinkedIssueHint()
    {
        // Rework prompts get no linked-issue hint; the linked issues remain optional context for the run's own issue.
        var run = CreateRunWithLinkedIssues();
        run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 105,
            BranchName = "feature/rework-with-linked-issues",
            IsDraft = false,
            Url = "https://github.com/test/repo/pull/105",
            ReviewComments = Array.Empty<PullRequestReviewComment>()
        };

        var capturedPrompt = await CaptureAnalysisPromptAsync(run);

        capturedPrompt.Should().NotContain(PromptBuilder.LinkedIssueContextHint);
        capturedPrompt.Should().NotContain(PromptBuilder.LinkedIssueReadinessHint);
    }

    [Fact]
    public async Task Analysis_WithoutLinkedPullRequest_PromptExcludesReworkContext()
    {
        // Fresh run with no LinkedPullRequest — must NOT contain rework context (regression guard)
        string? capturedPrompt = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedPrompt = req.Prompt;
                WriteValidAnalysisFiles();
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        capturedPrompt.Should().NotContain("## Rework Context");
        capturedPrompt.Should().NotContain("rework run");
    }

    // --- Gate FailureCategory tests (issue #2956) ---

    /// <summary>
    /// Needs-refinement gate must set run.FailureCategory = GateRejected so the HTTP reporter
    /// persists GateRejected (not AgentError) via BuildCompletionPayload.FailureCategory.
    /// </summary>
    [Fact]
    public async Task HandleNotReadyGate_SetsRunFailureCategoryToGateRejected()
    {
        SetupAgentWithValidAnalysis("not_ready", blockingIssues: new[] { "Needs more detail" });

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        // TODO: [WARNING] This only asserts the in-memory run.FailureCategory value. The acceptance
        // criterion is "needs-refinement gate outcomes are persisted with the new gate FailureReason,
        // not AgentError". A bug in BuildCompletionPayload that ignores run.FailureCategory (e.g.,
        // using a different field) would not be caught here. For full coverage, add a test in
        // HttpPrimaryCompletionReporterTests that passes a payload with FailureCategory=GateRejected
        // and asserts FailureReason="GateRejected" is posted. See ReportCompletionAsync_GateRejected_
        // PayloadCategory_PersistsGateRejectedFailureReason (already added in issue #2956 follow-up).
        // (Review finding: TestQualityReviewer [WARNING] — issue #2956)
        _run.FailureCategory.Should().Be(FailureReason.GateRejected,
            "needs-refinement gate must categorise the run as GateRejected, not AgentError");
    }

    /// <summary>
    /// Won't-do gate must set run.FailureCategory = GateRejected. Won't-do uses
    /// PipelineStep.Completed (Succeeded status); HttpPrimaryCompletionReporter persists
    /// GateRejected via the payload.FailureCategory fallback (issue #2956).
    /// </summary>
    [Fact]
    public async Task HandleWontDoGate_SetsRunFailureCategoryToGateRejected()
    {
        SetupAgentWithValidAnalysis("wont_do");

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.GateRejected,
            "won't-do gate must categorise the run as GateRejected; HTTP reporter persists it via FailureCategory fallback");
    }

    /// <summary>
    /// A provider failure while posting the won't-do comment is non-fatal: the run still ends Completed
    /// with agent:state:wont-do and GateRejected, not Failed.
    /// </summary>
    [Fact]
    public async Task HandleWontDoGate_PostCommentThrows_EndsRunCompletedWithWontDoLabel()
    {
        SetupAgentWithValidAnalysis("wont_do");

        var wontDoPostAttempts = 0;
        _mockIssueOps
            .Setup(o => o.PostCommentAsync(
                "42",
                It.Is<string>(body => body.Contains(CommentMarkers.GateWontDo)),
                It.IsAny<CancellationToken>()))
            .Callback(() => wontDoPostAttempts++)
            .ThrowsAsync(new HttpRequestException("simulated provider failure"));

        // The mocked callbacks do not write run.CurrentStep; mirror the real lifecycle service so the
        // "run ends Completed" assertion observes what production would store.
        _mockCallbacks
            .Setup(c => c.TransitionTo(It.IsAny<PipelineStep>()))
            .Callback<PipelineStep>(step => _run.CurrentStep = step);

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FinalLabel.Should().Be(AgentLabels.WontDo);
        _run.FailureCategory.Should().Be(FailureReason.GateRejected);
        _run.CurrentStep.Should().Be(PipelineStep.Completed, "a gate verdict ends the run Completed, not Failed");
        _run.CompletedAtOffset.Should().NotBeNull("the run was marked completed before the label swap");
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Completed), Times.Once);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Never);
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.WontDo, It.IsAny<CancellationToken>()), Times.Once);
        // Counts only the GateWontDo-marked gate post; the analysis post uses the catch-all stub.
        wontDoPostAttempts.Should().Be(1, "the gate attempted the won't-do comment post, whose failure is swallowed");
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(t => t.Contains("failed to post won't-do comment")),
            _run.RunId), Times.Once);
    }

    [Fact]
    public async Task Analysis_EnableNativeImagePartsTrue_ImagePathsPassedToAgent()
    {
        // Arrange: non-null DownloadedImages + EnableNativeImageParts = true → ImagePaths must be forwarded.
        // We cannot use SetupAgentWithValidAnalysis() directly because it captures AgentRequest internally
        // and doesn't expose req. We set up the mock manually, writing the required analysis files in the
        // Callback while also capturing the request.
        var testImage = new DownloadedImage
        {
            LocalPath = "/tmp/img.png",
            LocalFilename = "img.png",
            Reference = new ImageReference
            {
                Url = "https://example.com/img.png",
                AltText = "test",
                SourceType = ImageSourceType.Body,
                SourceIndex = 0
            },
            FileSizeBytes = 1024,
            MimeType = "image/png"
        };

        AgentRequest? capturedRequest = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedRequest = req;
                // Write the analysis files the executor requires before it can continue
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string('x', PipelineConstants.MinAnalysisLength + 100));
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
                    JsonSerializer.Serialize(new { recommendation = "ready", reason = "test", concerns = Array.Empty<string>(), blockingIssues = Array.Empty<string>() }));
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var context = new AgentPhaseContext
        {
            Run = _run,
            Config = _config with { EnableNativeImageParts = true },
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } },
            DownloadedImages = new[] { testImage }
        };

        // Act
        await _executor.ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);

        // TODO: [WARNING] If ExecuteAnalysisPhaseAsync short-circuits before calling ExecuteAsync (e.g., a precondition
        // failure), capturedRequest remains null and the null-check below catches it, but the subsequent
        // capturedRequest!.ImagePaths access produces a less informative crash. Consider adding:
        //   _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.AtLeastOnce());
        // before the ImagePaths assertions to produce a clean failure message.
        // TODO: [WARNING] Missing boundary case: EnableNativeImageParts=true with DownloadedImages=null should yield
        // ImagePaths=null without throwing. Add a [Theory] row or separate test to cover this path.

        // Assert: flag true → images forwarded
        capturedRequest.Should().NotBeNull();
        capturedRequest!.ImagePaths.Should().NotBeNull();
        capturedRequest.ImagePaths.Should().Contain("/tmp/img.png");
    }

    [Fact]
    public async Task Analysis_EnableNativeImagePartsFalse_ImagePathsIsNull()
    {
        // Arrange: non-null DownloadedImages + EnableNativeImageParts = false → ImagePaths must be null
        var testImage = new DownloadedImage
        {
            LocalPath = "/tmp/img.png",
            LocalFilename = "img.png",
            Reference = new ImageReference
            {
                Url = "https://example.com/img.png",
                AltText = "test",
                SourceType = ImageSourceType.Body,
                SourceIndex = 0
            },
            FileSizeBytes = 1024,
            MimeType = "image/png"
        };

        AgentRequest? capturedRequest = null;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                capturedRequest = req;
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string('x', PipelineConstants.MinAnalysisLength + 100));
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
                    JsonSerializer.Serialize(new { recommendation = "ready", reason = "test", concerns = Array.Empty<string>(), blockingIssues = Array.Empty<string>() }));
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var context = new AgentPhaseContext
        {
            Run = _run,
            Config = _config with { EnableNativeImageParts = false },
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } },
            DownloadedImages = new[] { testImage }
        };

        // Act
        await _executor.ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);

        // TODO: [WARNING] Same structural concern as the "true" variant above: add a Verify(Times.AtLeastOnce())
        // before the ImagePaths assertions so a short-circuit produces a clean failure rather than a null-deref crash.

        // Assert: flag false → ImagePaths suppressed, but context.DownloadedImages untouched
        capturedRequest.Should().NotBeNull();
        capturedRequest!.ImagePaths.Should().BeNull();
        context.DownloadedImages.Should().NotBeNull("context.DownloadedImages must remain populated when EnableNativeImageParts = false");
        context.DownloadedImages!.Should().Contain(testImage);
    }

    [Fact]
    public async Task Analysis_ReviewHitByProviderRateLimit_IsRetriedAndItsCostIsCounted()
    {
        var usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 };
        var reviewFilePath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisReviewFilePath);
        var call = 0;
        _mockAgent.Setup(a => a.GetLatestSessionIdAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("generator-session");
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                switch (++call)
                {
                    case 1: // the analysis
                        WriteValidAnalysisFiles();
                        return new AgentResult { ExitCode = 0, OutputLines = [], Usage = usage, Cost = 1.00m };
                    case 2: // the review, rate-limited by the model provider
                        return new AgentResult { ExitCode = 1, OutputLines = [], ErrorCategory = AgentErrorCategory.ProviderRateLimit };
                    case 3: // the review, sent again
                        File.WriteAllText(reviewFilePath, "[CRITICAL] The plan misses the migration");
                        return new AgentResult { ExitCode = 0, OutputLines = [], Usage = usage, Cost = 0.25m };
                    default: // the refinement
                        WriteValidAnalysisFiles();
                        return new AgentResult { ExitCode = 0, OutputLines = [], Usage = usage, Cost = 0.10m };
                }
            });
        var context = BuildContext() with
        {
            Config = _config with { AnalysisReviewEnabled = true, TransientRetryDelay = TimeSpan.Zero }
        };

        var result = await _executor.ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue();
        call.Should().Be(4, "the rate-limited review is sent again, and its findings still trigger the refinement");
        _run.Metrics.PhaseBreakdown["analysis"].SessionCount.Should().Be(4,
            "the analysis, both attempts of the review and the refinement are monitored sessions of the analysis phase");
        _run.Metrics.PhaseBreakdown["analysis"].Tokens.Should().Be(450,
            "the analysis (150), the retried review (150) and the refinement (150) are all recorded under the analysis phase");
        _run.Metrics.PhaseBreakdown["analysis"].Cost.Should().Be(1.35m,
            "the analysis (1.00), the review (0.25) and the refinement (0.10) are all recorded under the analysis phase");
        _run.TotalCost.Should().Be(1.35m,
            because: "the run cost is the analysis (1.00) plus the review (0.25) and the refinement (0.10)");
    }

    [Fact]
    public async Task BuildReviewExecuteAgent_ReviewAndRefinement_RecordSessionsUnderTheirOwnPhases()
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
        var options = new AdversarialReviewAgentOptions(
            "review agent", "refinement agent", "factory_review", "factory_refinement");
        var executeAgent = AgentPhaseExecutor.BuildReviewExecuteAgent(
            _mockAgent.Object, _run, _config, _mockCallbacks.Object, null, _mockLogger.Object, options);
        var request = new AgentRequest { Prompt = "prompt", WorkspacePath = _workspacePath, Timeout = _config.AgentTimeout };

        var review = await executeAgent(request, AdversarialReviewCall.Review, CancellationToken.None);
        var refinement = await executeAgent(request, AdversarialReviewCall.Refinement, CancellationToken.None);

        review.ExitCode.Should().Be(0);
        refinement.ExitCode.Should().Be(0);
        _run.Metrics.PhaseBreakdown.Should().ContainKeys("factory_review", "factory_refinement");
        _run.Metrics.PhaseBreakdown["factory_review"].SessionCount.Should().Be(1,
            "the review call is monitored under its own phase key");
        _run.Metrics.PhaseBreakdown["factory_refinement"].SessionCount.Should().Be(1,
            "the refinement call is monitored under its own phase key");
    }

    [Fact]
    public async Task BuildReviewExecuteAgent_ReviewAndRefinement_ReportUnderTheirOwnLabels()
    {
        // A provider that stays busy makes the stall monitor log the phase description it was built with,
        // which is the only way the label reaches the outside once the delegate has been created.
        var events = new List<Serilog.Events.LogEvent>();
        using var logger = new Serilog.LoggerConfiguration().WriteTo.Sink(new ListSink(events)).CreateLogger();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = Array.Empty<string>(),
                ErrorCategory = AgentErrorCategory.ProviderRateLimit
            });
        var options = new AdversarialReviewAgentOptions(
            "Analysis review agent", "Analysis refinement agent", "analysis", "analysis");
        var executeAgent = AgentPhaseExecutor.BuildReviewExecuteAgent(
            _mockAgent.Object, _run, _config with { TransientRetryDelay = TimeSpan.Zero },
            _mockCallbacks.Object, null, logger, options);
        var request = new AgentRequest { Prompt = "prompt", WorkspacePath = _workspacePath, Timeout = _config.AgentTimeout };

        await executeAgent(request, AdversarialReviewCall.Review, CancellationToken.None);
        await executeAgent(request, AdversarialReviewCall.Refinement, CancellationToken.None);

        events.Should().Contain(
            e => e.RenderMessage().Contains("Analysis review agent", StringComparison.Ordinal),
            "the review call is monitored under the review label, not the refinement label");
        events.Should().Contain(
            e => e.RenderMessage().Contains("Analysis refinement agent", StringComparison.Ordinal),
            "the refinement call is monitored under the refinement label, not the review label");
    }

    [Fact]
    public async Task Analysis_ReviewWithoutRefinement_DoesNotReReadTheAnalysisFile()
    {
        var analysisFilePath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath);
        var reviewFilePath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisReviewFilePath);
        var originalAnalysis = new string('a', PipelineConstants.MinAnalysisLength + 100);
        var rewrittenAnalysis = new string('b', PipelineConstants.MinAnalysisLength + 100);
        var call = 0;
        _mockAgent.Setup(a => a.GetLatestSessionIdAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("generator-session");
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                switch (++call)
                {
                    case 1: // the analysis
                        WriteValidAnalysisFiles();
                        File.WriteAllText(analysisFilePath, originalAnalysis);
                        break;
                    default: // the review finds only a suggestion, so no refinement runs
                        File.WriteAllText(reviewFilePath, "[SUGGESTION] Minor wording improvement.");
                        File.WriteAllText(analysisFilePath, rewrittenAnalysis);
                        break;
                }
                return new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() };
            });
        var context = BuildContext() with
        {
            Config = _config with { AnalysisReviewEnabled = true, TransientRetryDelay = TimeSpan.Zero }
        };

        var result = await _executor.ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue();
        call.Should().Be(2, "a review that finds no critical or warning issue must not dispatch a refinement");
        _run.AnalysisContent.Should().Be(originalAnalysis,
            "without a refinement there is nothing to re-read, so the reviewed analysis stays current");
    }

    // --- Adversarial refinement: post-refinement re-read fallbacks ---

    /// <summary>
    /// A refinement that truncates analysis.md below MinAnalysisLength must not replace the analysis the
    /// gate already read.
    /// </summary>
    [Fact]
    public async Task Analysis_RefinementWritesTooShortAnalysis_KeepsOriginalAnalysisContent()
    {
        var analysisPath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath);
        var shortAnalysis = new string('y', PipelineConstants.MinAnalysisLength - 1);

        var (result, requests, originalAnalysis) = await RunAnalysisThroughRefinementAsync(
            () => File.WriteAllText(analysisPath, shortAnalysis));

        result.Should().BeTrue("a too-short refinement keeps the assessment and the gate still says ready");
        requests.Should().HaveCount(3);
        requests[2].Prompt.Should().Be(
            PromptBuilder.BuildAnalysisRefinementPrompt(_config.AnalysisRefinementPrompt),
            "the third agent call is the refinement, not a second review");
        _run.AnalysisContent.Should().Be(originalAnalysis,
            "a refined analysis below MinAnalysisLength must not replace the good analysis");
        File.ReadAllText(analysisPath).Should().Be(shortAnalysis,
            "the refinement did rewrite analysis.md with the short text");
        _mockLogger.Verify(l => l.Warning(
            It.Is<string>(t => t.Contains("refined analysis too short")),
            _run.RunId,
            It.IsAny<object>()), Times.Once);
    }

    /// <summary>
    /// A refinement that writes at least MinAnalysisLength bytes replaces the reviewed analysis. The
    /// exactly-MinAnalysisLength case pins the inclusive boundary of the length guard.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(200)]
    public async Task Analysis_RefinementWritesLongEnoughAnalysis_AdoptsRefinedAnalysisContent(int extraBytes)
    {
        var analysisPath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath);
        var refinedAnalysis = new string('z', PipelineConstants.MinAnalysisLength + extraBytes);

        var (result, requests, originalAnalysis) = await RunAnalysisThroughRefinementAsync(
            () => File.WriteAllText(analysisPath, refinedAnalysis));

        result.Should().BeTrue("a long-enough refinement keeps the gate assessment saying ready");
        requests.Should().HaveCount(3);
        requests[2].Prompt.Should().Be(
            PromptBuilder.BuildAnalysisRefinementPrompt(_config.AnalysisRefinementPrompt),
            "the third agent call is the refinement");
        _run.AnalysisContent.Should().Be(refinedAnalysis,
            "a refined analysis at or above MinAnalysisLength replaces the reviewed analysis");
        _run.AnalysisContent.Should().NotBe(originalAnalysis,
            "the adopted content must be the refined text, not the pre-refinement analysis");
    }

    /// <summary>The gate acts on the assessment the refinement rewrote, not on the one read before it.</summary>
    [Fact]
    public async Task Analysis_RefinementRewritesAssessment_GateFollowsTheRefinedAssessment()
    {
        var (result, _, _) = await RunAnalysisThroughRefinementAsync(() => WriteValidAnalysisFiles("wont_do"));

        result.Should().BeFalse("the analysis said ready, but the refinement changed it to wont_do");
        _run.AnalysisRecommendation.Should().Be(AnalysisGateResult.WontDo);
        _mockIssueOps.Verify(o => o.SwapLabelAsync("42", AgentLabels.WontDo, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A refinement that writes malformed analysis-assessment.json must not fail the phase: the gate
    /// decision follows the assessment read before refinement.
    /// </summary>
    [Fact]
    public async Task Analysis_RefinementWritesMalformedAssessment_KeepsPreRefinementAssessmentAndContinues()
    {
        var assessmentPath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath);
        const string malformedAssessment = "this is not valid analysis-assessment json {{{";

        var (result, requests, _) = await RunAnalysisThroughRefinementAsync(
            () => File.WriteAllText(assessmentPath, malformedAssessment));

        result.Should().BeTrue("the phase must not fail when the refined assessment cannot be read");
        requests.Should().HaveCount(3);
        requests[2].Prompt.Should().Be(PromptBuilder.BuildAnalysisRefinementPrompt(_config.AnalysisRefinementPrompt));
        _run.AnalysisRecommendation.Should().Be(AnalysisGateResult.Ready,
            "the gate decision comes from the pre-refinement assessment (ready)");
        _run.FailureCategory.Should().BeNull();
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Never);
        File.ReadAllText(assessmentPath).Should().Be(malformedAssessment,
            "the refinement wrote malformed JSON, so the re-read really threw");
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(t => t.Contains("failed to re-read assessment after refinement")),
            _run.RunId), Times.Once);
    }

    // --- ReadAssessmentAsync error paths ---

    [Fact]
    public async Task ReadAssessmentAsync_LiteralNullJson_RetriesThenFails()
    {
        // The JSON literal "null" causes JsonSerializer.Deserialize<AnalysisAssessment> to return null,
        // triggering the null-deserialization guard (PATH 1) rather than the missing-recommendation
        // check (PATH 2). NRT annotations are not enforced at runtime, so Deserialize<T>("null")
        // returns null even for a non-nullable reference type T.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string('x', PipelineConstants.MinAnalysisLength + 100));
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
                    "null"); // JSON null literal — deserializes to null AnalysisAssessment
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("Analysis failed");
        _run.FailureReason.Should().Contain("deserialized to null",
            because: "PATH 1 produces a distinct failure message from PATH 2 ('recommendation'), confirming the null-object guard fired, not the empty-field guard");
    }

    [Fact]
    public async Task ReadAssessmentAsync_MalformedJson_RetriesThenFails()
    {
        // Syntactically invalid JSON causes JsonSerializer.Deserialize to throw JsonException,
        // which is caught and wrapped as AnalysisIncompleteException("... malformed JSON").
        // With MaxAnalysisRetries = 1 two attempts are made; the Warning fires once per attempt.
        // Logger Warning assertion intentionally omitted here — it is covered by
        // ThrowLoggingTests.Analysis_MalformedJsonAssessment_LogsWarningBeforeThrow (MaxAnalysisRetries=0).
        // This test covers the return-value and FailureReason outcomes not asserted there.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string('x', PipelineConstants.MinAnalysisLength + 100));
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
                    "not valid json {{{"); // syntactically invalid JSON → JsonException → PATH 3
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse();
        _run.FailureReason.Should().Contain("Analysis failed");
        _run.FailureReason.Should().Contain("malformed JSON");
    }

    [Fact]
    public async Task ReadAssessmentAsync_IoException_RetriesThenFails()
    {
        // Keep an exclusive FileStream open on the assessment file so that File.ReadAllTextAsync
        // in ReadAssessmentAsync throws IOException. .NET enforces FileShare within the same process
        // via an in-process lock table (Unix: backed by flock(LOCK_EX)): FileShare.None held here
        // conflicts with File.ReadAllTextAsync's default FileShare.Read open of the same file.
        //
        // MaxAnalysisRetries = 0 avoids the retry loop's DeleteIfExists unlinking the inode and the
        // callback creating a new, unlocked file on attempt 2 (which would let the second attempt
        // succeed and return true instead of false).
        var assessmentPath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath);
        FileStream? lockStream = null;
        var context = BuildContext() with { Config = _config with { MaxAnalysisRetries = 0 } };

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string('x', PipelineConstants.MinAnalysisLength + 100));
                File.WriteAllText(assessmentPath, """{"recommendation": "ready"}""");
                // Acquire exclusive lock — prevents File.ReadAllTextAsync from opening the same
                // file in ReadAssessmentAsync (FileShare.None conflicts with any other accessor).
                // lockStream intentionally outlives this callback; it is disposed in the finally block.
                lockStream = new FileStream(assessmentPath, FileMode.Open, FileAccess.Read, FileShare.None);
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        try
        {
            var result = await _executor.ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);

            result.Should().BeFalse();
            _run.FailureReason.Should().Contain("Analysis failed");
            _run.FailureReason.Should().Contain("Failed to read analysis-assessment.json");
        }
        finally
        {
            lockStream?.Dispose();
        }
    }

    // --- HandleNotReadyGateAsync: PostCommentAsync failure ---

    [Fact]
    public async Task HandleNotReadyGate_PostAbortCommentThrows_ReturnsFalseWithoutPropagating()
    {
        // HandleNotReadyGateAsync calls PostCommentAsync twice:
        // (1) the analysis comment (via PostAnalysisCommentAsync) — resolved by the constructor's
        //     default stub (It.IsAny<string>) → returns null
        // (2) the abort comment, whose body contains CommentMarkers.GateRejection — resolved by
        //     the predicate setup below (Moq picks the most recently added matching setup) → throws
        // The catch block (ex is not OperationCanceledException) absorbs the exception and logs
        // Warning. The phase must return false, not rethrow.
        SetupAgentWithValidAnalysis("not_ready", blockingIssues: new[] { "Missing detail" });
        _mockIssueOps
            .Setup(o => o.PostCommentAsync(
                "42",
                It.Is<string>(body => body.Contains(CommentMarkers.GateRejection)),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("simulated network failure"));

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeFalse("the phase must absorb the PostCommentAsync exception and return false, not rethrow it");
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(t => t.Contains("failed to post not-ready comment")),
            "test-run-analysis"), Times.Once);
    }

    // --- PostAnalysisCommentAsync: empty-content guard ---

    [Fact]
    public async Task PostAnalysisComment_WhitespaceAnalysisContent_LogsWarningAndSkipsPosting()
    {
        // TODO [WARNING] AC3 asks for a test where AnalysisContent is null. This test uses whitespace-only content
        // instead, which covers the same IsNullOrWhiteSpace guard and produces the same logged message.
        // run.AnalysisContent is never literally null here. A null value is hard to reach through
        // ExecuteAnalysisPhaseAsync: the retry loop nulls it only before a retry, and a successful attempt
        // always sets it to the file content. To test the literal-null path, a direct unit test on
        // PostAnalysisCommentAsync (bypassing ExecuteAnalysisPhaseAsync) would be needed.
        // Write analysis.md with exactly MinAnalysisLength bytes of whitespace.
        // ValidateAnalysisFile checks analysisLength < MinAnalysisLength (100 < 100 → false), so it passes.
        // run.AnalysisContent is then set to the whitespace string; IsNullOrWhiteSpace → true,
        // causing PostAnalysisCommentAsync to log a Warning and return without calling the comment provider.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) =>
            {
                var agentDir = Path.Combine(_workspacePath, ".agent");
                Directory.CreateDirectory(agentDir);
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
                    new string(' ', PipelineConstants.MinAnalysisLength)); // whitespace bytes at the validation boundary
                File.WriteAllText(
                    Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
                    JsonSerializer.Serialize(new
                    {
                        recommendation = "ready",
                        reason = "test",
                        concerns = Array.Empty<string>(),
                        blockingIssues = Array.Empty<string>()
                    }));
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        result.Should().BeTrue("ready assessment with whitespace content still returns true from EvaluateAnalysisGateAsync");
        _mockLogger.Verify(l => l.Warning(
            It.Is<string>(t => t.Contains("skipping analysis comment")),
            "test-run-analysis"), Times.Once);
        _mockIssueOps.Verify(o => o.PostCommentAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockIssueOps.Verify(o => o.UpdateCommentAsync(
            It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── AnalysisCommentTime marker staleness ─────────────────────────────

    [Fact]
    public async Task ExecuteAnalysisPhase_GateRejectionOlderThanRefreshedAnalysis_ReusesAnalysis()
    {
        var analysis = new IssueComment
        {
            Id = "42",
            Body = $"{CommentMarkers.AnalysisHeader}\nExisting analysis content that is long enough to satisfy checks\n{AnalysisCommentTime.Marker(DateTime.UtcNow.AddHours(-1))}",
            Author = "bot",
            CreatedAt = DateTime.UtcNow.AddHours(-5),
            IsVerified = true
        };
        var gate = new IssueComment
        {
            Id = "43",
            Body = $"{CommentMarkers.GateRejection}\nGate comment",
            Author = "someone",
            CreatedAt = DateTime.UtcNow.AddHours(-3),
            IsVerified = true
        };

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), new[] { analysis, gate }, false, CancellationToken.None);

        _run.AnalysisSkipped.Should().BeTrue();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAnalysisPhase_SecondGateRejectionAfterRefresh_PicksNewestAndRunsAgent()
    {
        var analysis = MakeRefreshedAnalysisComment(DateTime.UtcNow.AddHours(-2));
        var oldGate = MakeVerifiedGateComment("43", CommentMarkers.GateRejection, "Old gate comment", DateTime.UtcNow.AddHours(-6));
        var newGate = MakeVerifiedGateComment("44", CommentMarkers.GateRejection, "New gate comment", DateTime.UtcNow.AddHours(-1));

        SetupAgentWithValidAnalysis("ready");
        _mockIssueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), new[] { analysis, oldGate, newGate }, false, CancellationToken.None);

        _run.AnalysisSkipped.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAnalysisPhase_GateWontDoOlderThanRefreshedAnalysis_ReusesAnalysis()
    {
        var analysis = MakeRefreshedAnalysisComment(DateTime.UtcNow.AddHours(-1));
        var gate = MakeVerifiedGateComment("43", CommentMarkers.GateWontDo, "Won't do comment", DateTime.UtcNow.AddHours(-3));

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), new[] { analysis, gate }, false, CancellationToken.None);

        _run.AnalysisSkipped.Should().BeTrue();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAnalysisPhase_SecondGateWontDoAfterRefresh_PicksNewestAndRunsAgent()
    {
        var analysis = MakeRefreshedAnalysisComment(DateTime.UtcNow.AddHours(-2));
        var oldGate = MakeVerifiedGateComment("43", CommentMarkers.GateWontDo, "Old won't do comment", DateTime.UtcNow.AddHours(-6));
        var newGate = MakeVerifiedGateComment("44", CommentMarkers.GateWontDo, "New won't do comment", DateTime.UtcNow.AddHours(-1));

        SetupAgentWithValidAnalysis("ready");
        _mockIssueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), new[] { analysis, oldGate, newGate }, false, CancellationToken.None);

        _run.AnalysisSkipped.Should().BeFalse();
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), Times.Once);
    }

    [Fact]
    public async Task ExecuteAnalysisPhase_ForceRefresh_WritesAnalysisTimeMarker()
    {
        var comments = new[]
        {
            new IssueComment
            {
                Id = "42",
                Body = $"{CommentMarkers.AnalysisHeader}\nOld analysis content",
                Author = "bot",
                CreatedAt = DateTime.UtcNow.AddHours(-1),
                IsVerified = true
            }
        };
        string? capturedBody = null;
        SetupAgentWithValidAnalysis("ready");
        _mockIssueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, long, string, CancellationToken>((_, _, body, _) => capturedBody = body)
            .Returns(Task.CompletedTask);

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, forceRefreshFromDispatch: true, CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody.Should().Contain("<!-- agent:analysis-at:");
        var parsed = AnalysisCommentTime.Of(
            new IssueComment
            {
                Id = "42",
                Body = capturedBody!,
                Author = "bot",
                CreatedAt = DateTime.UtcNow.AddHours(-2),
                IsVerified = true
            },
            DateTime.UtcNow);
        parsed.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task ExecuteAnalysisPhase_NewAnalysis_WritesAnalysisTimeMarker()
    {
        string? capturedBody = null;
        SetupAgentWithValidAnalysis("ready");
        _mockIssueOps.Setup(o => o.PostCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<IssueIdentifier, string, CancellationToken>((_, body, _) => capturedBody = body)
            .ReturnsAsync("99");

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), Array.Empty<IssueComment>(), false, CancellationToken.None);

        capturedBody.Should().NotBeNull();
        capturedBody.Should().Contain("<!-- agent:analysis-at:");
        var parsed = AnalysisCommentTime.Of(
            new IssueComment
            {
                Id = "42",
                Body = capturedBody!,
                Author = "bot",
                CreatedAt = DateTime.UtcNow.AddHours(-2),
                IsVerified = true
            },
            DateTime.UtcNow);
        parsed.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(-1), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Analysis_PartOfAnEpic_PromptsCarryTheScopeBoundary()
    {
        EpicScopeTestData.MakePartOfAnEpic(_run);

        var (_, requests, _) = await RunAnalysisThroughRefinementAsync(() => { });

        requests.Should().HaveCount(3, "the analysis, its review and the refinement");
        requests[0].Prompt.Should().Contain(EpicScopeTestData.Heading).And.EndWith(EpicScopeText.WorkRule);
        requests[1].Prompt.Should().Contain(EpicScopeTestData.Heading).And.EndWith(EpicScopeText.ReviewRule);
        requests[2].Prompt.Should().NotContain(EpicScopeTestData.Heading, "the refinement resumes the analysis session");
    }

    private static IssueComment MakeRefreshedAnalysisComment(DateTime markerTime) => new()
    {
        Id = "42",
        Body = $"{CommentMarkers.AnalysisHeader}\nExisting analysis content that is long enough to satisfy checks\n{AnalysisCommentTime.Marker(markerTime)}",
        Author = "bot",
        CreatedAt = DateTime.UtcNow.AddHours(-5),
        IsVerified = true
    };

    private static IssueComment MakeVerifiedGateComment(string id, string marker, string text, DateTime createdAt) => new()
    {
        Id = id,
        Body = $"{marker}\n{text}",
        Author = "someone",
        CreatedAt = createdAt,
        IsVerified = true
    };

    private static IssueComment MakeAnalysisComment(bool? isVerified, int hoursAgo = 2) => new()
    {
        Id = "42",
        Body = $"{CommentMarkers.AnalysisHeader}\nExisting analysis content that is long enough to satisfy checks",
        Author = "bot",
        CreatedAt = DateTime.UtcNow.AddHours(-hoursAgo),
        IsVerified = isVerified
    };

    /// <summary>
    /// Runs the analysis phase over a verified analysis comment and a newer gate comment (<paramref name="gateMarker"/>)
    /// whose author is verified or not, with an agent that would succeed if it were run.
    /// </summary>
    private async Task ExecuteWithNewerGateCommentAsync(string gateMarker, bool gateVerified)
    {
        var comments = new[]
        {
            MakeAnalysisComment(isVerified: true, hoursAgo: 2),
            new IssueComment { Id = "43", Body = $"{gateMarker}\nGate comment", Author = "someone", CreatedAt = DateTime.UtcNow.AddHours(-1), IsVerified = gateVerified }
        };
        SetupAgentWithValidAnalysis("ready");
        _mockIssueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _executor.ExecuteAnalysisPhaseAsync(BuildContext(), comments, false, CancellationToken.None);
    }

    /// <summary>Runs a forced analysis refresh over a single analysis header comment whose author is verified or not.</summary>
    private async Task ExecuteForceRefreshWithHeaderCommentAsync(bool? isVerified)
    {
        SetupAgentWithValidAnalysis("ready");
        _mockIssueOps.Setup(o => o.UpdateCommentAsync(It.IsAny<IssueIdentifier>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _executor.ExecuteAnalysisPhaseAsync(
            BuildContext(), new[] { MakeAnalysisComment(isVerified, hoursAgo: 1) }, forceRefreshFromDispatch: true, CancellationToken.None);
    }

    private AgentPhaseContext BuildContext(PipelineRun? run = null)
    {
        return new AgentPhaseContext
        {
            Run = run ?? _run,
            Config = _config,
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            OrchestratorCts = null,
            Issue = new IssueDetail { IsAuthorVerified = true, Identifier = "42", Title = "Test Issue", Description = "Test description", Labels = new[] { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "Test requirements", AcceptanceCriteria = new[] { "AC1", "AC2" } }
        };
    }

    private void SetupAgentWithValidAnalysis(string recommendation, int exitCode = 0, string[]? blockingIssues = null)
        => SetupAgentWritingAssessment(AssessmentJson(recommendation, blockingIssues), exitCode);

    /// <summary>Makes the agent write a valid analysis.md and the given analysis-assessment.json.</summary>
    private void SetupAgentWritingAssessment(string assessmentJson, int exitCode = 0)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, ct, _) => WriteAnalysisFiles(assessmentJson))
            .ReturnsAsync(new AgentResult { ExitCode = exitCode, OutputLines = Array.Empty<string>() });
    }

    /// <summary>Writes minimal valid analysis files so the executor can complete successfully.</summary>
    private void WriteValidAnalysisFiles(string recommendation = "ready")
        => WriteAnalysisFiles(AssessmentJson(recommendation));

    private static string AssessmentJson(string recommendation, string[]? blockingIssues = null)
        => JsonSerializer.Serialize(new
        {
            recommendation,
            reason = "test",
            concerns = Array.Empty<string>(),
            blockingIssues = blockingIssues ?? Array.Empty<string>()
        });

    private void WriteAnalysisFiles(string assessmentJson)
    {
        var agentDir = Path.Combine(_workspacePath, ".agent");
        Directory.CreateDirectory(agentDir);
        File.WriteAllText(
            Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisFilePath),
            new string('x', PipelineConstants.MinAnalysisLength + 100));
        File.WriteAllText(
            Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisAssessmentFilePath),
            assessmentJson);
    }

    private const string ReviewFindingThatTriggersRefinement = "[CRITICAL] The plan misses the migration";

    /// <summary>
    /// Runs the analysis phase with the adversarial review enabled: the analysis writes valid files, the
    /// review writes a CRITICAL finding that triggers refinement, and the refinement runs
    /// <paramref name="refine"/>. Returns the phase result, the captured agent requests in call order and
    /// the original analysis text.
    /// </summary>
    private async Task<(bool Result, IReadOnlyList<AgentRequest> Requests, string OriginalAnalysis)>
        RunAnalysisThroughRefinementAsync(Action refine)
    {
        var requests = new List<AgentRequest>();
        var reviewFilePath = Path.Combine(_workspacePath, AgentWorkspacePaths.AnalysisReviewFilePath);
        var originalAnalysis = new string('x', PipelineConstants.MinAnalysisLength + 100);

        _mockAgent.Setup(a => a.GetLatestSessionIdAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("generator-session");
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((request, _, _) =>
            {
                requests.Add(request);
                switch (requests.Count)
                {
                    case 1: // the analysis
                        WriteValidAnalysisFiles();
                        break;
                    case 2: // the review: a CRITICAL finding triggers the refinement
                        File.WriteAllText(reviewFilePath, ReviewFindingThatTriggersRefinement);
                        break;
                    default: // the refinement
                        refine();
                        break;
                }
            })
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var context = BuildContext() with
        {
            Config = _config with { AnalysisReviewEnabled = true, TransientRetryDelay = TimeSpan.Zero }
        };
        var result = await _executor.ExecuteAnalysisPhaseAsync(context, Array.Empty<IssueComment>(), false, CancellationToken.None);
        return (result, requests, originalAnalysis);
    }

    private sealed class ListSink(List<Serilog.Events.LogEvent> events) : Serilog.Core.ILogEventSink
    {
        public void Emit(Serilog.Events.LogEvent logEvent) => events.Add(logEvent);
    }
}
