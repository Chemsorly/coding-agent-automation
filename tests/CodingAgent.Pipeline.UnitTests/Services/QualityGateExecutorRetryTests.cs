using AwesomeAssertions;
using Moq;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Unit tests for QualityGateExecutor retry loop mechanics:
/// retry exhaustion, cancellation between iterations, mixed gate results, and first-attempt success.
/// </summary>
public class QualityGateExecutorRetryTests
{
    private readonly Mock<IQualityGateValidator> _mockValidator;
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<IRepositoryProvider> _mockRepoProvider;
    private readonly Mock<IPipelineRunHistoryService> _mockHistoryService;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly QualityGateExecutor _executor;

    private static readonly QualityGateReport FailingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build error CS1234" },
        Tests = new GateResult { GateName = "Tests", Passed = false, Details = "2 tests failed" }
    };

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "All tests passed" }
    };

    private static readonly QualityGateReport CompilationFailsTestsPass = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build error" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "All tests passed" }
    };

    private static readonly QualityGateReport CompilationPassesTestsFail = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
        Tests = new GateResult { GateName = "Tests", Passed = false, Details = "3 tests failed" }
    };

    private static readonly string[] AgentFixOutputLines = ["Fixed the issue"];

    public QualityGateExecutorRetryTests()
    {
        _mockValidator = new Mock<IQualityGateValidator>();
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockRepoProvider = new Mock<IRepositoryProvider>();
        _mockHistoryService = new Mock<IPipelineRunHistoryService>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _run = new PipelineRun
        {
            RunId = "test-run-retry",
            IssueIdentifier = "99",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-retry-test-{Guid.NewGuid():N}")
        };

        _executor = new QualityGateExecutor(
            _mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            _mockHistoryService.Object);

        // Default callback setups (follow QualityGateExecutorFeedbackTests pattern)
        _mockCallbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RemoveAllAgentLabels(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.UpdateFileChangeStats(It.IsAny<PipelineRun>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.CreatePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Default issue ops
        _mockIssueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        // Default history service
        _mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());

        // Default agent health status (IsProcessAlive defaults to null — safe for stall monitor)
        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = false });

        // Default agent execution — returns non-empty output to avoid empty-response detection
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = AgentFixOutputLines,
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });
    }

    // ── Retry Exhaustion ─────────────────────────────────────────────────────

    [Fact]
    public async Task RetryExhaustion_FinalizesPullRequestAsDraft()
    {
        var config = CreateConfig(maxRetries: 2);
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _mockCallbacks.Verify(c => c.FinalizePullRequest(
            _run, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RetryExhaustion_IncrementsRetryCountCorrectly()
    {
        var config = CreateConfig(maxRetries: 2);
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _run.RetryCount.Should().Be(2);
    }

    [Fact]
    public async Task RetryExhaustion_PopulatesRetryErrorsOnEachFailure()
    {
        var config = CreateConfig(maxRetries: 2);
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Initial failure + 2 retry failures = 3 error entries
        // (initial failure error is added in the retry loop on first iteration,
        //  plus the final exhaustion error added after the loop)
        _run.RetryErrors.Should().NotBeEmpty();
        _run.RetryErrors.Count.Should().BeGreaterThanOrEqualTo(2);
    }

    // ── Cancellation Between Retry Iterations ────────────────────────────────

    [Fact]
    public async Task Cancellation_BetweenRetries_Rethrows()
    {
        var config = CreateConfig(maxRetries: 3);
        var callCount = 0;

        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<PipelineRunEventReport>?>()))
            .Returns((WorkspacePath _, IReadOnlyList<QualityGateConfiguration> _, CancellationToken _, Action<PipelineRunEventReport>? _) =>
            {
                callCount++;
                if (callCount >= 2)
                    throw new OperationCanceledException();
                return Task.FromResult(FailingReport);
            });

        var act = () => _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Cancellation_BetweenRetries_DoesNotSwapLabel()
    {
        var config = CreateConfig(maxRetries: 3);
        var callCount = 0;

        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<PipelineRunEventReport>?>()))
            .Returns((WorkspacePath _, IReadOnlyList<QualityGateConfiguration> _, CancellationToken _, Action<PipelineRunEventReport>? _) =>
            {
                callCount++;
                if (callCount >= 2)
                    throw new OperationCanceledException();
                return Task.FromResult(FailingReport);
            });

        var act = () => _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
        _mockCallbacks.Verify(
            c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), AgentLabels.Cancelled, It.IsAny<CancellationToken>()),
            Times.Never);
    }

    // ── Prior Attempt History — Retry Prompt Content (issue #2364) ───────────

    [Fact]
    public async Task SecondRetry_PromptContainsPriorAttemptFailures()
    {
        var config = CreateConfig(maxRetries: 3);
        SetupValidatorAlwaysFails();
        var fixPrompts = new List<string>();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                if (req.Prompt.Contains("Quality gates failed (attempt"))
                    fixPrompts.Add(req.Prompt);
            })
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = AgentFixOutputLines,
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        fixPrompts.Should().HaveCountGreaterThanOrEqualTo(2);
        fixPrompts[0].Should().NotContain("Prior attempt failures",
            "the first retry has no earlier attempt to show");
        fixPrompts[1].Should().Contain("Prior attempt failures",
            "from the second retry on, the agent must see the earlier failures to spot a repeating pattern");
        fixPrompts[1].Should().Contain("All prior attempts produced identical failures",
            "identical failures across attempts point to infrastructure, not code");
    }

    [Fact]
    public async Task RateLimitedAttempt_AddsNoPriorAttemptHistory()
    {
        var config = CreateConfig(maxRetries: 3);
        SetupValidatorAlwaysFails();
        var fixPrompts = new List<string>();
        // AgentStallMonitor sends a rate-limited call again, so the loop sees the transient result only
        // after the call and its MaxProviderRetries retries (all carrying the same fix prompt) were rate-limited.
        var rateLimitedCalls = AgentStallMonitor.MaxProviderRetries + 1;

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                if (req.Prompt.Contains("Quality gates failed (attempt"))
                    fixPrompts.Add(req.Prompt);
            })
            .ReturnsAsync(() => fixPrompts.Count <= rateLimitedCalls
                ? new AgentResult
                {
                    ExitCode = 1,
                    OutputLines = ["HTTP 429: rate limited"],
                    ErrorCategory = AgentErrorCategory.ProviderRateLimit
                }
                : new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = AgentFixOutputLines,
                    Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
                });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        fixPrompts.Should().HaveCountGreaterThanOrEqualTo(rateLimitedCalls + 2);
        fixPrompts[rateLimitedCalls].Should().NotContain("Prior attempt failures",
            "a rate-limited attempt ran no fix, so re-sending attempt 1 has no earlier attempt to show");
        fixPrompts[rateLimitedCalls + 1].Should().Contain("Attempt 1:").And.Contain("Attempt 2:").And.NotContain("Attempt 0:",
            "the history has one entry per fix attempt, numbered from 1");
    }

    // ── Mixed Gate Results — Retry Prompt Content ────────────────────────────

    [Fact]
    public async Task MixedResults_CompilationPassesTestsFail_PromptContainsBothStatuses()
    {
        var config = CreateConfig(maxRetries: 1);
        string? capturedPrompt = null;

        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CompilationPassesTestsFail);

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                if (!req.Prompt.Contains("Pipeline Failure Feedback"))
                    capturedPrompt = req.Prompt;
            })
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = new[] { "Fixed" },
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        capturedPrompt.Should().NotBeNull();
        capturedPrompt.Should().Contain("Compilation: PASSED");
        capturedPrompt.Should().Contain("Tests: FAILED");
    }

    [Fact]
    public async Task MixedResults_TestsPassCompilationFails_PromptContainsBothStatuses()
    {
        var config = CreateConfig(maxRetries: 1);
        string? capturedPrompt = null;

        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CompilationFailsTestsPass);

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                if (!req.Prompt.Contains("Pipeline Failure Feedback"))
                    capturedPrompt = req.Prompt;
            })
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = new[] { "Fixed" },
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        capturedPrompt.Should().NotBeNull();
        capturedPrompt.Should().Contain("Compilation: FAILED");
        capturedPrompt.Should().Contain("Tests: PASSED");
    }

    // ── First-Attempt Success ────────────────────────────────────────────────

    [Fact]
    public async Task FirstAttemptSuccess_NoRetry_FinalizesAsNonDraft()
    {
        var config = CreateConfig(maxRetries: 3);
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _run.RetryCount.Should().Be(0);
        _mockCallbacks.Verify(c => c.FinalizePullRequest(
            _run, false, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FirstAttemptSuccess_NoAgentFixCallMade()
    {
        var config = CreateConfig(maxRetries: 3);
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Agent is called for cleanup but NOT for retry fixes or feedback
        // Verify no call with "Quality gates failed" prompt (retry prompt signature)
        _mockAgent.Verify(a => a.ExecuteAsync(
            It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
            It.IsAny<CancellationToken>(),
            It.IsAny<Action<string>?>()), Times.Never);
    }

    // ── Provider Error Category — Retry Budget ───────────────────────────────

    /// <summary>
    /// When the agent returns ProviderRateLimit (HTTP 429), RetryCount must not be incremented.
    /// The retry loop decrements RetryCount back after the increment at the top, then delays.
    /// We cancel via the CancellationToken to exit the delay immediately without waiting 30 s.
    /// </summary>
    [Fact]
    public async Task RateLimitResult_DoesNotIncrementRetryCount()
    {
        var config = CreateConfig(maxRetries: 2);
        SetupValidatorAlwaysFails();

        using var cts = new CancellationTokenSource();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                // Cancel after the retry agent call (not the feedback agent)
                // TODO: [WARNING] This callback fires on every non-feedback call. If the rate-limit path
                // incorrectly made a second implementation attempt before cancellation propagated, the
                // callback would fire again (double-cancel is safe but masks the scenario). Consider
                // tracking a call counter and cancelling only on the first non-feedback invocation.
                if (!req.Prompt.Contains("Pipeline Failure Feedback"))
                    cts.Cancel();
            })
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1, // GeneralFailure
                OutputLines = new[] { "HTTP 429: rate limited" },
                ErrorCategory = AgentErrorCategory.ProviderRateLimit
            });

        // The Task.Delay(30s, ct) throws OperationCanceledException when ct is cancelled,
        // unwinding the loop. ProceedToQualityGatesAsync rethrows it for the host to handle.
        var act = () => _executor.ProceedToQualityGatesAsync(BuildContext(config), cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        // RetryCount must be 0: the loop incremented it, then decremented it on the rate-limit path
        // TODO: [WARNING] This assertion is only meaningful if the decrement executed before cancellation
        // fired. A defect removing RetryCount-- would still produce RetryCount==0 if cancellation fired
        // before the second loop increment. A stronger test would use maxRetries:2, issue two rate-limit
        // responses, and assert RetryCount==0 after both — ensuring both decrements were actually executed.
        // TODO: [WARNING] This test does not assert that the fix/implementation prompt was NOT sent during
        // the rate-limit iteration. Add: _mockAgent.Verify(a => a.ExecuteAsync(It.Is<AgentRequest>(r =>
        // r.Prompt.Contains("Quality gates failed")), ...), Times.Never) to catch regressions where the
        // fix prompt is dispatched despite the rate-limit path being taken.
        _run.RetryCount.Should().Be(0,
            "ProviderRateLimit must not consume retry budget — RetryCount must be decremented back");
    }

    /// <summary>
    /// When the agent returns ProviderOverload (HTTP 503), RetryCount must not be incremented.
    /// Same mechanics as the 429 test above.
    /// </summary>
    [Fact]
    public async Task ProviderOverloadResult_DoesNotIncrementRetryCount()
    {
        var config = CreateConfig(maxRetries: 2);
        SetupValidatorAlwaysFails();

        using var cts = new CancellationTokenSource();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                if (!req.Prompt.Contains("Pipeline Failure Feedback"))
                    cts.Cancel();
            })
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1, // GeneralFailure
                OutputLines = new[] { "HTTP 503: service unavailable" },
                ErrorCategory = AgentErrorCategory.ProviderOverload
            });

        var act = () => _executor.ProceedToQualityGatesAsync(BuildContext(config), cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>();

        // TODO: [WARNING] Same fragility as RateLimitResult_DoesNotIncrementRetryCount: the assertion
        // RetryCount==0 does not prove the decrement fired — cancellation before the second increment
        // would also produce 0. Use maxRetries:2 with two overload responses for a stronger proof.
        // TODO: [WARNING] Does not assert that the fix/implementation prompt was NOT sent during the
        // overload iteration. Add a Times.Never verify on "Quality gates failed" prompt to guard against
        // regressions where the fix prompt is dispatched on the overload path.
        _run.RetryCount.Should().Be(0,
            "ProviderOverload must not consume retry budget — RetryCount must be decremented back");
    }

    /// <summary>
    /// When the agent returns PermanentAuthFailure (HTTP 401/403), the loop must break immediately
    /// without exhausting all configured retries. RetryCount is 1 (one attempt was made).
    /// </summary>
    [Fact]
    public async Task PermanentAuthFailure_AbortsLoopImmediately()
    {
        var config = CreateConfig(maxRetries: 3);
        SetupValidatorAlwaysFails();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1, // GeneralFailure
                OutputLines = new[] { "HTTP 401: unauthorized" },
                ErrorCategory = AgentErrorCategory.PermanentAuthFailure
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Loop broke after 1 attempt — did not exhaust all 3 retries
        _run.RetryCount.Should().Be(0,
            "PermanentAuthFailure must not consume retry budget (RetryCountDelta: 0) — auth failures are not genuine fix attempts");

        // Verify the retry agent was called exactly once (ignoring the feedback/cleanup agents)
        // TODO: [WARNING] This test does not assert that no fix/implementation prompt was sent *after*
        // the auth failure break. If the break were accidentally placed after the fix prompt dispatch,
        // RetryCount and call-count assertions would still pass. Add a verify that confirms the
        // "Quality gates failed" prompt was sent at most once (the one that triggered the auth failure),
        // not twice (i.e. no second attempt was made after the break).
        _mockAgent.Verify(a => a.ExecuteAsync(
            It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
            It.IsAny<CancellationToken>(),
            It.IsAny<Action<string>?>()), Times.Once);
    }

    // ── Spec 056 DD14: a used-up quota or a rejected login opens no draft PR ──────

    [Theory]
    [InlineData(AgentErrorCategory.ProviderQuotaExhausted, "The agent provider's quota is used up: monthly usage limit")]
    [InlineData(AgentErrorCategory.PermanentAuthFailure, "The agent provider rejected the login: monthly usage limit")]
    public async Task ProviderUnavailable_EndsTheRunFailed_WithoutFeedbackOrDraftPr_DD14(AgentErrorCategory category, string reason)
    {
        var config = CreateConfig(maxRetries: 3);
        SetupValidatorAlwaysFails();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["error"],
                ErrorCategory = category,
                ProviderFailure = new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, null, "monthly usage limit"),
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _mockCallbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCallbacks.Verify(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
        _mockAgent.Verify(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Once, "no failure-feedback call asks the paused provider again");
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _run.FailureReason.Should().Be(reason);
        // DD14: the API turns this category into ProviderUnavailable and queues the run again, so the
        // phase records no final label and swaps nothing on either channel (issue #4558).
        _run.FinalLabel.Should().BeNull();
        _mockIssueOps.Verify(
            o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockCallbacks.Verify(
            c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ProviderUnavailable_WhenAddRunToHistoryAsyncThrows_Propagates()
    {
        var config = CreateConfig(maxRetries: 3);
        SetupValidatorAlwaysFails();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["error"],
                ErrorCategory = AgentErrorCategory.ProviderQuotaExhausted,
                ProviderFailure = new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, null, "monthly usage limit"),
            });

        var emittedLines = new List<string>();
        _mockCallbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>()))
            .Callback<string>(emittedLines.Add);
        _mockCallbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
            .ThrowsAsync(new InvalidOperationException("history down"));

        var act = () => _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // No catch was added around the shared helper's history write on the provider-unavailable path.
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("history down");
        // Positive control: the provider-unavailable arm is the one that ran, not another terminal
        // path that also writes history (it stores the category and emits its own line first).
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        emittedLines.Should().Contain(
            "⛔ The agent provider's quota is used up. The run ends here and is queued again once the credential is available.");
    }

    // DD14 regression: a CLI that refused its configuration keeps today's draft PR.
    [Fact]
    public async Task ProviderMisconfigured_StillFinalizesTheDraftPr_DD14()
    {
        var config = CreateConfig(maxRetries: 3);
        SetupValidatorAlwaysFails();
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 4, OutputLines = ["refused"], ErrorCategory = AgentErrorCategory.ProviderMisconfigured });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()), Times.Once);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Never);
    }

    /// <summary>
    /// RunRetryLoopAsync lines 230-248: when the agent returns ExitCode=0 but TotalTokens=0 and
    /// OutputLines is empty (dead/exhausted session), the loop must clear CodegenSessionId and
    /// continue without decrementing the retry count.
    /// </summary>
    [Fact]
    public async Task WhenRetryAgentReturnsDeadSession_ClearsSessionIdAndContinues()
    {
        // Arrange: initial QG fails → enters RunRetryLoopAsync
        SetupValidatorAlwaysFails();

        // Session ID to verify it gets cleared on dead-session detection
        _run.CodegenSessionId = "session-to-be-cleared";

        var callCount = 0;
        _mockAgent
            .Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount == 1
                    // First retry: dead session — ExitCode=0, 0 tokens, 0 output lines
                    ? new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = [],
                        Usage = new TokenUsage() // TotalTokens computed as InputTokens+OutputTokens+ReasoningTokens = 0
                    }
                    // Second retry: normal response (but validator still fails → exhausts)
                    : new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = AgentFixOutputLines,
                        Usage = new TokenUsage { InputTokens = 60, OutputTokens = 40 }
                    };
            });

        var config = CreateConfig(maxRetries: 2);
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Dead session was detected on call #1 → CodegenSessionId must have been cleared
        // (it may be re-set by subsequent retry logic, so we just verify the path was taken by
        //  checking that the agent was called at least twice — once for dead session, once for retry)
        callCount.Should().BeGreaterThanOrEqualTo(2,
            "dead session on retry #1 still increments RetryCount (no rollback unlike rate-limit path) " +
            "but the loop continues — retry #2 fires with a fresh session");

        // Run finalized as draft (validator always fails, retries exhausted)
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ── Consecutive Transient Retry Cap ──────────────────────────────────────

    /// <summary>
    /// When the agent returns ProviderRateLimit on every call, the loop must break
    /// after QualityGateExecutor.MaxConsecutiveTransientRetries consecutive transient failures
    /// and finalize as a draft PR — not loop indefinitely.
    /// </summary>
    [Fact]
    public async Task ConsecutiveRateLimitResponses_ExceedingCap_FinalizesAsDraft()
    {
        // Arrange: QG always fails (enters retry loop), agent always returns ProviderRateLimit.
        // MaxRetries is set high so the standard retry budget never expires —
        // only the transient cap should terminate the loop.
        var config = CreateConfig(maxRetries: 100);
        SetupValidatorAlwaysFails();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 429: rate limited"],
                ErrorCategory = AgentErrorCategory.ProviderRateLimit
            });

        // Act — run without an external cancellation token; the transient cap must break the loop
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Assert: finalized as draft (transient cap exhausted)
        // Verify exactly 121 agent calls were made:
        //   - 10 transient retry loop calls (locking in the cap boundary value), each one call that
        //     AgentStallMonitor sends again MaxProviderRetries times after a rate limit (11 calls each)
        //   - 1 failure-feedback call from CollectFailureFeedbackAsync (always runs after draft finalization),
        //     which ProviderBusyRetry sends again MaxConsecutiveRetries times after a rate limit (11 calls)
        // A regression (e.g. off-by-one `>` instead of `>=`) would add another 11 calls here.
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(CallsUntilTransientCap));
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// Same as above but using ProviderOverload (HTTP 503) — the cap applies to both transient categories.
    /// </summary>
    [Fact]
    public async Task ConsecutiveProviderOverloadResponses_ExceedingCap_FinalizesAsDraft()
    {
        var config = CreateConfig(maxRetries: 100);
        SetupValidatorAlwaysFails();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 503: service unavailable"],
                ErrorCategory = AgentErrorCategory.ProviderOverload
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Verify exactly 121 agent calls were made:
        //   - 10 transient retry loop calls (locking in the cap boundary for ProviderOverload), each one call
        //     that AgentStallMonitor sends again MaxProviderRetries times (11 calls each)
        //   - 1 failure-feedback call from CollectFailureFeedbackAsync (always runs after draft finalization),
        //     which ProviderBusyRetry sends again MaxConsecutiveRetries times (11 calls)
        // TODO: [WARNING] Call-count assertion verifies the cap boundary, but does not verify the
        // counter-reset criterion (same gap as TransientCounterResetsOnNonTransientIteration test).
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(CallsUntilTransientCap));
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The consecutive transient counter must reset when a non-transient iteration occurs.
    /// After a reset, the full cap is available again.
    /// </summary>
    [Fact]
    public async Task TransientCounterResetsOnNonTransientIteration_AllowsFullCapAfterReset()
    {
        // Arrange: agent returns transient errors, then one successful fix attempt, then transient again.
        // With cap=10, we want to see the counter reset after the successful iteration so the
        // loop does not exit prematurely.  We use maxRetries=1 so the standard budget exhausts
        // after the successful fix attempt (which produces a second QG failure), ensuring we get
        // a clean finalization by standard exhaustion rather than the transient cap.
        // TODO: [WARNING] This test does not actually verify that the counter reset occurs. With
        // maxRetries=1 the standard budget exhausts after one non-transient call, so the transient
        // cap (10) is never approached regardless of whether the reset line exists. Deleting the
        // reset line from production code would not cause this test to fail. To properly verify
        // the reset criterion, the test should: (1) issue cap-1 transient calls, (2) issue one
        // non-transient call, (3) issue cap more transient calls — and assert the loop survives
        // all of them (i.e. the full window is available again after the reset).
        var config = CreateConfig(maxRetries: 1);
        SetupValidatorAlwaysFails();

        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                // First non-feedback call: transient rate-limit. AgentStallMonitor sends a rate-limited call
                // again, so it takes MaxProviderRetries + 1 results before the loop sees the transient.
                if (callCount <= AgentStallMonitor.MaxProviderRetries + 1)
                    return new AgentResult
                    {
                        ExitCode = 1,
                        OutputLines = ["rate limited"],
                        ErrorCategory = AgentErrorCategory.ProviderRateLimit
                    };
                // Subsequent calls: normal response
                return new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = AgentFixOutputLines,
                    Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
                };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Standard exhaustion (RetryCount reached MaxRetries=1 after the fix attempt), not transient cap.
        // RetryCount must be 1 (one non-transient iteration consumed the budget).
        _run.RetryCount.Should().Be(1,
            "the transient counter reset after the successful fix, so the loop continued to standard exhaustion");
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// The existing RetryCount decrement is preserved: when the transient cap breaks the loop,
    /// RetryCount must still be 0 (no retry budget was consumed by transient iterations).
    /// </summary>
    [Fact]
    public async Task TransientCapExhausted_RetryCountRemainsZero()
    {
        var config = CreateConfig(maxRetries: 100);
        SetupValidatorAlwaysFails();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 429: rate limited"],
                ErrorCategory = AgentErrorCategory.ProviderRateLimit
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // TODO: [WARNING] This assertion only confirms RetryCount == 0, but does not verify that
        // exactly 10 agent calls were made. If the production code were regressed to bypass the
        // agent entirely (e.g. the validator failure path short-circuits before any agent call),
        // RetryCount would still be 0 and the assertion would give a false green. Add a call-count
        // verification to distinguish the meaningful scenario ("10 calls, budget correctly 0") from
        // a degenerate one ("0 calls, RetryCount also 0"):
        //   _mockAgent.Verify(a => a.ExecuteAsync(...), Times.Exactly(10));
        _run.RetryCount.Should().Be(0,
            "transient errors must not consume RetryCount — the decrement behavior is preserved");
    }

    // ── Null-result (absorbed-exception) transient cap ───────────────────────

    /// <summary>
    /// When ExecuteAgentAndRecordAsync absorbs a provider exception and returns null,
    /// the loop must treat null agentResult as a transient failure and increment
    /// consecutiveTransientRetries so the cap can fire — not reset the counter.
    ///
    /// Bug being fixed: null → consecutiveTransientRetries = 0 (reset) → QG runs →
    /// standard budget exhausted (101 calls instead of 11).
    ///
    /// After fix: null → TransientWait → consecutiveTransientRetries++ → cap fires at 10,
    /// loop breaks, exactly 11 agent calls made (10 retry + 1 feedback).
    /// </summary>
    [Fact]
    public async Task NullResultProviderFailure_ExceedingTransientCap_FinalizesAsDraft()
    {
        // Arrange: QG always fails (enters retry loop), agent always throws — causing
        // ExecuteAgentAndRecordAsync to absorb the exception and return null.
        // MaxRetries is set high so the standard retry budget never expires;
        // only the transient cap should terminate the loop.
        var config = CreateConfig(maxRetries: 100);
        SetupValidatorAlwaysFails();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("provider error: connection refused"));

        // Act — run without an external cancellation token; the transient cap must break the loop
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Assert: finalized as draft (transient cap exhausted, not standard budget)
        // Exactly 11 agent calls:
        //   - 10 retry loop calls (null result each time, cap boundary = 10)
        //   - 1 failure-feedback call from CollectFailureFeedbackAsync (always runs after draft finalization)
        // If the bug is present (counter reset instead of incremented), current code makes 101 calls
        // (100 standard retries + 1 feedback) and this assertion fails.
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(11));
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// When null agentResult exhausts the transient cap, RetryCount must remain 0
    /// (no retry budget was consumed — the underflow guard applies here too).
    /// </summary>
    [Fact]
    public async Task NullResultTransientCap_RetryCountRemainsZero()
    {
        var config = CreateConfig(maxRetries: 100);
        SetupValidatorAlwaysFails();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("provider error"));

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _run.RetryCount.Should().Be(0,
            "null-result (absorbed-exception) iterations must not consume retry budget — same guarantee as ErrorCategory-based transient results");
        // Positive evidence that the loop ran (not vacuously 0 because nothing executed)
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(11));
    }

    // ── RetryCount underflow guard ────────────────────────────────────────────

    /// <summary>
    /// RetryCount must never be decremented below zero, even if a transient error
    /// arrives on the very first loop iteration (RetryCount = 0 before increment → 1
    /// after → decrement back to 0, not -1).
    ///
    /// This test locks in the Math.Max(0, RetryCount - 1) underflow guard.
    /// </summary>
    [Fact]
    public async Task RetryCount_NeverDecrementsBelow_Zero()
    {
        // Arrange: always-failing QG, agent always returns ProviderRateLimit.
        // MaxRetries is high so the cap fires before budget exhaustion.
        var config = CreateConfig(maxRetries: 100);
        SetupValidatorAlwaysFails();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 429: rate limited"],
                ErrorCategory = AgentErrorCategory.ProviderRateLimit
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // .Be(0) pins the exact expected value: 10 transient iterations each apply
        // Math.Max(0, RetryCount - 1), so RetryCount stays at 0 throughout. A regression
        // that removes the guard but keeps the net count non-negative (e.g. by accident)
        // would still fail this assertion because RetryCount would be > 0 instead of 0.
        _run.RetryCount.Should().Be(0,
            "all 10 transient iterations undo their increment via Math.Max(0, RetryCount - 1), so RetryCount must be exactly 0 when the cap fires");
        // Positive evidence: the cap fired (10 retry iterations of 11 calls each + the feedback call and its 10 retries)
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(CallsUntilTransientCap));
    }

    // ── Separate Agent Hint ──────────────────────────────────────────────────

    [Fact]
    public async Task RetryPrompt_AfterSeparateAgent_HoldsHint()
    {
        _run.ChangedBySeparateAgent = true;

        var fixPrompts = await CaptureRetryPromptsAsync();

        fixPrompts.Should().NotBeEmpty();
        fixPrompts[0].Should().Contain(QualityGateExecutor.SeparateAgentRetryHint,
            "the resumed codegen session must learn that another agent changed the branch");
    }

    [Fact]
    public async Task RetryPrompt_WithoutSeparateAgent_HasNoHint()
    {
        var fixPrompts = await CaptureRetryPromptsAsync();

        fixPrompts.Should().NotBeEmpty();
        fixPrompts[0].Should().NotContain(QualityGateExecutor.SeparateAgentRetryHint);
    }

    private async Task<List<string>> CaptureRetryPromptsAsync()
    {
        var config = CreateConfig(maxRetries: 1);
        SetupValidatorAlwaysFails();
        var fixPrompts = new List<string>();

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) =>
            {
                if (req.Prompt.Contains("Quality gates failed (attempt"))
                    fixPrompts.Add(req.Prompt);
            })
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = AgentFixOutputLines,
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);
        return fixPrompts;
    }

    // ── RetryErrors Enqueue Gating (issue #4404) ─────────────────────────────

    /// <summary>
    /// Two consecutive 429 responses followed by one real fix attempt must produce exactly
    /// one RetryErrors entry from the loop, not three.
    /// Bug: run.RetryErrors was enqueued unconditionally at the top of every loop iteration,
    /// including 429 no-op iterations where no fix was attempted.
    /// Fix: enqueue only when the fix agent actually ran (after ShouldContinue/ShouldBreak guards).
    /// Total expected = 1 loop entry (real fix) + 1 FinalizeDraftPrAsync entry = 2.
    /// </summary>
    [Fact]
    public async Task TwoConsecutive429Responses_FollowedByOneRealFixAttempt_RetryErrorsContainsTwoEntries()
    {
        var config = CreateConfig(maxRetries: 1);
        SetupValidatorAlwaysFails();

        // Two rate-limited loop iterations before one real fix attempt.
        // Each rate-limited iteration causes AgentStallMonitor to retry MaxProviderRetries additional times.
        var rateLimitedCallsTotal = (AgentStallMonitor.MaxProviderRetries + 1) * 2;
        var callCount = 0;

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount <= rateLimitedCallsTotal
                    ? new AgentResult
                    {
                        ExitCode = 1,
                        OutputLines = ["HTTP 429: rate limited"],
                        ErrorCategory = AgentErrorCategory.ProviderRateLimit
                    }
                    : new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = AgentFixOutputLines,
                        Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
                    };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // TODO [WARNING] This assertion verifies total count = 2 (loop=1 + finalize=1) but cannot
        // distinguish (loop=0, finalize=2) from the correct (loop=1, finalize=1). A regression that
        // removes the loop enqueue while FinalizeDraftPrAsync somehow contributed twice would keep
        // total=2 and evade detection. Isolating the loop-only count requires a mockable/interceptable
        // queue on PipelineRun — a structural change that is not a quick win. The
        // SuccessfulRealFixAttempt_RetryErrorsContainsExactlyOneEntry test partially mitigates this
        // by asserting Be(1) on the success path where FinalizeDraftPrAsync is never called.
        // Expected: 1 entry from the loop (real fix path) + 1 from FinalizeDraftPrAsync = 2.
        // Before the fix: 4 entries (2 for the two 429 iterations + 1 real fix + 1 FinalizeDraftPrAsync).
        _run.RetryErrors.Count.Should().Be(2,
            "the two 429 iterations must not enqueue RetryErrors; only the real fix attempt should enqueue, plus FinalizeDraftPrAsync adds one more");
    }

    /// <summary>
    /// A session-restart iteration (agent returns empty response — 0 tokens, 0 output lines) must
    /// not increment run.RetryErrors. Only the subsequent real fix attempt should enqueue.
    /// Bug: run.RetryErrors was enqueued unconditionally at the top of every loop iteration,
    /// including session-restart iterations where no fix was attempted.
    /// Fix: enqueue only on the real fix code path (after ShouldContinue/ShouldBreak guards).
    /// Total expected = 1 loop entry (real fix) + 1 FinalizeDraftPrAsync entry = 2.
    /// </summary>
    [Fact]
    public async Task SessionRestartIteration_DoesNotIncrementRetryErrors()
    {
        var config = CreateConfig(maxRetries: 1);
        SetupValidatorAlwaysFails();

        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount == 1
                    // First call: dead session (ExitCode=0, TotalTokens=0, empty output) → RestartSession outcome
                    ? new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = [],
                        Usage = new TokenUsage()  // TotalTokens = InputTokens + OutputTokens + ReasoningTokens = 0
                    }
                    // Subsequent calls: real fix result
                    : new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = AgentFixOutputLines,
                        Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
                    };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Expected: 1 entry from the real fix attempt + 1 from FinalizeDraftPrAsync = 2.
        // Before the fix: 3 entries (1 session-restart + 1 real fix + 1 FinalizeDraftPrAsync).
        _run.RetryErrors.Count.Should().Be(2,
            "the session-restart iteration must not enqueue RetryErrors; only the subsequent real fix attempt should enqueue, plus FinalizeDraftPrAsync adds one more");
    }

    /// <summary>
    /// A successful real fix attempt (quality gates pass after one retry) must produce exactly
    /// one RetryErrors entry. FinalizeDraftPrAsync is not called on the success path, so the
    /// single entry comes exclusively from the real-fix enqueue in the loop.
    /// This test guards against regressions that would remove all loop enqueues (count would be 0).
    /// </summary>
    [Fact]
    public async Task SuccessfulRealFixAttempt_RetryErrorsContainsExactlyOneEntry()
    {
        var config = CreateConfig(maxRetries: 3);

        // Validator fails on the first call (enters the retry loop), passes on the second (loop exits).
        var validateCallCount = 0;
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++validateCallCount == 1 ? FailingReport : PassingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Loop ran exactly once (1 real fix → QG passed). FinalizeDraftPrAsync never called.
        // Exactly one RetryErrors entry must exist: the one enqueued at the real-fix path.
        _run.RetryErrors.Count.Should().Be(1,
            "the real fix attempt ran once and QG passed; the loop must enqueue exactly once at the real-fix path, and FinalizeDraftPrAsync is not called on success");
    }

    // ── Phase Breakdown ──────────────────────────────────────────────────────

    [Fact]
    public async Task Cleanup_RecordsCleanupPhaseKey()
    {
        // Arrange: quality gates always pass so RunPostRetryCleanupAndFinalizeAsync is entered immediately.
        // The constructor-level default agent mock returns non-null Usage for all calls, so the cleanup
        // agent call will write to PhaseBreakdown["cleanup"] via AccumulateTokenUsage.
        var config = CreateConfig(maxRetries: 1);
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);

        // Act: initial pass → RunPostRetryCleanupAndFinalizeAsync → cleanup agent (Phase="cleanup") →
        // post-cleanup gates pass → FinalizePullRequest
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Assert: cleanup agent was dispatched under the cleanup phase key
        _run.Metrics.PhaseBreakdown.Should().ContainKey("cleanup",
            "the cleanup agent in RunPostRetryCleanupAndFinalizeAsync must record the cleanup phase key in PhaseBreakdown");
    }

    // ── Defensive Catch (issue #4384) ────────────────────────────────────────

    /// <summary>
    /// The defensive catch in RunFixAgentIterationAsync must not skip quality-gate validation:
    /// it returns ShouldContinue=false/ShouldBreak=false, records a System entry, and does not
    /// consume a retry-budget slot. The negative TransientRetryDelay makes HandleTransientAsync's
    /// Task.Delay throw, which is the only way to reach the catch without touching production code.
    /// </summary>
    [Fact]
    public async Task DefensiveCatch_NonOceExceptionInFixIteration_ProceedsToQualityGateValidation()
    {
        var config = CreateConfig(maxRetries: 2) with { TransientRetryDelay = TimeSpan.FromMilliseconds(-5) };

        var agentCalls = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() => ++agentCalls == 1
                ? new AgentResult
                {
                    ExitCode = 1,
                    OutputLines = ["HTTP 429: rate limited"],
                    ErrorCategory = AgentErrorCategory.ProviderRateLimit
                }
                : new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = AgentFixOutputLines,
                    Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
                });

        // The catch does not increment RetryCount, so an always-failing validator would loop forever.
        // Pass after the first call; the counter (not a two-value sequence) also covers the third
        // validation that runs after cleanup when the tree state is unknown.
        var validateCalls = 0;
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<PipelineRunEventReport>?>()))
            .ReturnsAsync(() => ++validateCalls == 1 ? FailingReport : PassingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _run.ChatHistory.Should().Contain(e =>
            e.Role == ChatRole.System && e.Content.StartsWith("Agent error during retry fix: "),
            "the defensive catch must record the swallowed exception in ChatHistory");

        _mockValidator.Verify(v => v.ValidateAsync(
            It.IsAny<WorkspacePath>(),
            It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
            It.IsAny<CancellationToken>(),
            It.IsAny<Action<PipelineRunEventReport>?>()), Times.AtLeast(2));

        _run.RetryErrors.Count.Should().Be(1,
            "only the non-continue, non-break path enqueues RetryErrors");
        _run.RetryCount.Should().Be(0,
            "the defensive catch returns RetryCountDelta: 0");
    }

    // ── Cleanup Success Path (issue #4384) ───────────────────────────────────

    /// <summary>
    /// The cleanup-agent success path records the agent's output tail and runs the static
    /// PreComputeDiffArtifactsAsync. The workspace is not a git repository, so the pre-compute
    /// step proves it ran by logging at Debug level.
    /// </summary>
    [Fact]
    public async Task CleanupAgentSuccess_RecordsAgentOutputAndPrecomputesDiffArtifacts()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<PipelineRunEventReport>?>()))
            .ReturnsAsync(PassingReport);

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt == PromptBuilder.BuildCleanupPrompt()),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["cleanup line 1", "cleanup line 2"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });

        await _executor.ProceedToQualityGatesAsync(
            BuildContext(CreateConfig(maxRetries: 1)), CancellationToken.None);

        _run.ChatHistory.Should().Contain(e =>
            e.Role == ChatRole.Agent && e.Content.Contains("cleanup line 2"),
            "the cleanup agent's output summary must be recorded in ChatHistory");

        _mockLogger.Verify(l => l.Debug(
            It.Is<string>(m => m.Contains("not a git repository")),
            It.IsAny<string>()), Times.Once);

        _run.ChatHistory.Should().NotContain(e =>
            e.Role == ChatRole.System && e.Content.StartsWith("Agent error during cleanup: "));
    }

    // ── No-progress stop (issue #4825) ───────────────────────────────────────

    [Fact]
    public async Task TwoFixRoundsWithoutAChange_EndTheLoopBeforeTheGatesRunAgain()
    {
        SetupTree(_ => "sha", _ => "hash");
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 5)), CancellationToken.None);

        VerifyGatePasses(2);
        _run.RetryCount.Should().Be(2);
        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()), Times.Once);
        _run.FailureCategory.Should().Be(FailureReason.QualityGateExhausted);
        _run.FailureReason.Should().Be(
            "Quality gates still fail and the fix agent changed nothing twice in a row; draft PR created.");
        VerifyStopLine(Times.Once());
        _mockCallbacks.Verify(
            c => c.EmitOutputLine("⚠️ Quality gates failed after 2 retries, leaving PR as draft"), Times.Once);
        _run.RetryErrors.Count.Should().Be(2);
        _run.BrainEvidence!.Attempts[^1].NoCodeChange.Should().BeTrue();
    }

    [Fact]
    public async Task AChangeBetweenUnchangedRounds_ResetsTheCount()
    {
        SetupTree(_ => "sha", n => n >= 2 ? "b" : "a");
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 3)), CancellationToken.None);

        VerifyGatePasses(4);
        _run.RetryCount.Should().Be(3);
        VerifyStopLine(Times.Never());
    }

    [Fact]
    public async Task AFixThatTheAgentCommitted_CountsAsAChange()
    {
        SetupTree(n => $"sha-{n}", _ => "hash");
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 3)), CancellationToken.None);

        VerifyGatePasses(4);
        VerifyStopLine(Times.Never());
    }

    [Fact]
    public async Task AnUnknownTree_NeverEndsTheLoopEarly()
    {
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 4)), CancellationToken.None);

        _run.RetryCount.Should().Be(4);
        VerifyStopLine(Times.Never());
    }

    [Fact]
    public async Task AnEmptyAnswerBetweenUnchangedRounds_NeitherCountsNorResets()
    {
        SetupTree(_ => "sha", _ => "hash", agentResult: n => n == 2
            ? new AgentResult { ExitCode = 0, OutputLines = [], Usage = new TokenUsage() }
            : null);
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 5)), CancellationToken.None);

        VerifyGatePasses(2);
        _run.RetryCount.Should().Be(2);
        VerifyStopLine(Times.Once());
    }

    [Fact]
    public async Task AnEmptyAnswerBeforeAnUnchangedRound_DoesNotCount()
    {
        SetupTree(_ => "sha", _ => "hash", agentResult: n => n == 1
            ? new AgentResult { ExitCode = 0, OutputLines = [], Usage = new TokenUsage() }
            : null);
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 5)), CancellationToken.None);

        VerifyGatePasses(2);
        _run.RetryCount.Should().Be(2);
        VerifyStopLine(Times.Once());
    }

    [Fact]
    public async Task TheTransientCapAfterAnUnchangedRound_IsNotCountedAsUnchanged()
    {
        SetupTree(_ => "sha", _ => "hash", agentResult: n => n == 1
            ? null
            : new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 429: rate limited"],
                ErrorCategory = AgentErrorCategory.ProviderRateLimit
            });
        SetupValidatorAlwaysFails();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 100)), CancellationToken.None);

        _run.RetryCount.Should().Be(1);
        VerifyStopLine(Times.Never());
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
    }

    [Fact]
    public async Task TheFinalGatesLoop_CountsFromZero()
    {
        // Agent call 1 is the first fix, call 2 the cleanup, call 3 the fix of the final gates.
        SetupTree(_ => "sha", n => n >= 2 ? "b" : "a");
        _mockValidator.SetupSequence(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailingReport)
            .ReturnsAsync(PassingReport)
            .ReturnsAsync(FailingReport)
            .ReturnsAsync(PassingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 5)), CancellationToken.None);

        VerifyGatePasses(4);
        _run.RetryCount.Should().Be(2);
        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()), Times.Once);
        VerifyStopLine(Times.Never());
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private int _agentCalls;

    /// <summary>HEAD and the fingerprint of one changed file, each as a function of the agent calls made so far.</summary>
    private void SetupTree(Func<int, string> head, Func<int, string> fileHash, Func<int, AgentResult?>? agentResult = null)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                _agentCalls++;
                return agentResult?.Invoke(_agentCalls) ?? new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = AgentFixOutputLines,
                    Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
                };
            });
        _mockRepoProvider.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(head(_agentCalls)));
        _mockRepoProvider.Setup(r => r.GetWorkingTreeFingerprintAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult<IReadOnlyDictionary<string, string>?>(
                new Dictionary<string, string> { ["src/A.cs"] = fileHash(_agentCalls) }));
    }

    private void VerifyGatePasses(int count) =>
        _mockValidator.Verify(v => v.ValidateAsync(
            It.IsAny<WorkspacePath>(),
            It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
            It.IsAny<CancellationToken>()), Times.Exactly(count));

    private void VerifyStopLine(Times times) =>
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(line => line.Contains("changed nothing twice in a row"))), times);

    /// <summary>
    /// Agent calls when every call is rate-limited until the transient cap fires: 10 loop iterations, each one
    /// call that <c>AgentStallMonitor</c> sends again <c>MaxProviderRetries</c> times, plus the failure-feedback call,
    /// which <c>ProviderBusyRetry</c> sends again <c>MaxConsecutiveRetries</c> times.
    /// </summary>
    private const int CallsUntilTransientCap = (AgentStallMonitor.MaxProviderRetries + 1) * 10 + (ProviderBusyRetry.MaxConsecutiveRetries + 1);

    private static PipelineConfiguration CreateConfig(int maxRetries) => new()
    {
        AgentTimeout = TimeSpan.FromMinutes(10),
        MaxRetries = maxRetries,
        StallPollInterval = TimeSpan.FromMilliseconds(50),
        StallWarningInterval = TimeSpan.FromHours(1),
        TransientRetryDelay = TimeSpan.Zero  // eliminate 30-second delay in unit tests
    };

    private void SetupValidatorAlwaysFails()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailingReport);
    }

    private QualityGateContext BuildContext(PipelineConfiguration config) => new()
    {
        Run = _run,
        Config = config,
        AgentProvider = _mockAgent.Object,
        IssueOps = _mockIssueOps.Object,
        Callbacks = _mockCallbacks.Object,
        RepoProvider = _mockRepoProvider.Object,
        QualityGateConfigs = new[]
        {
            new QualityGateConfiguration
            {
                DisplayName = "Test QGC",
                CompilationCommand = "dotnet",
                CompilationArguments = new[] { "build" },
                TestCommand = "dotnet",
                TestArguments = new[] { "test" }
            }
        },
        Issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "99",
            Title = "Test Issue",
            Description = "Test issue description",
            Labels = new[] { "bug" }
        }
    };
}

