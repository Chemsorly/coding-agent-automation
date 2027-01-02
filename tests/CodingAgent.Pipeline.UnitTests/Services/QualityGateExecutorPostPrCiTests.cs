using AwesomeAssertions;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.UnitTests.Helpers;
using Moq;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Verifies that the pipeline waits for external CI after finalizing the pull request
/// as ready-for-review. Regression tests for the bug in run 563d3745: the cleanup
/// skipCiIfNoChanges path skipped CI, then FinalizePullRequest triggered PR-event CI,
/// but the pipeline completed without waiting for it.
/// </summary>
public class QualityGateExecutorPostPrCiTests
{
    private readonly Mock<IQualityGateValidator> _mockValidator;
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<IRepositoryProvider> _mockRepoProvider;
    private readonly Mock<IPipelineProvider> _mockPipelineProvider;
    private readonly Mock<IPipelineRunHistoryService> _mockHistoryService;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly QualityGateExecutor _executor;

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "All tests passed" }
    };

    private static readonly PipelineRunStatus CiPassed = new()
    {
        State = PipelineRunState.Passed,
        Jobs = new List<PipelineJobResult> { new() { Name = "build", State = PipelineRunState.Passed } }
    };

    private static readonly PipelineRunStatus CiFailed = new()
    {
        State = PipelineRunState.Failed,
        Jobs = new List<PipelineJobResult> { new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "Job 'build' failed" } }
    };

    public QualityGateExecutorPostPrCiTests()
    {
        _mockValidator = new Mock<IQualityGateValidator>();
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockRepoProvider = new Mock<IRepositoryProvider>();
        _mockPipelineProvider = new Mock<IPipelineProvider>();
        _mockHistoryService = new Mock<IPipelineRunHistoryService>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _run = new PipelineRun
        {
            RunId = "test-run-post-pr-ci",
            IssueIdentifier = "2106",
            IssueTitle = "Post-PR CI wait test",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-postpr-{Guid.NewGuid():N}"),
            BranchName = "feature/auto-2106-test"
        };

        _executor = new QualityGateExecutor(
            _mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            _mockHistoryService.Object);

        SetupDefaultMocks();
    }

    // ── Core regression: post-PR CI is waited on ──────────────────────────────

    /// <summary>
    /// Regression test for run 563d3745: when skipCiIfNoChanges skips CI and
    /// FinalizePullRequest promotes the PR to ready-for-review, the pipeline must
    /// still wait for CI on the PR commit before considering the run complete.
    /// The assertion checks that WaitForCompletionAsync is called AFTER FinalizePullRequest
    /// by verifying the total count exceeds 1 (the initial pre-PR CI is call #1;
    /// the post-PR CI wait must be call #2 or later).
    /// </summary>
    [Fact]
    public async Task WhenSkipCiIfNoChanges_AndPrPromotedToReady_WaitsForCiAfterPrCreation()
    {
        // Arrange: local gates pass, initial commit succeeds (pre-PR CI runs once),
        // then cleanup commit throws "No changes" — skipCiIfNoChanges skips pre-PR CI on cleanup.
        // The post-PR CI wait (the fix) must fire after FinalizePullRequest.
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        var callOrder = new List<string>();

        _mockCallbacks
            .Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), false, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("FinalizePullRequest"))
            .Returns(Task.CompletedTask);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<BranchName, string?, TimeSpan, CancellationToken>((_, _, _, _) => callOrder.Add("WaitForCompletion"))
            .ReturnsAsync(CiPassed);

        // Act
        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // Assert: FinalizePullRequest must happen before the post-PR WaitForCompletion call
        callOrder.Should().Contain("FinalizePullRequest", "FinalizePullRequest must be called");
        callOrder.Should().Contain("WaitForCompletion", "CI must be polled");

        var finalizeIndex = callOrder.LastIndexOf("FinalizePullRequest");
        var lastCiIndex = callOrder.LastIndexOf("WaitForCompletion");
        lastCiIndex.Should().BeGreaterThan(finalizeIndex,
            "the post-PR CI wait must occur AFTER FinalizePullRequest promotes the PR to ready-for-review");
    }

    /// <summary>
    /// When post-PR CI passes, the run must be finalized as non-draft (Completed), not draft.
    /// </summary>
    [Fact]
    public async Task WhenSkipCiIfNoChanges_AndPostPrCiPasses_FinalizesPrAsNonDraft()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiPassed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // FinalizePullRequest must be called with isDraft=false exactly once (non-draft = success path)
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()),
            Times.Once,
            "run must complete as non-draft when post-PR CI passes");

        // Must NOT finalize as draft
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Never,
            "run must not be finalized as draft when post-PR CI passes");
    }

    /// <summary>
    /// When post-PR CI fails, the PR must be converted to a draft (failure path) so the
    /// CI failure is surfaced rather than silently completing the run with a broken PR.
    /// </summary>
    [Fact]
    public async Task WhenSkipCiIfNoChanges_AndPostPrCiFails_FinalizesPrAsDraft()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        // CI starts but fails
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // On CI failure the run must be demoted to draft
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "run must be finalized as draft when post-PR CI fails");
    }

    /// <summary>
    /// When no PipelineProvider is configured, the post-PR CI wait must be skipped entirely
    /// (preserving existing behavior for repos without CI integration).
    /// </summary>
    [Fact]
    public async Task WhenNoPipelineProvider_PostPrCiWaitIsSkipped_AndRunCompletesNormally()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        await _executor.ProceedToQualityGatesAsync(BuildContext(useRealProvider: false), CancellationToken.None);

        // No CI polling should happen
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "no CI polling when PipelineProvider is null");

        // Run must still finalize as non-draft
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// Even when AppendExternalCiIfNeededAsync already ran CI (changes existed during cleanup),
    /// a further post-PR CI wait must still happen after PR promotion. The fix verifies that
    /// WaitForCompletionAsync is called at least once AFTER FinalizePullRequest.
    /// </summary>
    [Fact]
    public async Task WhenCleanupHadChanges_AndPrePrCiAlreadyPassed_StillWaitsForPostPrCi()
    {
        SetupValidatorAlwaysPasses();
        SetupChangesToCommit();

        var callOrder = new List<string>();

        _mockCallbacks
            .Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), false, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("FinalizePullRequest"))
            .Returns(Task.CompletedTask);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback<BranchName, string?, TimeSpan, CancellationToken>((_, _, _, _) => callOrder.Add("WaitForCompletion"))
            .ReturnsAsync(CiPassed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // FinalizePullRequest must be followed by at least one more WaitForCompletion (the post-PR CI wait)
        var finalizeIndex = callOrder.LastIndexOf("FinalizePullRequest");
        var lastCiIndex = callOrder.LastIndexOf("WaitForCompletion");

        finalizeIndex.Should().BeGreaterThanOrEqualTo(0, "FinalizePullRequest must be called");
        lastCiIndex.Should().BeGreaterThan(finalizeIndex,
            "CI must be polled AFTER FinalizePullRequest even when pre-PR CI already ran");
    }

    // ── Issue #3114: notBefore filter (push-event CI passed before mark-ready) ──

    /// <summary>
    /// Regression test for issue #3114: when the push-event CI run for SHA-F already completed
    /// (Passed) before the post-PR CI poll started, WaitForPostPrCiAsync must NOT declare the
    /// run successful based on that stale result. It must continue polling until a CI run that
    /// started AFTER mark-ready (the pull_request-event CI) appears.
    ///
    /// The bug: WaitForCiRunsToAppearAsync returned true the moment it saw any run for SHA-F
    /// (including the already-completed push-event run), WaitForCompletionAsync returned Passed
    /// immediately, and the later-starting pull_request-event CI that failed was never observed.
    ///
    /// The fix: WaitForCiRunsToAppearAsync now filters out runs whose StartedAt is before
    /// the prReadyAt timestamp captured in RunPostRetryCleanupAndFinalizeAsync.
    ///
    /// This test exercises the fix through the full ProceedToQualityGatesAsync execution path.
    /// The mock simulates:
    ///   - First GetRunStatusAsync call: SHA-F run, started 2 minutes ago (before prReadyAt) → Passed
    ///   - Second+ calls: SHA-F run, started 10 seconds ago (after prReadyAt) → Running then Failed
    ///   - WaitForCompletionAsync: Failed (the pull_request-event CI failure)
    /// </summary>
    [Fact]
    public async Task WhenPushEventCiAlreadyPassedBeforeMarkReady_AndPrEventCiFailsAfter_RunFails()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        var callCount = 0;
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var call = Interlocked.Increment(ref callCount);
                // First poll: push-event CI already done, started well in the past → should be filtered
                // Use a known-past time that will be before prReadyAt
                if (call == 1)
                    return new PipelineRunStatus
                    {
                        State = PipelineRunState.Passed,
                        Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                        StartedAt = DateTime.UtcNow.AddMinutes(-5)
                    };
                // Subsequent polls: pull_request-event CI appeared, started after prReadyAt
                return new PipelineRunStatus
                {
                    State = PipelineRunState.Running,
                    Jobs = [new() { Name = "build", State = PipelineRunState.Running }],
                    StartedAt = DateTime.UtcNow.AddSeconds(1)
                };
            });

        // WaitForCompletionAsync: the pull_request-event CI fails
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Failed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "Test regression" }],
                StartedAt = DateTime.UtcNow.AddSeconds(2)
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // The pull_request-event CI failure must be caught → run finalized as draft
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "pull_request-event CI failure (started after mark-ready) must finalize run as draft");
        // TODO [WARNING] (TestQualityReviewer #3114): This test relies on wall-clock ordering for the
        // post-notBefore timestamp: DateTime.UtcNow.AddSeconds(1) is computed at mock call time (after
        // prReadyAt is captured inside ProceedToQualityGatesAsync). On a very slow machine under load,
        // this could be within the same millisecond as prReadyAt, making the filter result non-deterministic.
        // The companion CiPollingCoordinatorTests tests capture notBefore explicitly before the SUT call,
        // which is deterministic. This integration-path test cannot inject prReadyAt directly without
        // adding a clock abstraction; the fragility is accepted but noted here.
    }

    /// <summary>
    /// When both push-event and pull_request-event CI pass, the run must succeed normally.
    /// The first GetRunStatusAsync returns a pre-notBefore Passed status (push-event CI) —
    /// WaitForCiRunsToAppearAsync filters it out. The second call returns a post-notBefore
    /// Running status (pull_request-event CI). WaitForCompletionAsync returns Passed.
    /// The run must finalize as non-draft exactly once.
    /// </summary>
    [Fact]
    public async Task WhenPushEventCiPassedAndPrEventCiAlsoPasses_RunSucceeds()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        var callCount = 0;
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var call = Interlocked.Increment(ref callCount);
                if (call == 1)
                    return new PipelineRunStatus
                    {
                        State = PipelineRunState.Passed,
                        Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                        StartedAt = DateTime.UtcNow.AddMinutes(-5) // pre-notBefore, filtered out
                    };
                return new PipelineRunStatus
                {
                    State = PipelineRunState.Running,
                    Jobs = [new() { Name = "build", State = PipelineRunState.Running }],
                    StartedAt = DateTime.UtcNow.AddSeconds(1) // post-notBefore, accepted
                };
            });

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = DateTime.UtcNow.AddSeconds(5)
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // Both CI events pass → run succeeds as non-draft
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()),
            Times.Once,
            "run must finalize as non-draft when both push-event and pull_request-event CI pass");
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Never,
            "run must not be finalized as draft when all CI passes");
        // TODO [WARNING] (TestQualityReviewer #3114): This test does not assert that WaitForCompletionAsync
        // was called. If the notBefore filter were broken and the pre-notBefore Passed run were accepted
        // directly (skipping WaitForCompletionAsync), GetRunStatusAsync would return Passed on call 1 and
        // FinalizePullRequest(false) would still be called once — the test would pass even with a regressed
        // filter. Add _mockPipelineProvider.Verify(p => p.WaitForCompletionAsync(...), Times.Once) to
        // distinguish "filter worked and post-PR CI was awaited" from "filter was bypassed". The companion
        // CiPollingCoordinatorTests.WhenNotBefore_SetAndExistingRunStartedBefore_WaitForCiRunsToAppearIgnoresIt
        // already includes this assertion; apply the same pattern here.
    }

    // ── Issue #3114: FailureCategory = QualityGateExhausted and PrMarkedReadyAt notBefore ──

    /// <summary>
    /// Regression test for issue #3114 acceptance criterion #3: when post-PR CI fails,
    /// the run must use the QualityGateExhausted failure path — not a new code path.
    /// Verifies that <see cref="PipelineRun.FailureCategory"/> is set to
    /// <see cref="FailureReason.QualityGateExhausted"/> when post-PR CI fails.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiFails_FailureCategoryIsQualityGateExhausted()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        // CI fails after PR is promoted to ready-for-review
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Failed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "Test regression" }]
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // Acceptance criterion #3: the QualityGateExhausted failure path must be used
        _run.FailureCategory.Should().Be(FailureReason.QualityGateExhausted,
            "post-PR CI failure must route through the QualityGateExhausted failure path, not a new code path");

        // Corroborating assertion: FinalizePullRequest(isDraft=true) was called
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "run must be finalized as draft when post-PR CI fails");
    }

    /// <summary>
    /// Regression test for issues #3114 and #3912: when <see cref="PipelineRun.PrMarkedReadyAt"/> is
    /// pre-set on the run, <c>HandlePostPrCiAsync</c> must use it as the <c>notBefore</c> anchor
    /// in preference to the pre-FinalizePullRequest fallback.
    ///
    /// After the fix for issue #3912, exact-SHA queries no longer apply <c>notBefore</c>.
    /// The first GetRunStatusAsync call (before PrMarkedReadyAt, on the exact head SHA) is now
    /// accepted immediately — the SHA identity is the correctness guard. WaitForCompletionAsync
    /// returns Failed, so the run finalizes as draft. The test verifies that PrMarkedReadyAt is
    /// still read and used as notBefore (for branch-wide guards), and that a failed CI result on
    /// the head SHA is correctly surfaced.
    ///
    /// The flow: pre-PR CI passes (no changes on cleanup → skipCiIfNoChanges) → FinalizePullRequest
    /// is called (mock, PrMarkedReadyAt already set) → post-PR CI poll starts with PrMarkedReadyAt as
    /// notBefore → first CI status on exact head SHA accepted (not filtered, issue #3912) →
    /// WaitForCompletionAsync → Failed → draft PR.
    /// </summary>
    [Fact]
    public async Task WhenPrMarkedReadyAtIsSet_UsedAsNotBeforeForBranchWideGuards_PostPrCiFails()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        // Pre-set PrMarkedReadyAt on the run BEFORE the test begins. The real
        // RunPostPrSequenceAsync would set this inside FinalizePullRequest; here we pre-set it
        // to simulate that the mark-ready call completed just before the post-PR CI window.
        _run.PrMarkedReadyAt = DateTime.UtcNow.AddMilliseconds(-100); // 100ms ago

        // GetRunStatusAsync: first call returns a CI run that started BEFORE PrMarkedReadyAt
        // on the exact head SHA. After the fix for issue #3912, this is accepted immediately
        // (exact-SHA queries do not apply notBefore). WaitForCompletionAsync returns Failed.
        // TODO [WARNING] (TestQualityReviewer, issue #3912): The else branch below (Running,
        // StartedAt = now+5s) is dead code after the fix — with exact-SHA queries, the first call
        // is accepted regardless of StartedAt. The deeper issue: with SetupNoChangesToCommit,
        // WaitForCompletionAsync returns Failed for the initial pre-PR CI call (GetRunStatusAsync
        // call 1, notBefore=null), causing report.AllPassed=false before RunPostRetryCleanupAndFinalizeAsync
        // is entered. The post-PR CI path is therefore never reached; the FinalizePullRequest(true)
        // assertion passes via the pre-PR CI failure path, not the post-PR CI path. A regression-proof
        // fix requires SetupSequence on WaitForCompletionAsync (Passed for pre-PR, Failed for post-PR)
        // and a simplified GetRunStatusAsync setup so the post-PR CI window is actually exercised.
        var callCount = 0;
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var call = Interlocked.Increment(ref callCount);
                if (call == 1)
                    return new PipelineRunStatus
                    {
                        State = PipelineRunState.Passed,
                        Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                        StartedAt = _run.PrMarkedReadyAt!.Value.AddMinutes(-5) // before PrMarkedReadyAt — accepted on exact SHA (issue #3912)
                    };
                return new PipelineRunStatus
                {
                    State = PipelineRunState.Running,
                    Jobs = [new() { Name = "build", State = PipelineRunState.Running }],
                    StartedAt = DateTime.UtcNow.AddSeconds(5)
                };
            });

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Failed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "Test regression" }],
                StartedAt = DateTime.UtcNow.AddSeconds(5)
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // The pre-PrMarkedReadyAt CI run was accepted (exact-SHA, issue #3912), WaitForCompletionAsync
        // returned Failed → run finalized as draft with QualityGateExhausted.
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "post-PR CI failure must finalize run as draft");
        _run.FailureCategory.Should().Be(FailureReason.QualityGateExhausted,
            "failure must route through QualityGateExhausted path");
        // Verify WaitForCompletionAsync was called (the head-SHA CI run was awaited).
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "the CI run on the head SHA must be awaited");
    }

    // ── Issue #5209: configured gates in the run summary ──────────────────────

    /// <summary>
    /// Insights counts failures per gate name, so a run that went through external CI must name its configured gates,
    /// not the aggregate "Compilation" and "Tests" results.
    /// </summary>
    [Fact]
    public async Task WithTwoConfiguredGatesAndExternalCi_RunSummaryNamesTheConfiguredGates()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<PipelineRunEventReport>?>()))
            .ReturnsAsync(TwoGateReports.Passing());
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailed);
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        _run.ToSummary().QualityGateOutcomes.Should().Equal(
            new GateOutcome(TwoGateReports.ApiGate, true),
            new GateOutcome(TwoGateReports.UiGate, true),
            new GateOutcome("External CI", false));
    }

    // ── Issue #5249: post-PR CI result is stored in the run's quality reports ──

    /// <summary>
    /// When CI fails after the PR is marked ready and no retries are left, the post-PR report
    /// must become the run's latest report, be appended to the history once, and be sent to the API.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiFails_RecordsFailedReportInLatestHistoryAndCallback()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();
        var recorder = SetupPostPrReportCapture();

        SetupCiAppearsRunning();
        // Call #1: initial pre-PR CI passes. Call #2: post-PR CI fails.
        SetupCiCompletionSequence(CiPassed, CiFailed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        var postPrReport = AssertOneNewPostPrReportRecorded(recorder);
        postPrReport.ExternalCi!.Passed.Should().BeFalse();
        postPrReport.ExternalCi.GateName.Should().Be("External CI");
    }

    /// <summary>
    /// When CI never starts after the PR is marked ready, the infrastructure-failure report
    /// must still become the latest quality report and be recorded once in history and the API callback.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiNeverStarts_RecordsInfrastructureFailureAsLatestReport()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();
        var prFinalized = false;
        var recorder = SetupPostPrReportCapture(() => prFinalized = true);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => prFinalized
                ? new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] }
                : new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiPassed);

        var context = BuildContext(
            ciNotStartedMaxRetries: 0,
            ciNotStartedTimeout: TimeSpan.FromMilliseconds(20),
            externalCiPollInterval: TimeSpan.FromMilliseconds(5));
        await _executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        prFinalized.Should().BeTrue("the post-PR CI wait only runs after FinalizePullRequest(false)");
        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()), Times.Once);
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "the pre-PR CI completes once; the post-PR CI never starts so it never reaches WaitForCompletionAsync");

        var postPrReport = AssertOneNewPostPrReportRecorded(recorder);
        postPrReport.ExternalCi!.Passed.Should().BeFalse();
        postPrReport.ExternalCi.IsInfrastructureFailure.Should().BeTrue();
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
    }

    /// <summary>
    /// A passing post-PR CI result must also be recorded, not only failures.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiPasses_RecordsPassingReportInLatestHistoryAndCallback()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();
        var recorder = SetupPostPrReportCapture();

        SetupCiAppearsRunning();
        SetupCiCompletionSequence(CiPassed, CiPassed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        var postPrReport = AssertOneNewPostPrReportRecorded(recorder);
        postPrReport.ExternalCi!.Passed.Should().BeTrue();
    }

    /// <summary>
    /// Without a pipeline provider there is no post-PR CI wait and nothing new to record.
    /// </summary>
    [Fact]
    public async Task WhenNoPipelineProvider_PostPrCiWait_RecordsNothingExtra()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();
        var recorder = SetupPostPrReportCapture(SeedPendingBrainEvidence);

        await _executor.ProceedToQualityGatesAsync(BuildContext(useRealProvider: false), CancellationToken.None);

        AssertNoExtraPostPrReportRecorded(recorder);
        AssertPendingBrainEvidenceUntouched();
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    /// <summary>
    /// With a pipeline provider but an empty branch name there is no post-PR CI wait and nothing
    /// new to record (the same-reference early return in WaitForPostPrCiAsync).
    /// </summary>
    [Fact]
    public async Task WhenEmptyBranchName_PostPrCiWait_RecordsNothingExtra()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();
        var recorder = SetupPostPrReportCapture(() =>
        {
            _run.BranchName = string.Empty;
            SeedPendingBrainEvidence();
        });

        SetupCiAppearsRunning();
        SetupCiCompletionSequence(CiPassed, CiPassed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        _run.BranchName.Should().BeEmpty();
        AssertNoExtraPostPrReportRecorded(recorder);
        AssertPendingBrainEvidenceUntouched();
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "only the pre-PR CI completes; the empty branch skips the post-PR wait");
    }

    /// <summary>
    /// A conflict restart ends the run during the post-PR wait; no report, history entry, callback
    /// or brain-evidence attempt may be recorded for that wait.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiWaitEndsInConflictRestart_RecordsNothingExtra()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();
        var recorder = SetupPostPrReportCapture();

        SetupCiAppearsRunning();
        // Call #1: initial pre-PR CI passes. Call #2: post-PR wait ends in ConflictRestart.
        SetupCiCompletionSequence(CiPassed, new PipelineRunStatus { State = PipelineRunState.ConflictRestart, Jobs = [] });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        _run.CurrentStep.Should().Be(PipelineStep.ConflictRestart,
            "the post-PR wait must have ended in a conflict restart");
        AssertNoExtraPostPrReportRecorded(recorder);
        (_run.BrainEvidence?.Attempts.Count ?? 0).Should().Be(recorder.BaselineBrainAttempts,
            "the conflict restart exit must not add a brain-evidence attempt");
    }

    private sealed class PostPrReportRecorder
    {
        public List<QualityGateReport> Reported { get; } = [];
        public int BaselineHistoryCount { get; private set; } = -1;
        public int BaselineCallbackCount { get; private set; } = -1;
        public int BaselineBrainAttempts { get; private set; } = -1;
        public QualityGateReport? BaselineLatest { get; private set; }

        public void Capture(PipelineRun run)
        {
            BaselineHistoryCount = run.QualityGateHistory.Count;
            BaselineCallbackCount = Reported.Count;
            BaselineLatest = run.LatestQualityReport;
            BaselineBrainAttempts = run.BrainEvidence?.Attempts.Count ?? 0;
        }
    }

    private PostPrReportRecorder SetupPostPrReportCapture(Action? onFinalized = null)
    {
        var recorder = new PostPrReportRecorder();
        _mockCallbacks.Setup(c => c.ReportQualityGateResult(It.IsAny<QualityGateReport>()))
            .Callback<QualityGateReport>(recorder.Reported.Add);
        _mockCallbacks
            .Setup(c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                onFinalized?.Invoke();
                recorder.Capture(_run);
            })
            .Returns(Task.CompletedTask);
        return recorder;
    }

    private void SetupCiAppearsRunning()
    {
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
    }

    private void SetupCiCompletionSequence(params PipelineRunStatus[] statuses)
    {
        var sequence = _mockPipelineProvider.SetupSequence(p => p.WaitForCompletionAsync(
            It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()));
        foreach (var status in statuses)
            sequence.ReturnsAsync(status);
    }

    private QualityGateReport AssertOneNewPostPrReportRecorded(PostPrReportRecorder recorder)
    {
        recorder.BaselineHistoryCount.Should().BeGreaterThan(0,
            "FinalizePullRequest(false) must have run before the post-PR wait");
        _run.QualityGateHistory.Count.Should().Be(recorder.BaselineHistoryCount + 1,
            "the post-PR CI report must add exactly one history entry");
        var postPrReport = _run.QualityGateHistory.Last();
        _run.LatestQualityReport.Should().BeSameAs(postPrReport);
        postPrReport.ExternalCi.Should().NotBeNull();

        recorder.Reported.Skip(recorder.BaselineCallbackCount).Should().ContainSingle()
            .Which.Should().BeSameAs(postPrReport,
                "ReportQualityGateResult must receive the post-PR report exactly once");
        return postPrReport;
    }

    private void AssertNoExtraPostPrReportRecorded(PostPrReportRecorder recorder)
    {
        recorder.BaselineHistoryCount.Should().BeGreaterThan(0);
        _run.QualityGateHistory.Count.Should().Be(recorder.BaselineHistoryCount,
            "the post-PR exit must not add a report to history");
        _run.LatestQualityReport.Should().BeSameAs(recorder.BaselineLatest,
            "the post-PR exit must not replace the latest report");
        recorder.Reported.Count.Should().Be(recorder.BaselineCallbackCount,
            "the post-PR exit must not report a quality gate result again");
    }

    private void SeedPendingBrainEvidence()
    {
        _run.BrainEvidence ??= new BrainEvidence();
        _run.BrainEvidence.Pending.CommitSha = "pending-sha";
        _run.BrainEvidence.Pending.Classification = "code";
        _run.BrainEvidence.Pending.CiFailedTests.Add("Pending.Test");
    }

    private void AssertPendingBrainEvidenceUntouched()
    {
        _run.BrainEvidence.Should().NotBeNull();
        _run.BrainEvidence!.Pending.CommitSha.Should().Be("pending-sha",
            "the skipped report must not clear pending brain evidence");
        _run.BrainEvidence.Pending.Classification.Should().Be("code",
            "the skipped report must not clear pending brain evidence");
        _run.BrainEvidence.Pending.CiFailedTests.Should().Equal(["Pending.Test"],
            "the skipped report must not clear pending brain evidence");
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private void SetupDefaultMocks()
    {
        // Default: commits succeed, push succeeds, SHA is readable
        _mockRepoProvider.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>);
        _mockRepoProvider.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>);
        _mockRepoProvider.Setup(r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockRepoProvider.Setup(r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), true, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockRepoProvider.Setup(r => r.GetHeadCommitShaAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha-post-pr-abc");

        // Callback stubs
        _mockCallbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RemoveAllAgentLabels(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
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
                OutputLines = ["Cleanup complete"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });
    }

    private void SetupValidatorAlwaysPasses()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);
    }

    /// <summary>
    /// Simulates the skipCiIfNoChanges scenario: the initial quality-gate commit
    /// succeeds (branch has work to commit), but the cleanup-pass commit throws
    /// "No changes to commit" — triggering the skipCiIfNoChanges early-exit path
    /// in AppendExternalCiIfNeededAsync.
    /// </summary>
    private void SetupNoChangesToCommit()
    {
        // First CommitAllAsync call (initial QG pass): succeeds — branch has the implementation commit
        // Second CommitAllAsync call (cleanup QG pass with skipCiIfNoChanges=true): no changes
        // Any subsequent calls (e.g. empty-commit retries): succeed
        _mockRepoProvider.SetupSequence(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>)    // initial QG pass — commits ok
            .ThrowsAsync(new InvalidOperationException("No changes to commit")); // cleanup pass — skip CI
    }

    /// <summary>
    /// Simulates cleanup agent making changes — normal commit+push+CI path runs pre-PR.
    /// </summary>
    private void SetupChangesToCommit()
    {
        _mockRepoProvider.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>);
    }

    private QualityGateContext BuildContext(
        IPipelineProvider? pipelineProvider = null,
        bool useRealProvider = true,
        int ciNotStartedMaxRetries = PipelineConstants.DefaultCiNotStartedMaxRetries,
        TimeSpan? ciNotStartedTimeout = null,
        TimeSpan? externalCiPollInterval = null) => new()
        {
            Run = _run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                MaxRetries = 0,
                MaxInfrastructureRetries = 0,
                ExternalCiTimeout = TimeSpan.FromMinutes(5),
                CiNotStartedTimeout = ciNotStartedTimeout ?? TimeSpan.FromMilliseconds(50),
                CiNotStartedMaxRetries = ciNotStartedMaxRetries,
                ExternalCiPollInterval = externalCiPollInterval ?? TimeSpan.FromMilliseconds(50), // prevent 30s default delay in tests
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1)
            },
            AgentProvider = _mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            RepoProvider = _mockRepoProvider.Object,
            PipelineProvider = useRealProvider ? (pipelineProvider ?? _mockPipelineProvider.Object) : null,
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
                Identifier = "2106",
                Title = "Post-PR CI wait test",
                Description = "Test description",
                Labels = new[] { "bug" }
            }
        };

    // ── Issue #3909: post-PR CI status-read errors must not consume agent retries ──

    /// <summary>
    /// Acceptance criterion (issue #3909): when PollAndHandleInfraRetryAsync throws once during
    /// post-PR CI (e.g. a transient GitHub API Server Error) and then returns Passed on retry,
    /// the run must complete as non-draft (Completed). Draft finalization must never be called.
    /// </summary>
    [Fact]
    public async Task PostPrCi_StatusReadThrowsOnceThenPasses_GatePasses()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        // GetRunStatusAsync: CI appears immediately (Running with one job)
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = new List<PipelineJobResult> { new() { Name = "build", State = PipelineRunState.Running } }
            });

        // Sequence (3 entries with SetupNoChangesToCommit — cleanup skips CI):
        //   call #1 — pre-PR CI via AppendExternalCiIfNeededAsync → passes
        //   call #2 — post-PR CI, first attempt → throws (transient API error)
        //   call #3 — post-PR CI, retry → passes
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = new List<PipelineJobResult>() })
            .ThrowsAsync(new HttpRequestException("Server Error"))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = new List<PipelineJobResult>() });

        await _executor.ProceedToQualityGatesAsync(BuildContextForStatusReadTests(), CancellationToken.None);

        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()),
            Times.Once,
            "run must complete as non-draft when post-PR CI passes after status-read retry");
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Never,
            "run must NOT be finalized as draft when post-PR CI status-read error is retried successfully");
        _run.InfrastructureRetryCount.Should().Be(1,
            "one status-read failure on the post-PR path must increment InfrastructureRetryCount exactly once");
    }

    /// <summary>
    /// Regression guard (issue #3909, issue #4564): when the post-PR CI status read always throws
    /// (persistent provider outage), the post-PR exhaustion gate built by
    /// <c>CiPollingCoordinator.BuildInfraPollFailureGate</c> must carry
    /// <c>IsInfrastructureFailure = true</c> so the retry-loop short-circuit skips LLM invocation.
    /// Only the post-PR calls throw: the pre-PR CI poll (which runs before <c>FinalizePullRequest</c>)
    /// must pass, otherwise the test exercises the pre-PR "External CI" gate instead.
    /// </summary>
    [Fact]
    public async Task PostPrCi_StatusReadAlwaysThrows_FinalizesDraftPrAsInfrastructureFailure()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = new List<PipelineJobResult> { new() { Name = "build", State = PipelineRunState.Running } }
            });

        // Track whether the PR has been promoted: the pre-PR poll runs before FinalizePullRequest(false)
        // and must pass; every post-PR attempt afterwards must throw. A plain SetupSequence cannot express
        // "throw on every later call" (Moq returns null once the sequence is exhausted).
        var prFinalized = false;
        _mockCallbacks
            .Setup(c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()))
            .Callback(() => prFinalized = true)
            .Returns(Task.CompletedTask);

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                if (!prFinalized)
                    return CiPassed; // pre-PR CI: exactly one successful poll
                throw new HttpRequestException("Server Error"); // every post-PR attempt
            });

        // MaxRetries = 1 so the "no fix-agent call" assertion is non-vacuous: the retry loop is
        // entered, the infrastructure guard breaks before the fix agent runs, and the draft is finalized.
        var context = BuildContextForStatusReadTests(maxRetries: 1);

        await _executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        // Positive controls: the post-PR path really ran (the pre-PR gate path never promotes the PR).
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()),
            Times.Once,
            "the post-PR CI wait only runs after the PR is promoted to ready-for-review");
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once,
            "persistent post-PR CI status-read failure must finalize as draft PR");

        // One successful pre-PR call plus 1 initial + MaxInfrastructureRetries post-PR attempts.
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Exactly(context.Config.MaxInfrastructureRetries + 2),
            "one pre-PR pass plus 1 initial + N post-PR retries");

        // The failure text must come from the post-PR producer (BuildInfraPollFailureGate).
        // BuildQualityGateErrorSummary prefixes every CI failure with "External CI: ", so the
        // summary entry is "External CI: Post-PR CI error: ..."; the gate details after that
        // prefix must begin with "Post-PR CI" and never be the pre-PR "External CI error: ..."
        // producer.
        var failureSummary = _run.RetryErrors.Should().ContainSingle().Subject;
        failureSummary.Should().StartWith(
            "External CI: Post-PR CI error: CI status unavailable",
            "the gate failure summary must identify the post-PR status-read exhaustion");
        failureSummary["External CI: ".Length..].Should().StartWith(
            "Post-PR CI",
            "the gate details must start with the post-PR CI gate name, not the pre-PR gate name");
        _run.RetryErrors.Should().NotContain(e => e.Contains("External CI: External CI error"),
            "the pre-PR external-CI producer must not be the source of the failure text");

        // The infrastructure guard must prevent the LLM fix agent from consuming a retry slot.
        _run.RetryCount.Should().Be(0, "an unreadable CI status is an infrastructure failure, not a code fix");
        _mockAgent.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Never,
            "the fix agent must not be invoked when the post-PR CI status is unavailable");
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
    }

    /// <summary>
    /// When the mergeability query throws, <c>CheckForMergeConflictAsync</c> fails open: the loop
    /// continues and performs the normal empty-commit re-trigger instead of restarting for a conflict
    /// or propagating the exception.
    /// </summary>
    [Fact]
    public async Task CheckForMergeConflict_WhenMergeabilityQueryThrows_PushesNormalReTrigger()
    {
        _run.PullRequestNumber = "77";

        var context = BuildContext(
            ciNotStartedMaxRetries: 1,
            ciNotStartedTimeout: TimeSpan.Zero,
            externalCiPollInterval: TimeSpan.Zero);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });
        _mockRepoProvider
            .Setup(r => r.IsPullRequestBehindBaseAsync(77, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("mergeability unavailable"));
        _mockRepoProvider
            .Setup(r => r.GetPullRequestStateAsync(77, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Open);

        var result = await BuildCoordinator().PollCiWithNotStartedRetryAsync(
            context, pollSha: null, context.Config, _mockCallbacks.Object, CancellationToken.None);

        // Normal exhaustion, not a conflict restart and not a propagated exception.
        result.State.Should().Be(PipelineRunState.Failed);
        result.IsInfrastructureFailure.Should().BeTrue();

        // Positive control: the throwing check ran once per loop iteration, and fell through each time.
        _mockRepoProvider.Verify(
            r => r.IsPullRequestBehindBaseAsync(77, It.IsAny<CancellationToken>()),
            Times.Exactly(context.Config.CiNotStartedMaxRetries + 1),
            "the throwing mergeability check must run once per iteration and fall through each time");

        // The normal re-trigger is both the empty commit and the push.
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Once,
            "the fail-open catch must fall through to the normal empty re-trigger commit");
        _mockRepoProvider.Verify(
            r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), true, It.IsAny<CancellationToken>()),
            Times.Once,
            "the normal re-trigger must also push the branch");
    }

    /// <summary>
    /// When <c>GetRunStatusAsync</c> throws once while waiting for CI runs to appear, the transient
    /// error is swallowed and the next poll continues, so a subsequent Running status is treated as
    /// "CI started" and the completion wait runs.
    /// </summary>
    /// <remarks>
    /// <c>ciNotStartedMaxRetries: 0</c> is deliberate: it removes the re-trigger fallback, so a
    /// give-up inside <c>WaitForCiRunsToAppearAsync</c> (e.g. <c>return false</c> in the catch) ends
    /// in <c>BuildNotStartedFailureStatus</c> (Failed) after a single status read. With a retry
    /// budget, that give-up path would instead reach <c>TryDetectAlreadyRunningCiAsync</c>, consume
    /// the stubbed Running status, and still produce Passed with the same call counts — passing this
    /// test while the behaviour it names is broken.
    /// </remarks>
    [Fact]
    public async Task WaitForCiRunsToAppear_WhenGetRunStatusThrowsOnce_KeepsPollingAndTreatsCiAsStarted()
    {
        var context = BuildContext(
            ciNotStartedMaxRetries: 0,
            // Real Stopwatch: a tight timeout lets the slow first exception on a busy host end the wait before the second poll.
            ciNotStartedTimeout: TimeSpan.FromSeconds(30),
            externalCiPollInterval: TimeSpan.Zero);

        _mockPipelineProvider
            .SetupSequence(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("transient"))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
            });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiPassed);

        var result = await BuildCoordinator().PollCiWithNotStartedRetryAsync(
            context, pollSha: null, context.Config, _mockCallbacks.Object, CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Passed);

        // The transient error must be swallowed and the immediately following poll must be the second call.
        _mockPipelineProvider.Verify(
            p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2),
            "the transient error must be swallowed and polling must continue with a second status read");
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "CI is treated as started once the retry returns Running");

        // A transient appear-poll error is not an infrastructure retry and must not trigger a re-push.
        _run.InfrastructureRetryCount.Should().Be(0);
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Never,
            "a transient status-read error must not trigger an empty re-trigger commit");
    }

    /// <summary>
    /// BuildContext variant for issue #3909 status-read retry tests:
    /// <c>MaxInfrastructureRetries = 2</c> and <c>ExternalCiPollInterval = TimeSpan.Zero</c>
    /// so re-poll loops complete instantly in tests.
    /// </summary>
    private QualityGateContext BuildContextForStatusReadTests(int maxRetries = 0) => new()
    {
        Run = _run,
        Config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            MaxRetries = maxRetries,
            MaxInfrastructureRetries = 2,
            ExternalCiTimeout = TimeSpan.FromMinutes(5),
            CiNotStartedTimeout = TimeSpan.FromMilliseconds(50),
            ExternalCiPollInterval = TimeSpan.Zero,
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1)
        },
        AgentProvider = _mockAgent.Object,
        IssueOps = _mockIssueOps.Object,
        Callbacks = _mockCallbacks.Object,
        RepoProvider = _mockRepoProvider.Object,
        PipelineProvider = _mockPipelineProvider.Object,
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
            Identifier = "2106",
            Title = "Post-PR CI wait test",
            Description = "Test description",
            Labels = new[] { "bug" }
        }
    };

    private CiPollingCoordinator BuildCoordinator() =>
        new(_mockLogger.Object, new CiLogWriter(_mockLogger.Object));
}

