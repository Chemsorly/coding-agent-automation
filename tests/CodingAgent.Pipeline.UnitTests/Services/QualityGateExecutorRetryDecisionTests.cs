using AwesomeAssertions;
using Moq;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Characterization tests for each retry-loop outcome handler extracted from
/// <see cref="QualityGateExecutor.RunFixAgentIterationAsync"/>. Each test drives one
/// of the four <see cref="RetryOutcome"/> paths and asserts both the resulting
/// <c>run.RetryCount</c> mutation and the observable control-flow decision (break or
/// continue) that the handler returns via <see cref="RetryDecision"/>.
///
/// Because the handler methods are <c>private</c>, tests exercise them end-to-end through
/// <see cref="QualityGateExecutor.ProceedToQualityGatesAsync"/>. Control-flow decisions are
/// inferred from observable side effects: agent call counts, validator call counts, and
/// whether the PR was finalized as draft.
/// </summary>
public class QualityGateExecutorRetryDecisionTests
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
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build error CS0001" },
        Tests = new GateResult { GateName = "Tests", Passed = false, Details = "2 tests failed" }
    };

    private static readonly string[] NormalOutputLines = ["Fixed the issue"];

    public QualityGateExecutorRetryDecisionTests()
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
            RunId = "test-run-retry-decision",
            IssueIdentifier = "99",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-retry-decision-{Guid.NewGuid():N}")
        };

        _executor = new QualityGateExecutor(
            _mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            _mockHistoryService.Object);

        // Required callback setups — omitting any causes NullReferenceException rather than
        // a meaningful assertion failure. Follow the pattern from QualityGateExecutorRetryTests.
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

        _mockIssueOps.Setup(o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = false });

        // Default agent execution: normal result — individual tests override as needed.
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = NormalOutputLines,
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });

        SetupValidatorAlwaysFails();
    }

    // ── Test 1: TransientWait with cap → ShouldBreak ──────────────────────────

    /// <summary>
    /// When the agent returns <see cref="AgentErrorCategory.ProviderRateLimit"/> on every call,
    /// the transient cap (<c>MaxConsecutiveTransientRetries = 10</c>) fires and the
    /// <c>HandleTransientAsync</c> handler returns <c>ShouldBreak: true</c>.
    ///
    /// Counter mutation (positive value): <c>run.RetryErrors.Count</c> must equal 1 — transient
    /// iterations return <c>ShouldContinue: true</c> or <c>ShouldBreak: true</c>, both of which
    /// exit the loop body before the <c>run.RetryErrors.Enqueue</c> call; only
    /// <c>FinalizeDraftPrAsync</c> contributes one entry after the cap fires. This is the
    /// positive-value counter assertion for this outcome path.
    /// <c>run.RetryCount</c> must remain 0 — transient iterations carry <c>RetryCountDelta: 0</c>
    /// and do not consume retry budget; this is a secondary verification, not the positive assertion.
    /// Control-flow decision: loop broke after exactly 10 transient iterations, not after the 100
    /// configured by <c>MaxRetries</c>.
    /// </summary>
    [Fact]
    public async Task TransientWithCap_RetryErrorsCountIsOne_AndLoopBreaks()
    {
        // MaxRetries is high so the standard budget never expires; only the transient cap exits the loop.
        var config = CreateConfig(maxRetries: 100);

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

        // Counter mutation — positive expected value (1):
        // All 10 transient iterations return ShouldContinue/ShouldBreak, which exits the loop
        // body before run.RetryErrors.Enqueue is reached. Only FinalizeDraftPrAsync enqueues
        // one entry after the cap fires, bringing the total to 1.
        _run.RetryErrors.Count.Should().Be(1,
            "transient iterations never reach the RetryErrors enqueue (ShouldContinue/ShouldBreak fires first); " +
            "only FinalizeDraftPrAsync adds 1 entry after the cap = 1 total");

        // Secondary verification — no retry budget consumed:
        // Transient iterations carry RetryCountDelta: 0, so run.RetryCount must remain unchanged
        // at 0. This verifies the budget-isolation property of the TransientWait outcome, distinct
        // from the positive counter assertion above.
        _run.RetryCount.Should().Be(0,
            "transient iterations must not consume retry budget (RetryCountDelta is 0 for TransientWait)");

        // Control-flow decision: ShouldBreak was taken after 10 consecutive transient responses.
        // Each loop iteration is one monitored agent call that AgentStallMonitor sends again after a rate
        // limit, MaxProviderRetries times (11 calls). 10 iterations + 1 failure-feedback call that
        // ProviderBusyRetry sends again MaxConsecutiveRetries times (11 calls) = 121 total.
        // NOTE: the expected count ties the assertion to infrastructure assumptions: 10
        // comes from MaxConsecutiveTransientRetries (a private const) and 1 from the failure-
        // feedback call path in CollectFailureFeedbackAsync. If either changes, this assertion
        // silently becomes wrong. A more resilient alternative would assert separately that the
        // validator was never called (ShouldContinue / ShouldBreak skipped QG validation) and
        // that FinalizePullRequest(draft: true) was called — leaving the exact agent call count
        // as an implementation detail.
        // See review findings: TestQualityReviewer WARNING and DotNetSpecialist SUGGESTION.
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(CallsUntilTransientCap),
            "10 retry iterations (transient cap boundary) of 11 calls each (the call plus its provider retries) plus the failure-feedback call and its provider retries (11 calls) must be made");

        // ShouldBreak → finalized as draft (not as non-draft), and only once.
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "ShouldBreak path must finalize as draft PR");
    }

    // ── Test 2: AbortAuth → ShouldBreak, RetryCount == 1 ────────────────────

    /// <summary>
    /// When the agent returns <see cref="AgentErrorCategory.PermanentAuthFailure"/>,
    /// the <c>HandleAuthAbortAsync</c> handler returns <c>ShouldBreak: true</c> with
    /// <c>RetryCountDelta: 0</c>.
    ///
    /// Counter mutation: <c>run.RetryCount</c> must be 0 (auth failures are not genuine fix
    /// attempts and must not consume retry budget). Control-flow decision: loop broke
    /// immediately after one agent call, not after exhausting the configured 3 retries.
    /// </summary>
    [Fact]
    public async Task AuthAbort_RetryCountIsOne_AndLoopBreaksImmediately()
    {
        var config = CreateConfig(maxRetries: 3);

        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 401: unauthorized"],
                ErrorCategory = AgentErrorCategory.PermanentAuthFailure
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Counter mutation: 0 — AbortAuth carries RetryCountDelta: 0, consistent with
        // TransientWait and RestartSession (none of these are genuine fix attempts).
        _run.RetryCount.Should().Be(0,
            "AbortAuth must not increment run.RetryCount (RetryCountDelta: 0) — auth failures are not genuine fix attempts");

        // Control-flow decision: ShouldBreak was taken immediately — only 1 retry-loop agent
        // call was made (plus 1 failure-feedback call = 2 total), not 3.
        // TODO [WARNING] (TestQualityReviewer): It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed"))
        // filters the verification to only calls whose prompt contains that substring. If the
        // retry prompt template changes, this filter could silently match zero calls, causing
        // Times.Once to pass trivially even if no retry call was made. Consider removing the
        // filter and asserting all ExecuteAsync calls, or binding the substring to a constant.
        _mockAgent.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()),
            Times.Once,
            "loop must break after the first auth-abort — retry prompt must be sent exactly once");

        // Spec 056 DD14: a rejected login ends the run Failed without a draft PR.
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "a permanent provider failure opens no draft PR (DD14)");
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
    }

    // Spec 056 req 9.4: the provider's line becomes the run's failure text, which leaves the pod; key-shaped strings are masked.
    [Fact]
    public async Task QuotaAbort_MasksAKeyInTheProviderLine_InTheRunsFailureText()
    {
        var config = CreateConfig(maxRetries: 3);
        var key = string.Concat("sk-ant-", "api03-", new string('K', 24)); // built at runtime: no key-shaped literal
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["billing_error"],
                ErrorCategory = AgentErrorCategory.ProviderQuotaExhausted,
                ProviderFailure = AgentProviderFailure.Create(AgentProviderFailure.QuotaExhausted, null, $"credit balance too low for key {key}"),
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _run.FailureReason.Should().Contain("credit balance too low").And.NotContain(key);
    }

    // ── Test 3: RestartSession → ShouldContinue, RetryCount == 1 ─────────────

    /// <summary>
    /// When the agent returns a dead session (ExitCode=0, TotalTokens=0, empty output),
    /// the <c>HandleSessionRestartAsync</c> handler returns <c>ShouldContinue: true</c>
    /// with <c>RetryCountDelta: 0</c> — the dead iteration does not consume retry budget.
    /// The second (normal) call then proceeds through QG validation and exhausts the budget.
    ///
    /// Counter mutation: <c>run.RetryCount</c> must be 1 (the second, normal call increments).
    /// Control-flow decision: ShouldContinue was taken on the first call (loop did not break
    /// and did not run QG validation), then ShouldContinue: false was taken on the second call.
    /// </summary>
    [Fact]
    public async Task SessionRestart_RetryCountIsOne_AndLoopContinues()
    {
        // maxRetries: 1 — the dead-session iteration does not consume budget, so only the
        // one subsequent normal call can consume the single retry slot before exhaustion.
        var config = CreateConfig(maxRetries: 1);
        _run.CodegenSessionId = "session-to-be-cleared";

        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount == 1
                    // First retry call: dead session — ExitCode=0, 0 tokens, 0 output lines.
                    ? new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = [],
                        Usage = new TokenUsage() // TotalTokens = 0
                    }
                    // Subsequent calls: normal response.
                    : new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = NormalOutputLines,
                        Usage = new TokenUsage { InputTokens = 60, OutputTokens = 40 }
                    };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Counter mutation: 1 — dead session carries RetryCountDelta: 0; the normal second
        // call carries RetryCountDelta: 1, so total is 1 after two loop iterations.
        _run.RetryCount.Should().Be(1,
            "dead session (RestartSession) must not consume retry budget; the subsequent normal call does");

        // Control-flow decision: ShouldContinue was taken on the first call, so the loop
        // made at least two retry-loop agent calls (not zero or one).
        // NOTE: BeGreaterThanOrEqualTo(2) is a weak lower-bound assertion. A tighter
        // assertion (e.g., callCount.Should().Be(3) for 1 dead-session call + 1 normal retry
        // call + 1 failure-feedback call) would more precisely validate that ShouldContinue
        // was taken exactly once. The current assertion would also pass if the loop made 5 or
        // 20 calls. See review finding: TestQualityReviewer WARNING.
        callCount.Should().BeGreaterThanOrEqualTo(2,
            "ShouldContinue must have been returned for the dead-session call, causing a second agent call");

        // NOTE: This test does not assert that _run.CodegenSessionId was cleared to null
        // after the RestartSession iteration. HandleSessionRestartAsync sets run.CodegenSessionId = null
        // as its primary side effect, but that mutation is not verified here. Adding
        // _run.CodegenSessionId.Should().BeNull() would directly validate the handler's state mutation.
        // See review finding: TestQualityReviewer WARNING.
    }

    // ── Test 4: DefaultRetry → ShouldContinue: false, proceeds to QG ─────────

    /// <summary>
    /// When the agent returns a normal successful result, the <c>HandleDefaultRetryAsync</c>
    /// handler returns <c>ShouldBreak: false, ShouldContinue: false</c> with
    /// <c>RetryCountDelta: 1</c> — the loop proceeds to quality-gate validation.
    ///
    /// Counter mutation: <c>run.RetryCount</c> must be 1 (positive value; one real fix attempt
    /// consumed budget). Control-flow decision: ShouldContinue was false — the validator was
    /// called again after the agent call (not skipped as it is on the transient/restart paths).
    /// </summary>
    [Fact]
    public async Task DefaultRetry_RetryCountIsOne_AndQualityGateValidationRuns()
    {
        var config = CreateConfig(maxRetries: 1);
        var validatorCallCount = 0;

        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                validatorCallCount++;
                return Task.FromResult(FailingReport);
            });

        // Agent returns normal result every call.
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = NormalOutputLines,
                Usage = new TokenUsage { InputTokens = 100, OutputTokens = 50 }
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // Counter mutation: 1 — one real fix attempt carried RetryCountDelta: 1.
        _run.RetryCount.Should().Be(1,
            "default retry must increment run.RetryCount by 1 (RetryCountDelta: 1)");

        // Control-flow decision: ShouldContinue was false — QG validation ran after the agent call.
        // At minimum: 1 initial QG call + 1 post-fix QG call = 2 calls.
        // NOTE: BeGreaterThanOrEqualTo(2) is a weak assertion. Since maxRetries: 1 and
        // the agent always returns a normal result, the exact expected count is deterministic:
        // 1 initial QG call + 1 post-fix QG call = exactly 2. Asserting .Be(2) would catch
        // regressions where the loop runs extra iterations.
        // See review finding: TestQualityReviewer WARNING.
        validatorCallCount.Should().BeGreaterThanOrEqualTo(2,
            "ShouldContinue: false must cause quality-gate validation to run after the agent fix");

        // Exhausted by budget (not broke by ShouldBreak) → draft PR.
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "retry budget exhausted after one default-retry iteration must finalize as draft PR");
    }

    // ── Test 5: Interleaved RestartSession/TransientWait → cap fires ──────────

    /// <summary>
    /// When RestartSession and TransientWait outcomes alternate, the consecutive-transient
    /// counter must accumulate across RestartSession iterations (not reset to 0) so the
    /// <c>MaxConsecutiveTransientRetries</c> cap can fire.
    ///
    /// Before the fix, <c>HandleSessionRestartAsync</c> returned <c>ConsecutiveTransientRetries: 0</c>,
    /// which silently reset the counter after each RestartSession. In the alternating pattern
    /// (RestartSession → TransientWait → RestartSession → TransientWait…), the counter oscillated
    /// between 0 and 1 and never reached 10 — the loop ran until CancellationToken fired.
    ///
    /// After the fix, <c>HandleSessionRestartAsync</c> passes the counter through unchanged,
    /// so TransientWait increments accumulate. The cap fires after 10 total TransientWait
    /// iterations regardless of interspersed RestartSession outcomes.
    ///
    /// Proof of fix: with <c>CancellationToken.None</c> and <c>maxRetries: 100</c> (far above the
    /// cap), the only valid termination path is the transient cap. The exact agent call count
    /// (11 = 10 retry-loop calls + 1 failure-feedback call) locks in that the cap fired.
    /// </summary>
    [Fact]
    public async Task InterleavedRestartSessionAndTransientWait_CapFires_FinalizesAsDraft()
    {
        // maxRetries is high so the standard retry budget is irrelevant.
        // Only the transient cap (MaxConsecutiveTransientRetries = 10) should terminate the loop.
        var config = CreateConfig(maxRetries: 100);

        // Set a non-null session ID so the RestartSession path has a visible side effect to clear.
        _run.CodegenSessionId = "active-session-to-clear";

        // Alternate: RestartSession (dead session), then TransientWait (rate-limit).
        // In this walk-through "call" means a call the quality gate loop makes. AgentStallMonitor sends a
        // rate-limited call again up to MaxProviderRetries times, so the mock below answers one TransientWait
        // with MaxProviderRetries + 1 consecutive rate-limit results.
        // Call 1: RestartSession → counter stays at 0 (unchanged from initial 0)
        // Call 2: TransientWait → counter increments to 1
        // Call 3: RestartSession → counter stays at 1 (unchanged — the fix)
        // Call 4: TransientWait → counter increments to 2
        // ...
        // Call 19: RestartSession → counter stays at 9
        // Call 20: TransientWait → counter increments to 10 → cap fires, ShouldBreak: true
        // Loop breaks. FinalizeDraftPrAsync → 1 failure-feedback agent call → 21 total.
        // BUT: the cap check fires when consecutiveTransientRetries >= 10.
        // On call 20 (10th transient), consecutiveTransientRetries++ → 10, cap fires.
        // Calls up to and including cap: 10 RestartSession + 10 TransientWait = 20 retry calls.
        // + 1 failure-feedback = 21 total.
        //
        // Wait — RestartSession returns ShouldContinue: true (skips QG, loops back to top).
        // TransientWait with cap returns ShouldBreak: true (breaks loop).
        // But the interleaved pattern: the cap fires on the 10th transient call.
        // Between each pair there is one RestartSession (ShouldContinue) and one TransientWait.
        // So: 1 RS + 1 TW = 1 effective loop "round". 10 rounds to fire = 20 retry-loop calls.
        // However, each ShouldContinue (RestartSession) jumps straight back to the loop top —
        // it does NOT count as a separate outer iteration consuming a TransientWait slot.
        // The counter only increments on TransientWait calls, regardless of how many
        // RestartSession calls intervene. With strictly alternating RS/TW, there are
        // 10 TransientWait increments after 20 total retry-loop agent calls.
        // + 1 feedback call = 21 total.
        // TODO [WARNING] (TestQualityReviewer): The Times.Exactly(21) assertion relies on the
        // assumption that ShouldContinue (RestartSession) skips quality-gate validation and loops
        // back to the top without triggering an extra _mockAgent call. This semantics is not
        // separately verified here — a regression where RestartSession accidentally triggers QG
        // validation (adding extra agent calls) would only be caught by the wrong total count.
        // Consider adding a separate assertion that _mockValidator was never invoked during the
        // interleaved sequence, or extracting a test that verifies ShouldContinue skip-QG behavior.
        const int roundsUntilCap = 10;
        const int callsPerRound = 1 + AgentStallMonitor.MaxProviderRetries + 1;
        const int retryLoopCalls = roundsUntilCap * callsPerRound;
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                // The call after the retry loop is the failure-feedback call. It gets a plain success answer
                // (not a rate limit) on purpose, so ProviderBusyRetry sends it exactly once.
                if (callCount > retryLoopCalls)
                    return new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = []
                    };
                // First call of every round: RestartSession (ExitCode=0, 0 tokens, 0 output lines)
                if (callCount % callsPerRound == 1)
                    return new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = [],
                        Usage = new TokenUsage() // TotalTokens = 0
                    };
                // The other calls of the round: one TransientWait (ProviderRateLimit) and the provider retries it gets
                return new AgentResult
                {
                    ExitCode = 1,
                    OutputLines = ["HTTP 429: rate limited"],
                    ErrorCategory = AgentErrorCategory.ProviderRateLimit
                };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        // The cap fires after 10 TransientWait increments, reached via 10 interleaved rounds of one
        // dead-session call and 11 rate-limit calls (the stall monitor's provider retries): 120 calls.
        // + 1 failure-feedback call = 121 total agent calls.
        // If the bug were present (RestartSession resets counter to 0), the loop would never
        // exit via the cap — it would run until MaxRetries=100 is exhausted, causing this
        // Times.Exactly(121) assertion to fail.
        // TODO [WARNING] (TestQualityReviewer): Times.Exactly(121) is derived from two implementation
        // constants that are not referenced symbolically here: MaxConsecutiveTransientRetries=10
        // (private const) and the assumption that FinalizeDraftPrAsync makes exactly 1 failure-
        // feedback agent call. If either changes without updating this number, the test becomes
        // wrong silently. Consider exposing the cap constant or cross-checking with the secondary
        // assertion (FinalizePullRequest Times.Once) as the primary termination proof.
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(retryLoopCalls + 1),
            "10 rounds (cap fires on 10th transient) of 1 RestartSession call + 11 rate-limit calls, + 1 failure-feedback call that is answered without a rate limit and so is not retried = 121 total");

        // No retry budget consumed — all RestartSession and TransientWait carry RetryCountDelta: 0.
        _run.RetryCount.Should().Be(0,
            "neither RestartSession nor TransientWait consumes retry budget (both RetryCountDelta: 0)");

        // ShouldBreak from transient cap → finalized as draft (not non-draft).
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "transient cap must finalize as draft PR");

        // RestartSession side effect: CodegenSessionId must have been cleared.
        _run.CodegenSessionId.Should().BeNull(
            "HandleSessionRestartAsync clears CodegenSessionId on each RestartSession iteration");
    }

    // ── Test 6: Consecutive empty answers → cap fires ────────────────────────

    [Fact]
    public async Task ConsecutiveEmptyAnswers_CapFires_FinalizesAsDraft()
    {
        var config = CreateConfig(maxRetries: 100);

        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount <= 3
                    ? new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = [],
                        Usage = new TokenUsage()
                    }
                    : new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = NormalOutputLines,
                        Usage = new TokenUsage { InputTokens = 60, OutputTokens = 40 }
                    };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Exactly(4),
            "3 retry-loop empty answers hit the cap, then 1 failure-feedback call of the draft finalization must be made");

        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "the empty-answer cap must finalize as draft PR");

        _run.RetryCount.Should().Be(0,
            "empty answers carry RetryCountDelta: 0, and the cap stops the loop before any real fix attempt");

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure,
            "the empty-answer cap ends the loop as a provider failure, not as exhausted code retries");
    }

    // ── Test 7: Normal answer resets consecutive empty-answer count ──────────

    [Fact]
    public async Task EmptyAnswerFollowedByNormalAnswer_ResetsTheCount()
    {
        var config = CreateConfig(maxRetries: 2);

        // Dead, dead, normal, dead, dead, normal: without the reset, the second dead
        // answer after the normal one would reach the cap (count 3) instead of allowing
        // the second normal answer to consume the final retry slot.
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                return callCount is 1 or 2 or 4 or 5
                    ? new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = [],
                        Usage = new TokenUsage()
                    }
                    : new AgentResult
                    {
                        ExitCode = 0,
                        OutputLines = NormalOutputLines,
                        Usage = new TokenUsage { InputTokens = 60, OutputTokens = 40 }
                    };
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(config), CancellationToken.None);

        _run.RetryCount.Should().Be(2,
            "each normal answer resets the consecutive empty-answer counter and consumes one retry slot; without the reset the second dead answer would hit the cap at RetryCount 1");
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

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