/// <summary>
/// Tests verifying that <see cref="PipelineRun.FailureCategory"/> is set to
/// <see cref="FailureReason.QualityGateExhausted"/> on all quality gate exhaustion paths, and to
/// <see cref="FailureReason.InfrastructureFailure"/> when the fix agent's model provider failed (issue #4286).
/// </summary>
public class QualityGateExecutorFailureCategoryTests
{
    private readonly Mock<IQualityGateValidator> _mockValidator;
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<IRepositoryProvider> _mockRepoProvider;
    private readonly Mock<IPipelineRunHistoryService> _mockHistoryService;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly QualityGateExecutor _executor;

    private static readonly QualityGateReport FailingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build error" },
        Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests failed" }
    };

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "All tests passed" }
    };

    private static readonly string[] AgentFixOutputLines = ["Fixed the issue"];

    public QualityGateExecutorFailureCategoryTests()
    {
        _mockValidator = new Mock<IQualityGateValidator>();
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockRepoProvider = new Mock<IRepositoryProvider>();
        _mockHistoryService = new Mock<IPipelineRunHistoryService>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _run = new PipelineRun
        {
            RunId = "test-run-failure-category",
            IssueIdentifier = "99",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-fc-test-{Guid.NewGuid():N}")
        };

        _executor = new QualityGateExecutor(
            _mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            _mockHistoryService.Object);

        _mockCallbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RemoveAllAgentLabels(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockIssueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = false });

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = AgentFixOutputLines,
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });
    }

    [Fact]
    public async Task RetryExhaustion_DirectPath_SetsFailureCategoryToQualityGateExhausted()
    {
        // Arrange: validator always fails, so the initial retry loop exhausts and calls FinalizeDraftPrAsync directly
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailingReport);

        var config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            MaxRetries = 1,
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1)
        };

        // Act
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Assert: FailureCategory set by FinalizeDraftPrAsync via ProceedToQualityGatesAsync path
        _run.FailureCategory.Should().Be(FailureReason.QualityGateExhausted);
        // Note: a _mockValidator.Verify(Times.Exactly(2)) here (one initial pass + one post-retry pass)
        // would lock in that the retry loop actually ran before exhaustion. Without it, the test would pass
        // even if MaxRetries were 0, making it impossible to distinguish retry-loop exhaustion from
        // immediate exhaustion.
    }

    [Fact]
    public async Task RetryExhaustion_PostCleanupPath_SetsFailureCategoryToQualityGateExhausted()
    {
        // Arrange: first QG pass succeeds (enters RunPostRetryCleanupAndFinalizeAsync),
        // then the final cleanup QG pass fails (exhausts there, calls FinalizeDraftPrAsync from the cleanup path)
        var callCount = 0;
        // Note: This mock is fragile — callCount depends on total ValidateAsync invocation order across
        // all QG phases (initial pass, cleanup pass, retries). If the execution path adds another
        // ValidateAsync call before RunPostRetryCleanupAndFinalizeAsync, the offsets shift and call #1
        // may no longer be the one that routes into the cleanup function. Replace with SetupSequence or
        // a flag-based state machine to make the first-call-passes/rest-fail contract explicit.
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                callCount++;
                // First call: passes (triggers cleanup path), subsequent calls: fail
                return Task.FromResult(callCount == 1 ? PassingReport : FailingReport);
            });

        var config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            MaxRetries = 0, // No retries so the cleanup path also exhausts immediately
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1)
        };

        // Act
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Assert: FailureCategory set by FinalizeDraftPrAsync via RunPostRetryCleanupAndFinalizeAsync path
        _run.FailureCategory.Should().Be(FailureReason.QualityGateExhausted);
    }

    // ── Issue #4286: a provider failure is not the agent's failure ───────────

    // Covers the spec 056 DD14 exit (FailOnProviderUnavailableAsync), not the EndedByProviderFailure flag: DD14 ends the
    // run after the first retry loop with no draft PR. The flag for this category is covered by the final-loop theory
    // and the post-PR CI test.
    [Fact]
    public async Task PermanentAuthFailure_SetsFailureCategoryToInfrastructureFailure()
    {
        SetupValidatorAlwaysFails();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 401: unauthorized"],
                ErrorCategory = AgentErrorCategory.PermanentAuthFailure
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 3)), CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _mockCallbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never,
            "spec 056 DD14 ends the run without a draft PR");
    }

    [Fact]
    public async Task ProviderMisconfigured_SetsFailureCategoryToInfrastructureFailure()
    {
        SetupValidatorAlwaysFails();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["refused its configuration"],
                ErrorCategory = AgentErrorCategory.ProviderMisconfigured
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 3)), CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()), Times.Once,
            "the draft PR is still opened; only the category changes");
    }

    [Fact]
    public async Task TransientCapReached_SetsFailureCategoryToInfrastructureFailure()
    {
        // MaxRetries is high so that only the consecutive transient cap ends the loop.
        SetupValidatorAlwaysFails();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 429: rate limited"],
                ErrorCategory = AgentErrorCategory.ProviderRateLimit
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 100)), CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _run.RetryCount.Should().Be(0, "no real fix attempt ran, so the loop did not end by exhausting its retries");
    }

    // The agent call absorbs an exception into a null result, which the loop counts as a transient result.
    [Fact]
    public async Task AbsorbedExceptionsReachingTheTransientCap_SetFailureCategoryToInfrastructureFailure()
    {
        SetupValidatorAlwaysFails();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("provider error: connection refused"));

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 100)), CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ProviderMisconfigured reaches FinalizeDraftPrAsync through the final quality gate loop: only a used-up quota or a rejected login ends the run without a draft PR (spec 056 DD14).
    [Fact]
    public async Task ProviderFailure_EmitsProviderUnavailableOutputLine()
    {
        SetupValidatorPassesOnceThenFails();
        SetupFixAgentResult(new AgentResult
        {
            ExitCode = 1,
            OutputLines = ["provider refused its configuration"],
            ErrorCategory = AgentErrorCategory.ProviderMisconfigured
        });

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 3)), CancellationToken.None);

        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Agent provider unavailable"))),
            Times.Once);
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Quality gates failed after"))),
            Times.Never,
            "a provider failure is not a quality gate exhaustion");
    }

    // A misconfigured provider in the final quality gate loop still opens the draft PR; quota and login failures end the run (DD14).
    [Theory]
    [InlineData(AgentErrorCategory.ProviderMisconfigured)]
    public async Task FinalQualityGateLoop_PermanentProviderFailure_SetsFailureCategoryToInfrastructureFailure(
        AgentErrorCategory category)
    {
        SetupValidatorPassesOnceThenFails();
        SetupFixAgentResult(new AgentResult { ExitCode = 1, OutputLines = ["provider refused the call"], ErrorCategory = category });

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 3)), CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _run.RetryCount.Should().Be(0, "the provider failure is not a fix attempt");
        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()), Times.Once,
            "the draft PR is still opened; only the category and the UI line change");
    }

    [Theory]
    [InlineData(AgentErrorCategory.ProviderQuotaExhausted, "The agent provider's quota is used up: weekly usage limit")]
    [InlineData(AgentErrorCategory.PermanentAuthFailure, "The agent provider rejected the login: weekly usage limit")]
    public async Task FinalQualityGateLoop_QuotaOrLoginFailure_EndsTheRunFailedWithoutDraftPr_DD14(
        AgentErrorCategory category, string reason)
    {
        SetupValidatorPassesOnceThenFails();
        SetupFixAgentResult(new AgentResult
        {
            ExitCode = 1,
            OutputLines = ["provider refused the call"],
            ErrorCategory = category,
            ProviderFailure = new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, null, "weekly usage limit")
        });

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 3)), CancellationToken.None);

        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _run.FailureReason.Should().Be(reason);
        _run.FinalLabel.Should().BeNull();
    }

    // The flag is set only when the loop stops: transient results that the loop waited out must not mark the run.
    [Fact]
    public async Task TransientResultsBelowTheCap_ThenRealRetriesExhausted_KeepsQualityGateExhausted()
    {
        SetupValidatorAlwaysFails();

        // AgentStallMonitor sends a rate-limited call again MaxProviderRetries times, so one loop iteration
        // that sees a transient result takes MaxProviderRetries + 1 calls. Two such iterations stay below the cap.
        const int transientIterations = 2;
        const int rateLimitedCalls = (AgentStallMonitor.MaxProviderRetries + 1) * transientIterations;
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount <= rateLimitedCalls
                    ? new AgentResult
                    {
                        ExitCode = 1,
                        OutputLines = ["HTTP 429: rate limited"],
                        ErrorCategory = AgentErrorCategory.ProviderRateLimit
                    }
                    : new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = AgentFixOutputLines,
                        Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
                    };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 2)), CancellationToken.None);

        _run.RetryCount.Should().Be(2, "two real fix attempts used up the retries");
        _run.FailureCategory.Should().Be(FailureReason.QualityGateExhausted);
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Quality gates failed after"))),
            Times.Once);
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Agent provider unavailable"))),
            Times.Never);
    }

    private static PipelineConfiguration CreateConfig(int maxRetries) => new()
    {
        AgentTimeout = TimeSpan.FromMinutes(10),
        MaxRetries = maxRetries,
        StallPollInterval = TimeSpan.FromMilliseconds(50),
        StallWarningInterval = TimeSpan.FromHours(1),
        TransientRetryDelay = TimeSpan.Zero  // eliminate the 30-second wait in unit tests
    };

    private void SetupValidatorAlwaysFails()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailingReport);
    }

    // The first pass succeeds, so the run reaches the cleanup and the final quality gate loop; every later pass fails.
    private void SetupValidatorPassesOnceThenFails()
    {
        var callCount = 0;
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult(++callCount == 1 ? PassingReport : FailingReport));
    }

    // Only the fix prompt ("Quality gates failed (attempt n/m)") gets this result; the cleanup and the failure
    // feedback calls keep the default success result.
    private void SetupFixAgentResult(AgentResult result)
    {
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed (attempt")),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(result);
    }

    private QualityGateContext BuildContext(PipelineConfiguration config) => new()
    {
        Run = _run,
        Config = config,
        AgentProvider = _mockAgent.Object,
        IssueOps = _mockIssueOps.Object,
        Callbacks = _mockCallbacks.Object,
        RepoProvider = _mockRepoProvider.Object,
        QualityGateConfigs = new[]
        {
            new QualityGateConfiguration
            {
                DisplayName = "Test QGC",
                CompilationCommand = "dotnet",
                CompilationArguments = new[] { "build" },
                TestCommand = "dotnet",
                TestArguments = new[] { "test" }
            }
        },
        Issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "99",
            Title = "Test Issue",
            Description = "Test issue description",
            Labels = new[] { "bug" }
        }
    };
}