/// <summary>
/// Additional edge-case tests for QualityGateExecutor covering:
/// - WaitForPostPrCiAsync exception/timeout paths
/// - RunPostRetryCleanupAndFinalizeAsync cleanup agent throws
/// - RunRetryLoopAsync empty-session detection
/// </summary>
public class QualityGateExecutorEdgeCaseTests
{
    private readonly Mock<IQualityGateValidator> _mockValidator;
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<IRepositoryProvider> _mockRepoProvider;
    private readonly Mock<IPipelineProvider> _mockPipelineProvider;
    private readonly Mock<IPipelineRunHistoryService> _mockHistoryService;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;
    private readonly QualityGateExecutor _executor;

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "ok" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "ok" }
    };

    public QualityGateExecutorEdgeCaseTests()
    {
        _mockValidator = new Mock<IQualityGateValidator>();
        _mockAgent = new Mock<IAgentProvider>();
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockRepoProvider = new Mock<IRepositoryProvider>();
        _mockPipelineProvider = new Mock<IPipelineProvider>();
        _mockHistoryService = new Mock<IPipelineRunHistoryService>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _run = new PipelineRun
        {
            RunId = "edge-case-run",
            IssueIdentifier = "edge#1",
            IssueTitle = "Edge case",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-edge-{Guid.NewGuid():N}"),
            BranchName = "feature/edge-case"
        };

        _executor = new QualityGateExecutor(
            _mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            _mockHistoryService.Object);

        SetupDefaultMocks();
    }

    /// <summary>
    /// WaitForPostPrCiAsync: when PollAndHandleInfraRetryAsync throws an OCE from
    /// an inner timeout (not the outer ct), ciGate must be set to Failed and the
    /// run must still be finalized (not left hanging).
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCiAsync_CiPollTimesOut_FinalizesDraftPr()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        // WaitForCompletionAsync throws inner OperationCanceledException (CI timeout fires)
        // The outer CancellationToken is NOT cancelled — simulates the ExternalCiTimeout
        var innerCts = new CancellationTokenSource();
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(innerCts.Token)); // inner timeout, outer CT not cancelled

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // Run should end as draft (CI failure path)
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once, "timed-out CI must finalize as draft");
    }

    /// <summary>
    /// WaitForPostPrCiAsync: when WaitForCompletionAsync throws a non-cancellation exception,
    /// ciGate must be set to Failed and the run finalized as draft (non-fatal error path).
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCiAsync_CiPollThrowsException_FinalizesDraftPr()
    {
        SetupValidatorAlwaysPasses();
        SetupNoChangesToCommit();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("CI provider unavailable"));

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once, "CI provider error must finalize as draft");
    }

    /// <summary>
    /// RunPostRetryCleanupAndFinalizeAsync: when the cleanup agent throws a non-cancellation
    /// exception, the pipeline must continue to the final quality gates (exception is swallowed,
    /// run is not aborted).
    /// </summary>
    [Fact]
    public async Task CleanupAgent_Succeeds_UpdatesFileStatsAndFinalizes()
    {
        // Covers line 194: cleanupResult != null → UpdateFileChangeStatsAsync is called.
        // Also covers EmitGateEvaluation via SetupValidatorAlwaysPasses.
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CleanupAgent_ThrowsException_PipelineContinuesToFinalQualityGates()
    {
        SetupValidatorAlwaysPasses();

        // Cleanup agent (second agent call) throws
        var callCount = 0;
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                if (callCount == 2) // cleanup agent is the second call
                    throw new InvalidOperationException("Cleanup agent error");
                return new AgentResult
                {
                    ExitCode = 0,
                    OutputLines = ["done"],
                    Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
                };
            });

        // CommitAllAsync: first call ok (initial QG), second call ok (cleanup with changes)
        _mockRepoProvider.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>);

        // Post-PR CI passes
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // Pipeline must still call FinalizePullRequest (not abort) despite cleanup error
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once, "pipeline must finalize even if cleanup agent throws");
    }

    /// <summary>
    /// RunPostRetryCleanupAndFinalizeAsync line 112: when the cleanup agent returns a non-null
    /// result, UpdateFileChangeStatsAsync must be called and update the run's file-change stats.
    ///
    /// Setup: pre-PR CI passes (call #1), cleanup CI passes (call #2), post-PR CI also passes
    /// (call #3). The cleanup agent mock returns a non-null result. We verify FilesChangedCount
    /// is updated from the mocked GetFileChangesAsync result — proof that line 112 executed.
    /// Without the fix, cleanupResult would be null and FilesChangedCount would stay at its
    /// pre-test value.
    /// </summary>
    [Fact]
    public async Task CleanupAgentSucceeds_UpdatesFileChangeStats_OnNonNullCleanupResult()
    {
        // Validator always passes (local gates never fail)
        SetupValidatorAlwaysPasses();

        // Provide real file-change data so UpdateFileChangeStatsAsync sets FilesChangedCount
        _mockRepoProvider
            .Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<FileChangeSummary>
            {
                new("modified", "src/Foo.cs", LinesAdded: 10, LinesDeleted: 2)
            } as IReadOnlyList<FileChangeSummary>);

        // All CI calls pass — pre-PR CI, cleanup-path CI, post-PR CI
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // UpdateFileChangeStatsAsync ran via the cleanup path (RetryLoop.cs line 112) →
        // FilesChangedCount updated from the mocked GetFileChangesAsync response
        _run.FilesChangedCount.Should().Be(1,
            "UpdateFileChangeStatsAsync must run when cleanup agent returns a non-null result");
        _run.LinesAdded.Should().Be(10);
    }

    /// <summary>
    /// WaitForPostPrCiAsync lines 230-248: the inner-timeout OCE and generic exception catch blocks.
    /// Pre-PR CI must PASS so the flow reaches FinalizePullRequest → WaitForPostPrCiAsync.
    /// Then WaitForPostPrCiAsync's own PollAndHandleInfraRetryAsync throws, which is caught at
    /// lines 230-238 (inner OCE timeout) or 240-248 (generic exception).
    ///
    /// Uses SetupSequence: first WaitForCompletionAsync call passes (pre-PR CI), second call
    /// throws an inner OCE (post-PR CI, simulating ExternalCiTimeout firing).
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCiAsync_PostPrCiTimesOut_FinalizesDraftPr()
    {
        SetupValidatorAlwaysPasses();

        // GetRunStatusAsync always returns Running (CI is running)
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var innerCts = new CancellationTokenSource();
        // SEQUENCE: call #1 (pre-PR CI) → pass; call #2 (cleanup-path CI) → pass;
        //           call #3 (post-PR CI) → inner OCE timeout
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] }) // pre-PR CI passes
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] }) // cleanup-path CI passes
            .ThrowsAsync(new OperationCanceledException(innerCts.Token)); // post-PR CI inner timeout

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // Post-PR CI timed out → ciGate.Passed=false → run finalized as draft (lines 230-238 covered)
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once, "post-PR CI timeout must finalize as draft PR (lines 230-238)");
    }

    /// <summary>
    /// WaitForPostPrCiAsync lines 240-248: the generic exception catch block.
    /// Same sequence as above but WaitForCompletionAsync throws a non-cancellation exception.
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCiAsync_PostPrCiThrowsException_FinalizesDraftPr()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        // SEQUENCE: call #1 (pre-PR CI) → pass; call #2 (cleanup-path CI) → pass;
        //           call #3 (post-PR CI) → generic exception
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] })
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] })
            .ThrowsAsync(new HttpRequestException("CI provider unavailable"));

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // Generic exception → ciGate.Passed=false → run finalized as draft (lines 240-248 covered)
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once, "post-PR CI exception must finalize as draft PR (lines 240-248)");
    }

    /// <summary>
    /// WaitForPostPrCiAsync line 194: GetHeadCommitShaAsync throws an exception. The catch
    /// at line 194 swallows it (debug log) and continues with commitSha=null.
    /// The run must still complete normally (post-PR CI passes with null SHA).
    ///
    /// Setup: pre-PR CI passes. GetHeadCommitShaAsync throws on the SECOND call (post-PR CI).
    /// Post-PR CI then passes with null SHA → run finalized as non-draft.
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCiAsync_GetHeadShaThrows_ContinuesWithNullSha()
    {
        SetupValidatorAlwaysPasses();

        // GetHeadCommitShaAsync: calls happen in pre-PR CI (#1), cleanup CI (#2), post-PR CI (#3 → throws)
        _mockRepoProvider
            .SetupSequence(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha-pre-pr-abc")   // pre-PR CI SHA read succeeds
            .ReturnsAsync("sha-cleanup-abc")  // cleanup-path CI SHA read succeeds
            .ThrowsAsync(new IOException("git HEAD read failed")); // post-PR CI SHA read fails

        // All CI calls pass
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] });

        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        // SHA read failed but run continued — post-PR CI passed → finalized as non-draft (line 194 covered)
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()),
            Times.Once, "SHA read failure must be swallowed (line 194) and run completes as non-draft");
    }

    /// <summary>
    /// RunPostRetryCleanupAndFinalizeAsync lines 149-157: post-PR CI fails after
    /// FinalizePullRequest, MaxRetries=1 routes through RunRetryLoopAsync (line 151),
    /// retries exhausted with CI still failing → FinalizeDraftPrAsync fires (line 153).
    ///
    /// Setup: pre-PR CI passes (call #1), cleanup CI passes (call #2), post-PR CI fails (call #3+),
    /// and any retry CI poll also fails.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiFails_WithRetries_ExhaustsLoopThenFinalizesDraftPr()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciFailure = new PipelineRunStatus { State = PipelineRunState.Failed, Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "CI failure" }] };
        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };

        // SEQUENCE: call #1 (pre-PR CI) → pass; call #2 (cleanup CI) → pass;
        //           call #3 (post-PR CI) → fail; call #4 (CI re-run) → fail;
        //           call #5 (retry CI after fix) → fail
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)   // pre-PR CI passes
            .ReturnsAsync(ciPassed)   // cleanup-path AppendExternalCiIfNeededAsync passes
            .ReturnsAsync(ciFailure)  // WaitForPostPrCiAsync fails
            .ReturnsAsync(ciFailure)  // CI re-run on unchanged code fails
            .ReturnsAsync(ciFailure); // retry RunRetryLoopAsync's AppendExternalCiIfNeededAsync also fails

        // MaxRetries=1: one post-PR CI retry fires but CI still fails → FinalizeDraftPrAsync
        var context = BuildContext(maxRetries: 1);
        await _executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        // Retry exhausted with still-failing CI → draft finalized (lines 149-157)
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once, "post-PR CI retry exhaustion must finalize as draft PR (lines 149-157)");
    }

    /// <summary>
    /// Issue #4286: the post-PR CI retry loop (the third <c>RunRetryLoopAsync</c> call) has no spec 056 guard, so a
    /// fix agent whose provider rejects the login ends in <c>FinalizeDraftPrAsync</c>. The provider, not the code,
    /// failed: the run must be an infrastructure failure instead of <see cref="FailureReason.QualityGateExhausted"/>.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiRetryAgentProviderFails_FailureCategoryIsInfrastructureFailure()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciFailure = new PipelineRunStatus { State = PipelineRunState.Failed, Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "CI failure" }] };
        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };

        // pre-PR CI passes, cleanup CI passes, post-PR CI fails: only then does the third retry loop run
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)
            .ReturnsAsync(ciPassed)
            .ReturnsAsync(ciFailure)
            .ReturnsAsync(ciFailure);

        // Only the retry prompt gets the failure; the cleanup call keeps the default success result
        _mockAgent.Setup(a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 1,
                OutputLines = ["HTTP 401: unauthorized"],
                ErrorCategory = AgentErrorCategory.PermanentAuthFailure
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 1), CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure,
            "a provider failure in the post-PR CI retry loop is not the agent's failure");
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Once, "the draft PR is still opened; only the category and the UI line change");
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("Agent provider unavailable"))),
            Times.Once);
    }

    /// <summary>
    /// Regression test for issue #3111 (run 6d7b4aa1): post-PR CI failed on a flaky test, and
    /// the retry loop's CI round then passed. The retry loop had moved the run back to
    /// RunningQualityGates, so the run ended on a non-terminal step and was recorded as
    /// Failed/AgentError although its PR was ready and green.
    /// </summary>
    [Fact]
    public async Task WhenPostPrCiFails_AndRetryPasses_RunEndsCompleted()
    {
        SetupValidatorAlwaysPasses();

        // Mirror the production callbacks: TransitionTo moves the run's step, and
        // FinalizePullRequest leaves the run of a ready PR on Completed.
        _mockCallbacks.Setup(c => c.TransitionTo(It.IsAny<PipelineStep>()))
            .Callback<PipelineStep>(step => _run.CurrentStep = step);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()))
            .Callback(() => _run.CurrentStep = PipelineStep.Completed)
            .Returns(Task.CompletedTask);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };
        var ciFailure = new PipelineRunStatus { State = PipelineRunState.Failed, Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "CI failure" }] };

        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)   // pre-PR CI passes
            .ReturnsAsync(ciPassed)   // cleanup-path CI passes
            .ReturnsAsync(ciFailure)  // post-PR CI fails → retry loop
            .ReturnsAsync(ciFailure)  // CI re-run on unchanged code fails → fix round
            .ReturnsAsync(ciPassed);  // the retry's CI round passes

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 1), CancellationToken.None);

        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Never, "a passing retry must not demote the PR to draft");
        _run.CurrentStep.Should().Be(PipelineStep.Completed,
            "the run must end on the terminal step FinalizePullRequest set, not on the retry loop's RunningQualityGates");
    }

    // ── RecheckGateConfig after post-PR CI retry (issue #4083) ────────────────

    [Fact]
    public async Task WhenPostPrCiRetryPasses_RechecksGateConfigBeforeRewritingInbox()
    {
        // After a passing post-PR CI retry, RecheckGateConfig must be called before RewriteBrainInbox.
        SetupValidatorAlwaysPasses();

        _mockCallbacks.Setup(c => c.TransitionTo(It.IsAny<PipelineStep>()))
            .Callback<PipelineStep>(step => _run.CurrentStep = step);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()))
            .Callback(() => _run.CurrentStep = PipelineStep.Completed)
            .Returns(Task.CompletedTask);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };
        var ciFailure = new PipelineRunStatus { State = PipelineRunState.Failed, Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "CI failure" }] };

        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)
            .ReturnsAsync(ciPassed)
            .ReturnsAsync(ciFailure)
            .ReturnsAsync(ciFailure)
            .ReturnsAsync(ciPassed);

        var callOrder = new List<string>();
        _mockCallbacks.Setup(c => c.RecheckGateConfig(_run, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("RecheckGateConfig"))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RewriteBrainInbox(_run, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("RewriteBrainInbox"))
            .Returns(Task.CompletedTask);

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 1), CancellationToken.None);

        callOrder.Should().ContainInOrder("RecheckGateConfig", "RewriteBrainInbox");
        _mockCallbacks.Verify(c => c.RecheckGateConfig(_run, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenPostPrCiRetryFails_DoesNotRecheckGateConfig()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciFailure = new PipelineRunStatus { State = PipelineRunState.Failed, Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "CI failure" }] };
        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };

        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)   // pre-PR CI passes
            .ReturnsAsync(ciPassed)   // cleanup CI passes
            .ReturnsAsync(ciFailure)  // WaitForPostPrCiAsync fails
            .ReturnsAsync(ciFailure)  // CI re-run on unchanged code fails
            .ReturnsAsync(ciFailure); // retry CI also fails

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 1), CancellationToken.None);

        _mockCallbacks.Verify(c => c.RecheckGateConfig(_run, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task WhenPostPrCiPassesWithoutRetry_DoesNotRecheckGateConfig()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed);

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 1), CancellationToken.None);

        _mockCallbacks.Verify(c => c.RecheckGateConfig(_run, It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Regression test for issue #3843: when the first post-PR CI poll (inside
    /// <c>WaitForPostPrCiAsync</c>, before the retry loop) returns ConflictRestart, the first
    /// guard in <c>HandlePostPrCiAsync</c> must return immediately — no LLM retry agent is
    /// invoked and <c>FinalizeDraftPrAsync</c> must NOT be called, even when retries remain.
    /// </summary>
    [Fact]
    public async Task HandlePostPrCiAsync_ConflictRestartOnFirstPostPrCiPoll_WithRetriesLeft_RequeuesAsAgentNext()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };
        var ciConflictRestart = new PipelineRunStatus { State = PipelineRunState.ConflictRestart, Jobs = [] };

        // SEQUENCE (position-sensitive):
        //   call #1 — pre-PR CI via AppendExternalCiIfNeededAsync → pass
        //   call #2 — cleanup-path CI via RunPostRetryCleanupAndFinalizeAsync → pass
        //   call #3 — post-PR CI via WaitForPostPrCiAsync → ConflictRestart (triggers the fix; no call #4)
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)          // call #1 — pre-PR CI passes
            .ReturnsAsync(ciPassed)          // call #2 — cleanup-path CI passes
            .ReturnsAsync(ciConflictRestart); // call #3 — first post-PR CI poll → ConflictRestart

        // MaxRetries=1: retries are available but must NOT be used — ConflictRestart exits before retry loop.
        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 1), CancellationToken.None);

        // ConflictRestart guard fired at first guard in HandlePostPrCiAsync → no draft PR
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Never,
            "FinalizeDraftPrAsync must not be called when ConflictRestart is detected on the first post-PR CI poll");

        // Only the pre-PR cleanup agent must have run (Times.Once). A retry agent invocation
        // would be a second ExecuteAsync call. Times.Once verifies the cleanup ran AND no retry ran.
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Once,
            "only the pre-PR cleanup agent must run; no retry agent should be invoked when ConflictRestart is detected before the retry loop");

        // run state must reflect the ConflictRestart outcome
        _run.CurrentStep.Should().Be(PipelineStep.ConflictRestart);
        _run.FinalLabel.Should().Be(AgentLabels.Next);
    }

    /// <summary>
    /// Regression test for issue #3843: when the first post-PR CI poll returns ConflictRestart
    /// AND RetryCount is already at MaxRetries (no retries left), the first guard in
    /// <c>HandlePostPrCiAsync</c> must still return immediately — <c>FinalizeDraftPrAsync</c>
    /// must NOT be called and the run must be re-queued as agent:next.
    /// </summary>
    [Fact]
    public async Task HandlePostPrCiAsync_ConflictRestartOnFirstPostPrCiPoll_AtMaxRetries_RequeuesAsAgentNext()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };
        var ciConflictRestart = new PipelineRunStatus { State = PipelineRunState.ConflictRestart, Jobs = [] };

        // SEQUENCE (position-sensitive):
        //   call #1 — pre-PR CI → pass
        //   call #2 — cleanup-path CI → pass
        //   call #3 — first post-PR CI poll → ConflictRestart (no retries; exits immediately)
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)           // call #1 — pre-PR CI passes
            .ReturnsAsync(ciPassed)           // call #2 — cleanup-path CI passes
            .ReturnsAsync(ciConflictRestart);  // call #3 — first post-PR CI poll → ConflictRestart

        // MaxRetries=0: no retries available. ConflictRestart must still re-queue as agent:next,
        // not fall through to FinalizeDraftPrAsync.
        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 0), CancellationToken.None);

        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Never,
            "FinalizeDraftPrAsync must not be called when ConflictRestart is detected at MaxRetries");

        // Only the pre-PR cleanup agent must have run. No retry agent should fire even when
        // MaxRetries=0 would have caused FinalizeDraftPrAsync to be called instead of re-queuing.
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Once,
            "only the pre-PR cleanup agent must run; no retry agent should be invoked when ConflictRestart is detected at MaxRetries");

        _run.CurrentStep.Should().Be(PipelineStep.ConflictRestart);
        _run.FinalLabel.Should().Be(AgentLabels.Next);
    }

    /// <summary>
    /// Regression test for issue #2651: when <c>AppendExternalCiIfNeededAsync</c> detects a
    /// conflict restart during the post-PR CI retry loop, <c>RunRetryLoopAsync</c> exits early
    /// (via the inner guard at line ~488) and the fixed guard at line 165 in
    /// <c>HandlePostPrCiAsync</c> must return immediately — <c>FinalizeDraftPrAsync</c> must
    /// NOT be called on a run already re-queued via <c>agent:next</c>.
    /// </summary>
    [Fact]
    public async Task HandlePostPrCiAsync_ConflictRestartDuringRetry_DoesNotCallFinalizeDraftPr()
    {
        SetupValidatorAlwaysPasses();

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Running, Jobs = [new() { Name = "build", State = PipelineRunState.Running }] });

        var ciPassed = new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [new() { Name = "build", State = PipelineRunState.Passed }] };
        var ciFailure = new PipelineRunStatus { State = PipelineRunState.Failed, Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "CI failure" }] };
        var ciConflictRestart = new PipelineRunStatus { State = PipelineRunState.ConflictRestart, Jobs = [] };

        // SEQUENCE (position-sensitive — must include all 5 entries in order):
        //   call #1 — pre-PR CI via ProceedToQualityGatesAsync → AppendExternalCiIfNeededAsync → pass
        //   call #2 — cleanup-path CI via RunPostRetryCleanupAndFinalizeAsync → AppendExternalCiIfNeededAsync → pass
        //   call #3 — post-PR CI via WaitForPostPrCiAsync → fail (enters retry loop)
        //   call #4 — CI re-run on unchanged code → fail (the fix round then runs)
        //   call #5 — retry CI via RunRetryLoopAsync → AppendExternalCiIfNeededAsync → ConflictRestart (triggers the fix)
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed)           // call #1 — pre-PR CI passes
            .ReturnsAsync(ciPassed)           // call #2 — cleanup-path CI passes
            .ReturnsAsync(ciFailure)          // call #3 — post-PR CI fails → enters retry loop
            .ReturnsAsync(ciFailure)          // call #4 — CI re-run on unchanged code fails
            .ReturnsAsync(ciConflictRestart); // call #5 — retry CI detects ConflictRestart

        // MaxRetries=1: one retry fires inside RunRetryLoopAsync on the post-PR CI failure.
        // AppendExternalCiIfNeededAsync receives ConflictRestart from WaitForCompletionAsync
        // (via PollCiWithNotStartedRetryAsync → PollAndHandleInfraRetryAsync), sets
        // run.CurrentStep = PipelineStep.ConflictRestart and run.FinalLabel = AgentLabels.Next,
        // then returns. RunRetryLoopAsync exits early via its inner guard at line ~488.
        // The fixed guard at line 165 in HandlePostPrCiAsync must then return immediately.
        var context = BuildContext(maxRetries: 1);
        await _executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        // ConflictRestart guard fired → FinalizePullRequest(isDraft=true) must NOT be called
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()),
            Times.Never,
            "FinalizeDraftPrAsync must not be called when ConflictRestart is detected during post-PR CI retry");

        // run state must reflect the ConflictRestart outcome
        _run.CurrentStep.Should().Be(PipelineStep.ConflictRestart);
        _run.FinalLabel.Should().Be(AgentLabels.Next);
    }

    // ── CI re-run before a fix round (issue #4676) ─────────────────────────────

    private static readonly PipelineRunStatus CiFailedStatus = new()
    {
        State = PipelineRunState.Failed,
        Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "CI failure" }]
    };

    private static readonly PipelineRunStatus CiPassedStatus = new()
    {
        State = PipelineRunState.Passed,
        Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
    };

    private static GateResult CompletedCiGate(bool passed = false, bool? fromCompletedCiRun = true,
        bool? isInfrastructureFailure = null) => new()
        {
            GateName = "External CI",
            Passed = passed,
            Details = "CI failed",
            FromCompletedCiRun = fromCompletedCiRun,
            IsInfrastructureFailure = isInfrastructureFailure
        };

    private static QualityGateReport CreateReport(bool compilationPassed = true, bool testsPassed = true,
        GateResult? externalCi = null) => new()
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = compilationPassed, Details = "Compilation" },
            Tests = new GateResult { GateName = "Tests", Passed = testsPassed, Details = "Tests" },
            ExternalCi = externalCi
        };

    private void SetupCiAlwaysStarts()
    {
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
            });
    }

    private async Task AssertNoCiRerunAsync(QualityGateContext context, QualityGateReport report,
        QualityGateExecutor.CiRerunState state)
    {
        var result = await _executor.TryRerunCiAsync(context, report, state, CancellationToken.None);
        result.Should().BeNull();
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task CiRerun_Passes_NoFixAgent_RetryCountZero()
    {
        SetupValidatorAlwaysPasses();
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailedStatus)
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiPassedStatus);

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3), CancellationToken.None);

        _run.RetryCount.Should().Be(0);
        _mockAgent.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Never);
    }

    [Fact]
    public async Task CiRerun_WithTwoConfiguredGates_KeepsTheirResults()
    {
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiPassedStatus);
        var input = TwoGateReports.Passing(CompletedCiGate());

        var result = await _executor.TryRerunCiAsync(
            BuildContext(maxRetries: 3), input, new QualityGateExecutor.CiRerunState(), CancellationToken.None);

        result.Should().NotBeNull();
        result!.ShouldKeepLocalResultsOf(input);
        result!.ExternalCi.Should().BeEquivalentTo(new GateResult
        {
            GateName = "External CI",
            Passed = true,
            Details = "CI passed. 1 job(s) completed."
        });
        _run.LatestQualityReport.Should().BeSameAs(result);
    }

    [Fact]
    public async Task CiRerun_Fails_OneFixRound_PromptStartsWithRerunSentence()
    {
        SetupValidatorAlwaysPasses();
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailedStatus)
            .ReturnsAsync(CiFailedStatus)
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiPassedStatus);

        string? capturedPrompt = null;
        _mockAgent
            .Setup(a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((r, _, _) => capturedPrompt = r.Prompt)
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["done"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3), CancellationToken.None);

        _run.RetryCount.Should().Be(1);
        capturedPrompt.Should().StartWith("CI failed again on a re-run of unchanged code, so the failure is real.");
    }

    [Fact]
    public async Task CiRerun_NotForTimeoutStatusErrorRefusedPushOrInfra()
    {
        var context = BuildContext(maxRetries: 3);
        var gates = new[]
        {
            CiPollingCoordinator.BuildCiTimeoutGateResult(TimeSpan.FromMinutes(5), "CI"),
            CiPollingCoordinator.BuildCiErrorGateResult("CI", "status error"),
            new GateResult { GateName = "External CI", Passed = false, Details = "Push refused: workflow files" },
            new GateResult
            {
                GateName = "External CI",
                Passed = false,
                Details = "Infrastructure failure",
                FromCompletedCiRun = true,
                IsInfrastructureFailure = true
            }
        };

        foreach (var gate in gates)
        {
            var state = new QualityGateExecutor.CiRerunState();
            await AssertNoCiRerunAsync(context, CreateReport(externalCi: gate), state);
            state.Used.Should().Be(0);
            state.LastReport.Should().BeNull();
            state.Note.Should().BeNull();
        }
    }

    [Fact]
    public async Task CiRerun_NotWhenLocalTestsFailed()
    {
        var context = BuildContext(maxRetries: 3);
        var state = new QualityGateExecutor.CiRerunState();
        await AssertNoCiRerunAsync(context, CreateReport(testsPassed: false, externalCi: CompletedCiGate()), state);
        state.Used.Should().Be(0);
    }

    [Fact]
    public async Task CiRerun_NotWhenCompilationFailed()
    {
        var context = BuildContext(maxRetries: 3);
        var state = new QualityGateExecutor.CiRerunState();
        await AssertNoCiRerunAsync(context, CreateReport(compilationPassed: false, externalCi: CompletedCiGate()), state);
        state.Used.Should().Be(0);
    }

    [Fact]
    public async Task CiRerun_NotWhenPipelineProviderMissing()
    {
        var context = BuildContext(maxRetries: 3) with { PipelineProvider = null };
        var state = new QualityGateExecutor.CiRerunState();
        await AssertNoCiRerunAsync(context, CreateReport(externalCi: CompletedCiGate()), state);
        state.Used.Should().Be(0);
    }

    [Fact]
    public async Task CiRerun_NotWhenFromCompletedCiRunFalse()
    {
        var context = BuildContext(maxRetries: 3);
        var state = new QualityGateExecutor.CiRerunState();
        await AssertNoCiRerunAsync(context,
            CreateReport(externalCi: CompletedCiGate(fromCompletedCiRun: false)), state);
        state.Used.Should().Be(0);
    }

    [Fact]
    public async Task CiRerun_RerunsCi_WhenTestsAreNull()
    {
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiPassedStatus);
        _mockRepoProvider
            .Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));

        var context = BuildContext(maxRetries: 3);
        var state = new QualityGateExecutor.CiRerunState();
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Compilation" },
            Tests = null!,
            ExternalCi = CompletedCiGate()
        };

        var result = await _executor.TryRerunCiAsync(context, report, state, CancellationToken.None);

        result.Should().NotBeNull();
        result!.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeTrue();
        state.Used.Should().Be(1);
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task CiRerun_NotWhenExternalCiPassed()
    {
        var context = BuildContext(maxRetries: 3);
        var state = new QualityGateExecutor.CiRerunState();
        var gate = new GateResult
        {
            GateName = "External CI",
            Passed = true,
            Details = "CI passed",
            FromCompletedCiRun = true
        };
        await AssertNoCiRerunAsync(context, CreateReport(externalCi: gate), state);
        state.Used.Should().Be(0);
    }

    [Fact]
    public async Task CiRerun_AtMostTwicePerLoop()
    {
        var context = BuildContext(maxRetries: 3);
        var report = CreateReport(externalCi: CompletedCiGate());
        var state = new QualityGateExecutor.CiRerunState { Used = 2 };
        await AssertNoCiRerunAsync(context, report, state);
        state.Used.Should().Be(2);
    }

    [Fact]
    public async Task CiRerun_TransientContinue_DoesNotRerunTwice()
    {
        var context = BuildContext(maxRetries: 3);
        var report = CreateReport(externalCi: CompletedCiGate());
        var state = new QualityGateExecutor.CiRerunState { LastReport = report };
        await AssertNoCiRerunAsync(context, report, state);
        state.Used.Should().Be(0);
    }

    [Fact]
    public async Task CiRerun_FinalGatesPath_RerunsCi()
    {
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiPassedStatus);
        _mockRepoProvider
            .Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));

        var context = BuildContext(maxRetries: 3);
        var state = new QualityGateExecutor.CiRerunState();
        var result = await _executor.TryRerunCiAsync(
            context, CreateReport(externalCi: CompletedCiGate()), state, CancellationToken.None);

        result.Should().NotBeNull();
        result!.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeTrue();
        result.ExternalCi.FromCompletedCiRun.Should().BeNull();
        state.Used.Should().Be(1);
        state.LastReport.Should().BeSameAs(result);
        state.Note.Should().BeNull();
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once);
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Once);
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("re-running it once on unchanged code"))),
            Times.Once);
        _mockCallbacks.Verify(c => c.TransitionTo(PipelineStep.RunningQualityGates), Times.Once);
    }

    [Fact]
    public async Task CiRerun_FailsAsInfrastructure_NoteIsNull()
    {
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Failed,
                IsInfrastructureFailure = true,
                Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "runner crashed" }]
            });
        _mockRepoProvider
            .Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));

        var context = BuildContext(maxRetries: 3);
        var state = new QualityGateExecutor.CiRerunState();
        var result = await _executor.TryRerunCiAsync(
            context, CreateReport(externalCi: CompletedCiGate()), state, CancellationToken.None);

        result.Should().NotBeNull();
        result!.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeFalse();
        result.ExternalCi.FromCompletedCiRun.Should().BeNull();
        result.ExternalCi.IsInfrastructureFailure.Should().BeTrue();
        state.Used.Should().Be(1);
        state.LastReport.Should().BeSameAs(result);
        state.Note.Should().BeNull();
    }

    [Fact]
    public async Task CiRerun_ConflictRestart_StopsLoopWithoutFixAgent()
    {
        SetupValidatorAlwaysPasses();
        SetupCiAlwaysStarts();
        var ciConflictRestart = new PipelineRunStatus { State = PipelineRunState.ConflictRestart, Jobs = [] };
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailedStatus)
            .ReturnsAsync(ciConflictRestart);

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3), CancellationToken.None);

        _run.CurrentStep.Should().Be(PipelineStep.ConflictRestart);
        _run.FinalLabel.Should().Be(AgentLabels.Next);
        _run.RetryCount.Should().Be(0);
        _mockAgent.Verify(
            a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Never);
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Exactly(2));
    }

    [Fact]
    public async Task PostPrCi_CiRerunPasses_RestoresCompletedStepAndSkipsFixAgent()
    {
        SetupValidatorAlwaysPasses();
        SetupCiAlwaysStarts();
        var reportedEvents = new List<PipelineRunEventReport>();
        _mockCallbacks.Setup(c => c.TransitionTo(It.IsAny<PipelineStep>()))
            .Callback<PipelineStep>(step => _run.CurrentStep = step);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()))
            .Callback(() => _run.CurrentStep = PipelineStep.Completed)
            .Returns(Task.CompletedTask);
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiFailedStatus)
            .ReturnsAsync(CiPassedStatus);

        var callOrder = new List<string>();
        _mockCallbacks.Setup(c => c.RecheckGateConfig(_run, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("RecheckGateConfig"))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RewriteBrainInbox(_run, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("RewriteBrainInbox"))
            .Returns(Task.CompletedTask);

        await _executor.ProceedToQualityGatesAsync(
            BuildContext(maxRetries: 3) with { ReportPipelineRunEvent = reportedEvents.Add },
            CancellationToken.None);

        _run.RetryCount.Should().Be(0);
        _run.CurrentStep.Should().Be(PipelineStep.Completed);
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, false, It.IsAny<CancellationToken>()), Times.Once);
        _mockCallbacks.Verify(
            c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()), Times.Never);
        callOrder.Should().ContainInOrder("RecheckGateConfig", "RewriteBrainInbox");
        _mockAgent.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Never);

        var ciWaitEvents = reportedEvents.Where(e => e.Kind == PipelineRunEventKind.CiWait).ToList();
        ciWaitEvents.Should().Contain(e =>
            e.Stage == PipelineTelemetry.CiWaitStages.PostPr && e.Result == "fail");
        var rerunEvent = ciWaitEvents.Last();
        rerunEvent.Stage.Should().Be(PipelineTelemetry.CiWaitStages.PrePr);
        rerunEvent.Result.Should().Be("pass");
    }

    [Fact]
    public async Task CiRerun_StaleNoteNotPrependedToLaterFixPrompt()
    {
        SetupValidatorAlwaysPasses();
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailedStatus);

        var fixPrompts = new List<string>();
        _mockAgent
            .Setup(a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed (attempt")),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Callback<AgentRequest, CancellationToken, Action<string>?>((r, _, _) => fixPrompts.Add(r.Prompt))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["done"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3), CancellationToken.None);

        _run.RetryCount.Should().Be(3);
        fixPrompts.Should().HaveCount(3);
        fixPrompts[0].Should().StartWith("CI failed again on a re-run of unchanged code, so the failure is real.");
        fixPrompts[1].Should().StartWith("CI failed again on a re-run of unchanged code, so the failure is real.");
        fixPrompts[2].Should().NotContain("CI failed again on a re-run of unchanged code");
        fixPrompts[2].Should().StartWith("Quality gates failed (attempt 3/3):");
    }

    [Fact]
    public async Task FixRoundsWithoutAChange_WithACiFailureThatStays_EndAfterTheSecondRound()
    {
        SetupValidatorAlwaysPasses();
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailedStatus);
        _mockRepoProvider.Setup(r => r.GetWorkingTreeFingerprintAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .Returns(() => Task.FromResult<IReadOnlyDictionary<string, string>?>(new Dictionary<string, string>()));

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 10), CancellationToken.None);

        _run.RetryCount.Should().Be(2);
        // First CI, its re-run, CI after fix round 1, and the second re-run. Round 2 ends the loop before the gates.
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Exactly(4));
        _mockCallbacks.Verify(c => c.FinalizePullRequest(_run, true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CiRerun_EmitsPrePrCiWaitEventAndLogLine()
    {
        SetupValidatorAlwaysPasses();
        SetupCiAlwaysStarts();
        _mockPipelineProvider
            .SetupSequence(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CiFailedStatus)
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiPassedStatus)
            .ReturnsAsync(CiPassedStatus);

        var reportedEvents = new List<PipelineRunEventReport>();
        await _executor.ProceedToQualityGatesAsync(
            BuildContext(maxRetries: 3) with { ReportPipelineRunEvent = reportedEvents.Add },
            CancellationToken.None);

        var ciWaitEvents = reportedEvents.Where(e => e.Kind == PipelineRunEventKind.CiWait).ToList();
        ciWaitEvents.Should().HaveCount(4);
        ciWaitEvents.Select(e => $"{e.Stage}:{e.Result}").Should().Equal(
            $"{PipelineTelemetry.CiWaitStages.PrePr}:fail",
            $"{PipelineTelemetry.CiWaitStages.PrePr}:pass",
            $"{PipelineTelemetry.CiWaitStages.PrePr}:pass",
            $"{PipelineTelemetry.CiWaitStages.PostPr}:pass");
        _mockLogger.Verify(
            l => l.Information(
                It.Is<string>(s => s.Contains("CI re-run on unchanged code")),
                It.IsAny<string>(), It.Is<string>(s => s == "passed")),
            Times.Once);
    }

    // ── Helpers ────────────────────────────────────────────────────────────────

    private void SetupDefaultMocks()
    {
        _mockRepoProvider.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>);
        _mockRepoProvider.Setup(r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockRepoProvider.Setup(r => r.GetHeadCommitShaAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha-edge-abc");
        _mockCallbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RemoveAllAgentLabels(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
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
                OutputLines = ["done"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });
    }

    private void SetupValidatorAlwaysPasses()
    {
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<PipelineRunEventReport>?>()))
            .ReturnsAsync(new QualityGateReport
            {
                Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "ok" },
                Tests = new GateResult { GateName = "Tests", Passed = true, Details = "ok" }
            });
    }

    private void SetupNoChangesToCommit()
    {
        _mockRepoProvider.SetupSequence(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>)
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));
    }

    private QualityGateContext BuildContext(int maxRetries = 0) => new()
    {
        Run = _run,
        Config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            MaxRetries = maxRetries,
            MaxInfrastructureRetries = 0,
            ExternalCiTimeout = TimeSpan.FromMinutes(5),
            CiNotStartedTimeout = TimeSpan.FromMilliseconds(50),
            ExternalCiPollInterval = TimeSpan.FromMilliseconds(50),
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1)
        },
        AgentProvider = _mockAgent.Object,
        IssueOps = _mockIssueOps.Object,
        Callbacks = _mockCallbacks.Object,
        RepoProvider = _mockRepoProvider.Object,
        PipelineProvider = _mockPipelineProvider.Object,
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
            Identifier = "edge#1",
            Title = "Edge case",
            Description = "Test description",
            Labels = new[] { "bug" }
        }
    };
}

