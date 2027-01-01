using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Services.Steps;
using CodingAgent.Pipeline.UnitTests.Helpers;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Steps;

/// <summary>Tests for <see cref="EpicReviewStep"/>: the review, its result file and the check of it.</summary>
public sealed class EpicReviewStepTests : IDisposable
{
    private const string Result = """
        { "goals": [ { "goal": "G1", "state": "met" }, { "goal": "G2", "state": "missing" } ],
          "missingParts": [ { "title": "T1" } ] }
        """;

    private readonly EpicReviewStepHarness _harness = new();
    private readonly List<AgentRequest> _requests = [];
    private readonly List<CancellationToken> _tokens = [];

    public EpicReviewStepTests()
    {
        _harness.AgentProvider.Setup(p => p.ProviderType).Returns(AgentProviderType.KiroCli);
        _harness.AgentProvider.Setup(p => p.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, IsProcessAlive = true });
        _harness.AgentProvider.Setup(p => p.GetLatestSessionIdAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("session-1");
        _harness.IssueOps.Setup(o => o.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssueDetail
            {
                Identifier = "42",
                Title = "Rebuild the checkout",
                Description = "Users pay in one step.",
                Labels = [],
                IsAuthorVerified = true
            });
        SetupComments();
    }

    public void Dispose() => _harness.Dispose();