/// <summary>
/// Tests for the catch block in RunPostRetryCleanupAndFinalizeAsync that handles
/// non-cancellation exceptions from the cleanup agent (issue #3706).
///
/// AC3 ("a test where ExecuteAgentAndRecordAsync throws directly verifies the returned
/// RetryDecision has ShouldContinue: false") cannot be satisfied without a production
/// seam change. The defensive catch in RunFixAgentIterationAsync (~L524-534) is
/// unreachable through the public API because ExecuteAgentAndRecordAsync is a static
/// method that absorbs all non-OCE exceptions and returns null — they never propagate
/// to the try block's catch clause in RunFixAgentIterationAsync.
///
/// The existing NullResultProviderFailure_ExceedingTransientCap_FinalizesAsDraft and
/// NullResultTransientCap_RetryCountRemainsZero tests exercise a DIFFERENT code path:
/// the null-result routes through ClassifyRetryOutcome(null) → RetryOutcome.TransientWait
/// → HandleTransientAsync, which returns ShouldContinue: TRUE — the exact opposite of
/// the defensive catch's ShouldContinue: false. Those tests do not cover the defensive
/// catch, and no existing test does. To cover AC3, a protected virtual wrapper around
/// the agent call in RunFixAgentIterationAsync would be needed (issue #3706 forbids
/// production file changes, so this remains an open gap).
/// </summary>
public class QualityGateExecutorCleanupCatchTests
{
    private readonly Mock<IQualityGateValidator> _mockValidator;
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<IRepositoryProvider> _mockRepoProvider;
    private readonly Mock<IPipelineRunHistoryService> _mockHistoryService;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly QualityGateExecutor _executor;