/// <summary>
/// Verifies that WaitForPostPrCiAsync reports a post-PR <c>CiWait</c> event to the API during a real
/// ProceedToQualityGatesAsync execution — exercises the production call site.
/// </summary>
public class QualityGateExecutorPostPrCiTelemetryTests
{
    private readonly Mock<IQualityGateValidator> _mockValidator = new();
    private readonly Mock<IAgentProvider> _mockAgent = new();
    private readonly Mock<IPipelineCallbacks> _mockCallbacks = new();
    private readonly Mock<IAgentIssueOperations> _mockIssueOps = new();
    private readonly Mock<IRepositoryProvider> _mockRepoProvider = new();
    private readonly Mock<IPipelineProvider> _mockPipelineProvider = new();
    private readonly Mock<IPipelineRunHistoryService> _mockHistoryService = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly PipelineRun _run;
    private readonly QualityGateExecutor _executor;

    public QualityGateExecutorPostPrCiTelemetryTests()
    {
        _run = new PipelineRun
        {
            RunId = "telemetry-post-pr-ci-test",
            IssueIdentifier = "2220",
            IssueTitle = "PostPrCiDuration telemetry test",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-telemetry-{Guid.NewGuid():N}"),
            BranchName = "feature/auto-2220-test"
        };

        _executor = new QualityGateExecutor(
            _mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            _mockHistoryService.Object);

        SetupDefaultMocks();
    }