    private void SetupComments(params IssueComment[] comments) =>
        _harness.IssueOps.Setup(o => o.ListCommentsAsync("42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(comments.ToList());

    /// <summary>
    /// Records each agent call and its token and sends one line of output for it; <paramref name="respond"/> gets the
    /// number of the call, from 1.
    /// </summary>
    private void SetupAgent(Func<int, AgentResult> respond) =>
        _harness.AgentProvider
            .Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns<AgentRequest, CancellationToken, Action<string>?>((request, ct, onOutputLine) =>
            {
                _requests.Add(request);
                _tokens.Add(ct);
                onOutputLine?.Invoke($"agent output {_requests.Count}");
                return Task.FromResult(respond(_requests.Count));
            });

    private static AgentResult Success(long inputTokens = 0) => new()
    {
        ExitCode = 0,
        OutputLines = [],
        Usage = new TokenUsage { InputTokens = inputTokens, OutputTokens = 0 }
    };

    /// <summary>The review writes <paramref name="result"/>, the check writes <paramref name="findings"/>.</summary>
    private void SetupReview(string result = Result, string findings = "No issues found") => SetupAgent(call =>
    {
        if (call == 1)
            _harness.Write(".agent/epic-review.json", result);
        if (call == 2)
            _harness.Write(".agent/epic-review-findings.md", findings);
        return Success(inputTokens: call * 100);
    });

    private Task<StepResult> ExecuteAsync(
        PipelineConfiguration? config = null, DecompositionProjectContext? project = null, CancellationToken ct = default) =>
        new EpicReviewStep().ExecuteAsync(_harness.Context(config, project), ct);

    private void AssertFailed(StepResult result, string reason)
    {
        result.Should().Be(StepResult.Stop);
        _harness.Run.FailureReason.Should().Be(reason);
        _harness.Run.FinalLabel.Should().Be(AgentLabels.Error);
    }

    [Fact]
    public async Task ExecuteAsync_Success_ReviewsAndChecks_AndBooksTheTokensPerPhase()
    {
        SetupReview();

        var result = await ExecuteAsync();

        result.Should().Be(StepResult.Continue);
        _harness.Transitions.Should().Equal(PipelineStep.ReviewingEpic, PipelineStep.CheckingEpicReview);
        _requests.Should().HaveCount(2);
        var breakdown = _harness.Run.Metrics.PhaseBreakdown;
        breakdown["epic_review"].Tokens.Should().Be(100);
        breakdown["epic_review"].SessionCount.Should().Be(1);
        breakdown["epic_review_check"].Tokens.Should().Be(200);
        breakdown["epic_review_check"].SessionCount.Should().Be(1);
        breakdown.Should().NotContainKey("epic_review_refinement");
        _harness.OutputLines.Should().ContainInOrder("🔎 Comparing the epic with the code...", "✅ 2 goals, 1 missing parts");
        File.ReadAllText(_harness.PathOf(".agent/issue-context.md")).Should().Contain("# Epic: Rebuild the checkout");
        _harness.Run.FailureReason.Should().BeNull();
    }

    [Fact]
    public async Task ExecuteAsync_PassesTheOutputOfTheAgentsAndOfTheCheckOnToTheRun()
    {
        SetupReview();

        await ExecuteAsync();

        _harness.OutputLines.Should().ContainInOrder(
            "agent output 1", "🔍 Dispatching adversarial reviewer...", "agent output 2");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ExecuteAsync_Cancelled_CancelsTheRunningAgent(int cancelledCall)
    {
        using var cts = new CancellationTokenSource();
        var agentSawCancellation = false;
        SetupAgent(call =>
        {
            if (call == 1)
                _harness.Write(".agent/epic-review.json", Result);
            if (call == cancelledCall)
            {
                cts.Cancel();
                agentSawCancellation = _tokens[^1].IsCancellationRequested;
                _tokens[^1].ThrowIfCancellationRequested();
            }

            return Success();
        });

        var execute = () => ExecuteAsync(ct: cts.Token);

        await execute.Should().ThrowAsync<OperationCanceledException>();
        agentSawCancellation.Should().BeTrue();
        _requests.Should().HaveCount(cancelledCall);
        _harness.Run.FailureReason.Should().BeNull();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExecuteAsync_SendsTheReviewPromptForThisRun(bool project, bool unverified)
    {
        SetupComments(new IssueComment
        {
            Id = "1",
            Body = "A comment",
            Author = "someone",
            CreatedAt = DateTime.UtcNow,
            IsVerified = !unverified
        });
        SetupReview();
        var projectContext = project ? EpicReviewStepHarness.Project() : null;
        var config = new PipelineConfiguration
        {
            WorkspaceBaseDirectory = _harness.Workspace,
            MaxDecompositionSubIssues = 7,
            MaxDecompositionSubIssueFiles = 3,
            AgentTimeout = TimeSpan.FromMinutes(17)
        };

        await ExecuteAsync(config, projectContext);

        var review = _requests[0];
        review.Prompt.Should().Be(EpicReviewPromptBuilder.BuildReviewPrompt(7, 3, projectContext, unverified));
        review.WorkspacePath.Should().Be(_harness.Workspace);
        review.Timeout.Should().Be(TimeSpan.FromMinutes(17));
        review.UseResume.Should().BeFalse();
        var check = _requests[1];
        check.Prompt.Should().Be(EpicReviewPromptBuilder.BuildCheckPrompt());
        check.Timeout.Should().Be(TimeSpan.FromMinutes(17));
        check.UseResume.Should().BeFalse();
    }

    [Fact]
    public async Task ExecuteAsync_CheckFindsProblems_SendsTheReviewerBack()
    {
        SetupReview(findings: "[CRITICAL] A goal is missing.");

        var result = await ExecuteAsync();

        result.Should().Be(StepResult.Continue);
        _requests.Should().HaveCount(3);
        _requests[2].Prompt.Should().Be(EpicReviewPromptBuilder.BuildRefinementPrompt());
        _harness.Run.Metrics.PhaseBreakdown["epic_review_refinement"].Tokens.Should().Be(300);
        _harness.Run.Metrics.PhaseBreakdown["epic_review_refinement"].SessionCount.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteAsync_NoResultFile_FailsTheRun()
    {
        SetupAgent(_ => Success());

        var result = await ExecuteAsync();

        AssertFailed(result, "Agent did not write .agent/epic-review.json");
        _requests.Should().ContainSingle("there is nothing to check");
    }

    [Fact]
    public async Task ExecuteAsync_UnreadableResultFile_FailsTheRun()
    {
        SetupReview(result: "I could not finish.");

        var result = await ExecuteAsync();

        AssertFailed(result, "The result of the epic review cannot be read: the file holds no JSON object");
        _requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_AgentExitCode_FailsTheRun_AndStillBooksTheTokens()
    {
        SetupAgent(_ => new AgentResult
        {
            ExitCode = 3,
            OutputLines = [],
            Usage = new TokenUsage { InputTokens = 40, OutputTokens = 2 }
        });

        var result = await ExecuteAsync();

        AssertFailed(result, "Agent exited with non-zero exit code: 3");
        _harness.Run.FailureCategory.Should().Be(FailureReason.ExitCodeFailure);
        _harness.Run.Metrics.PhaseBreakdown["epic_review"].Tokens.Should().Be(42);
        _requests.Should().ContainSingle();
    }

    [Fact]
    public async Task ExecuteAsync_AgentThrows_FailsTheRun()
    {
        SetupAgent(_ => throw new InvalidOperationException("the agent crashed"));

        var result = await ExecuteAsync();

        AssertFailed(result, "Agent execution failed: the agent crashed");
    }

    [Fact]
    public async Task ExecuteAsync_EpicCannotBeRead_FailsTheRun_WithoutAnAgentCall()
    {
        _harness.IssueOps.Setup(o => o.GetIssueAsync("42", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("no tracker"));
        SetupReview();

        var result = await ExecuteAsync();

        AssertFailed(result, "Write the epic failed: no tracker");
        _requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ExecuteAsync_CheckFailsToExecute_FailsTheRun()
    {
        SetupAgent(call =>
        {
            if (call == 2)
                throw new InvalidOperationException("the check agent crashed");
            _harness.Write(".agent/epic-review.json", Result);
            return Success();
        });

        var result = await ExecuteAsync();

        AssertFailed(result, "The check of the epic review failed to execute");
    }

    [Fact]
    public async Task ExecuteAsync_ResultFileFromBeforeTheRun_IsNotTakenAsTheReview()
    {
        // The cloned repository may track a file of this name
        _harness.Write(".agent/epic-review.json", Result);
        SetupAgent(_ => Success());

        var result = await ExecuteAsync();

        AssertFailed(result, "Agent did not write .agent/epic-review.json");
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task ExecuteAsync_CheckDoesNotComplete_FailsTheRun(int exitCode, bool writesFindings)
    {
        SetupAgent(call =>
        {
            if (call == 1)
            {
                _harness.Write(".agent/epic-review.json", Result);
                return Success();
            }

            if (writesFindings)
                _harness.Write(".agent/epic-review-findings.md", "No issues found");
            return new AgentResult { ExitCode = exitCode, OutputLines = [] };
        });

        var result = await ExecuteAsync();

        AssertFailed(result, "The check of the epic review failed to execute");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_CriticalFindingNotFixed_FailsTheRun(bool refinementThrows)
    {
        SetupFailedRefinement("[CRITICAL] The result quotes an e-mail address.", refinementThrows);

        var result = await ExecuteAsync();

        AssertFailed(result, "The critical findings of the epic review check were not fixed");
        _requests.Should().HaveCount(3);
    }

    [Fact]
    public async Task ExecuteAsync_WarningNotFixed_KeepsTheRunGoing()
    {
        SetupFailedRefinement("[WARNING] An explanation is thin.", refinementThrows: false);

        var result = await ExecuteAsync();

        result.Should().Be(StepResult.Continue);
        _harness.Run.FailureReason.Should().BeNull();
        _requests.Should().HaveCount(3);
    }

    /// <summary>The check reports <paramref name="findings"/> and the reviewer's second call fails.</summary>
    private void SetupFailedRefinement(string findings, bool refinementThrows) => SetupAgent(call =>
    {
        if (call == 1)
            _harness.Write(".agent/epic-review.json", Result);
        if (call == 2)
            _harness.Write(".agent/epic-review-findings.md", findings);
        if (call < 3)
            return Success();
        return refinementThrows
            ? throw new InvalidOperationException("the refinement agent crashed")
            : new AgentResult { ExitCode = 1, OutputLines = [] };
    });

    [Fact]
    public async Task ExecuteAsync_RecordsItsSpan()
    {
        SetupReview();
        using var spans = new PipelineSpanRecorder();

        await ExecuteAsync();

        var span = spans.Single("EpicReview", _harness.Run.RunId);
        $"{span.GetTagItem("pipeline.issue")}".Should().Be("42");
        span.GetTagItem("pipeline.run_type").Should().Be("EpicReview");
        span.GetTagItem("pipeline.project_id").Should().Be("epic-review-project");
        // Writing the epic records what was read on the current span, which is this one
        span.GetTagItem("pipeline.comments.total").Should().Be(0);
        span.GetTagItem("pipeline.comments.unverified").Should().Be(0);
        span.GetTagItem("pipeline.issue.author_verified").Should().Be(true);
    }

    [Fact]
    public void StepName_IsEpicReview()
    {
        new EpicReviewStep().StepName.Should().Be("EpicReview");
    }
}