    private static readonly QualityGateReport FailingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build error CS1234" },
        Tests = new GateResult { GateName = "Tests", Passed = false, Details = "2 tests failed" }
    };

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "All tests passed" }
    };

    public QualityGateExecutorCleanupCatchTests()
    {
        _mockValidator = new Mock<IQualityGateValidator>();
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockRepoProvider = new Mock<IRepositoryProvider>();
        _mockHistoryService = new Mock<IPipelineRunHistoryService>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _run = new PipelineRun
        {
            RunId = "test-run-cleanup-catch",
            IssueIdentifier = "99",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-cleanup-catch-{Guid.NewGuid():N}")
        };

        _executor = new QualityGateExecutor(
            _mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            _mockHistoryService.Object);

        // Default callback setups — follow the pattern established in QualityGateExecutorRetryTests
        _mockCallbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RemoveAllAgentLabels(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockIssueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = false });
    }

    // ── AC1: Cleanup agent failure does not abort finalization ────────────────

    [Fact]
    public async Task CleanupAgentThrows_FinalQualityGateValidationIsStillCalled()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);

        // Unconditional throw: only one ExecuteAsync call occurs in this path (the cleanup
        // call). CollectFailureFeedbackAsync is never reached because FinalizeDraftPrAsync
        // is not called when both QG runs pass.
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException("simulated cleanup failure"));

        var config = CreateConfig(maxRetries: 0);

        // Act
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Assert: validator called at least twice — initial pass (which triggered
        // RunPostRetryCleanupAndFinalizeAsync) and the final QG run after cleanup.
        // A cleanup exception must not skip the final RunQualityGateValidationAsync call.
        // TODO: The ValidateAsync Setup and Verify below use 3 matchers and omit the
        // trailing optional reportEvent parameter (Action<PipelineRunEventReport>?).
        // This works because BuildContext does not set ReportPipelineRunEvent (null).
        // If a future change gives QualityGateContext a non-null ReportPipelineRunEvent,
        // the 3-matcher setup would silently stop matching (validator returns null, test
        // fails confusingly). Consider adding a 4th It.IsAny<Action<PipelineRunEventReport>?>()
        // matcher to match the file's established convention.
        _mockValidator.Verify(v => v.ValidateAsync(
            It.IsAny<WorkspacePath>(),
            It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
            It.IsAny<CancellationToken>()), Times.AtLeast(2));
    }

    // ── AC2: Cleanup agent failure logs Warning and records error in ChatHistory ─

    [Fact]
    public async Task CleanupAgentThrows_LogsWarningAndEnqueuesErrorInChatHistory()
    {
        const string errorMessage = "simulated cleanup failure";

        // TODO: 3-matcher ValidateAsync setup (omits optional reportEvent). See TODO in
        // CleanupAgentThrows_FinalQualityGateValidationIsStillCalled for details.
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException(errorMessage));

        var config = CreateConfig(maxRetries: 0);

        // Act
        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Assert logger Warning. The catch in RunPostRetryCleanupAndFinalizeAsync calls:
        //   _logger.Warning(ex, "Pipeline {RunId} cleanup agent call failed, ...", run.RunId)
        // RunId is a string → Serilog resolves to Warning<string>(Exception, string, string),
        // NOT the params object[] overload. Use typed positional It.IsAny<string>() matchers — see
        // QualityGateExecutorFeedbackTests.cs for the established pattern in this project.
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.Is<string>(m => m.Contains("cleanup agent call failed")),
            It.IsAny<string>()),  // {RunId}
            Times.AtLeastOnce);

        // Assert ChatHistory entry enqueued by the catch in RunPostRetryCleanupAndFinalizeAsync.
        _run.ChatHistory.Should().Contain(e =>
            e.Role == ChatRole.System && e.Content == $"Agent error during cleanup: {errorMessage}",
            "the cleanup exception message must appear in ChatHistory so the run record preserves the failure diagnostic");
    }

    // ── Fresh session for the cleanup agent (issue #4060) ────────────────────

    [Fact]
    public async Task Cleanup_RunsInFreshSession()
    {
        _run.CodegenSessionId = "codegen-session";
        var injectedSecrets = new Dictionary<string, string> { ["NUGET_KEY"] = "secret-value" };
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);
        var requests = CaptureAgentRequests();

        await _executor.ProceedToQualityGatesAsync(
            BuildContext(CreateConfig(maxRetries: 0)) with { InjectedSecrets = injectedSecrets },
            CancellationToken.None);

        var cleanupRequest = requests.Should().ContainSingle(r => r.Prompt == PromptBuilder.BuildCleanupPrompt()).Subject;
        cleanupRequest.UseResume.Should().BeFalse("the cleanup must not resume the main session");
        cleanupRequest.ResumeSessionId.Should().BeNull("the cleanup must not resume the codegen session");
        cleanupRequest.EnvironmentVariables.Should().BeEquivalentTo(injectedSecrets);
    }

    [Fact]
    public async Task Cleanup_AfterwardsGateRetry_ResumesCodegenSession()
    {
        _run.CodegenSessionId = "codegen-session";
        var validateCalls = 0;
        // First gate run passes (enters the cleanup path); the final gates after cleanup fail.
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++validateCalls == 1 ? PassingReport : FailingReport);
        var requests = CaptureAgentRequests();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 1)), CancellationToken.None);

        var retryRequest = requests.Should().Contain(r => r.Prompt.Contains("Quality gates failed (attempt")).Subject;
        retryRequest.ResumeSessionId.Should().Be("codegen-session");
        retryRequest.Prompt.Should().Contain(QualityGateExecutor.SeparateAgentRetryHint,
            "the cleanup ran in a separate session, so the resumed codegen session must be told");
    }

    // ── Light tier (issue #4068): the cleanup asks for it, the gate fix does not ──

    [Fact]
    public async Task Cleanup_AsksForLightTier()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);
        var requests = CaptureAgentRequests();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 0)), CancellationToken.None);

        var cleanupRequest = requests.Should().ContainSingle(r => r.Prompt == PromptBuilder.BuildCleanupPrompt()).Subject;
        cleanupRequest.UseLightTier.Should().BeTrue("the cleanup needs little judgement");
        cleanupRequest.AppliesLightTier.Should().BeTrue("the cleanup starts a fresh session, so the light tier applies");
    }

    [Fact]
    public async Task GateRetry_DoesNotAskForLightTier()
    {
        _run.CodegenSessionId = "codegen-session";
        var validateCalls = 0;
        // First gate run passes (enters the cleanup path); the final gates after cleanup fail and start the retry.
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => ++validateCalls == 1 ? PassingReport : FailingReport);
        var requests = CaptureAgentRequests();

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 1)), CancellationToken.None);

        var retryRequest = requests.Should().Contain(r => r.Prompt.Contains("Quality gates failed (attempt")).Subject;
        retryRequest.UseLightTier.Should().BeFalse("fixing a failed gate resumes the codegen session and needs full judgement");
        retryRequest.AppliesLightTier.Should().BeFalse();
    }

    private List<AgentRequest> CaptureAgentRequests()
    {
        var requests = new List<AgentRequest>();
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((req, _, _) => requests.Add(req))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = new List<string> { "Done." },
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });
        return requests;
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static PipelineConfiguration CreateConfig(int maxRetries) => new()
    {
        AgentTimeout = TimeSpan.FromMinutes(10),
        MaxRetries = maxRetries,
        StallPollInterval = TimeSpan.FromMilliseconds(50),
        StallWarningInterval = TimeSpan.FromHours(1),
        TransientRetryDelay = TimeSpan.Zero
    };

    private QualityGateContext BuildContext(PipelineConfiguration config) => new()
    {
        Run = _run,
        Config = config,
        AgentProvider = _mockAgent.Object,
        IssueOps = _mockIssueOps.Object,
        Callbacks = _mockCallbacks.Object,
        RepoProvider = _mockRepoProvider.Object,
        QualityGateConfigs = new[]
        {
            new QualityGateConfiguration
            {
                DisplayName = "Test QGC",
                CompilationCommand = "dotnet",
                CompilationArguments = new[] { "build" },
                TestCommand = "dotnet",
                TestArguments = new[] { "test" }
            }
        },
        Issue = new IssueDetail
        {
            IsAuthorVerified = true,
            Identifier = "99",
            Title = "Test Issue",
            Description = "Test issue description",
            Labels = new[] { "bug" }
        }
    };
}