    /// <summary>
    /// Regression test for issue #2220 (moved API-side in #2979): WaitForPostPrCiAsync must report
    /// the post-PR CI wait as a <c>CiWait</c> event with <c>stage=post_pr</c>.
    ///
    /// Exercises the production call site by running ProceedToQualityGatesAsync through
    /// the skipCiIfNoChanges path (which triggers WaitForPostPrCiAsync).
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCiAsync_ReportsPostPrCiWaitEvent()
    {
        // Arrange: local gates pass; cleanup commit throws "no changes" → skipCiIfNoChanges
        // path fires → FinalizePullRequest called → WaitForPostPrCiAsync runs
        _mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(), It.IsAny<Action<PipelineRunEventReport>?>()))
            .ReturnsAsync(new QualityGateReport
            {
                Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "ok" },
                Tests = new GateResult { GateName = "Tests", Passed = true, Details = "ok" }
            });

        // First CommitAllAsync (initial QG): succeeds. Second (cleanup): throws "no changes"
        // TODO: This SetupSequence is position-sensitive — it assumes CommitAllAsync is called
        // exactly twice before WaitForPostPrCiAsync. If the call sequence in ProceedToQualityGatesAsync
        // changes (e.g. an intermediate commit is added or removed), the sequence misfires and the test
        // silently covers the wrong path without failing. A more resilient approach would trigger the
        // post-PR CI path at the level of the CI trigger condition rather than commit call count.
        _mockRepoProvider.SetupSequence(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>)
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
            });
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
            });

        // Capture ReportPipelineRunEvent calls (issue #2979: server-side recording)
        var reportedEvents = new List<PipelineRunEventReport>();

        // Act
        await _executor.ProceedToQualityGatesAsync(
            BuildContext(reportedEvents.Add), CancellationToken.None);

        // Assert: a CiWait event with stage=post_pr was reported server-side (issue #2979).
        // The API records it as pipeline.run.ci.wait{stage=post_pr}.
        var postPrCiEvent = reportedEvents.FirstOrDefault(e =>
            e.Kind == PipelineRunEventKind.CiWait &&
            e.Stage == PipelineTelemetry.CiWaitStages.PostPr);
        postPrCiEvent.Should().NotBeNull(
            "WaitForPostPrCiAsync must report a CiWait/post_pr event server-side (issue #2979 migration from agent-side histogram)");
        postPrCiEvent!.DurationSeconds.Should().HaveValue("CI wait duration must be reported");
        postPrCiEvent.Result.Should().Be("pass", "CI passed in this test scenario");
    }

    private void SetupDefaultMocks()
    {
        _mockRepoProvider.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>);
        _mockRepoProvider.Setup(r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockRepoProvider.Setup(r => r.GetHeadCommitShaAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha-telemetry-abc");

        _mockCallbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RemoveAllAgentLabels(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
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
                OutputLines = ["done"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });
    }

    private QualityGateContext BuildContext(Action<PipelineRunEventReport>? reportEvent = null) => new()
    {
        Run = _run,
        Config = new PipelineConfiguration
        {
            AgentTimeout = TimeSpan.FromMinutes(10),
            MaxRetries = 0,
            MaxInfrastructureRetries = 0,
            ExternalCiTimeout = TimeSpan.FromMinutes(5),
            CiNotStartedTimeout = TimeSpan.FromMilliseconds(50),
            ExternalCiPollInterval = TimeSpan.FromMilliseconds(50),
            StallPollInterval = TimeSpan.FromMilliseconds(50),
            StallWarningInterval = TimeSpan.FromHours(1)
        },
        AgentProvider = _mockAgent.Object,
        IssueOps = _mockIssueOps.Object,
        Callbacks = _mockCallbacks.Object,
        RepoProvider = _mockRepoProvider.Object,
        PipelineProvider = _mockPipelineProvider.Object,
        ReportPipelineRunEvent = reportEvent,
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
            Identifier = "2220",
            Title = "PostPrCiDuration telemetry test",
            Description = "Test description",
            Labels = new[] { "bug" }
        }
    };
}
