using AwesomeAssertions;
using Moq;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.UnitTests.Helpers;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Direct characterization tests for <see cref="CiPollingCoordinator"/> phase methods.
/// These tests exercise the coordinator via <see cref="QualityGateExecutor"/> (which constructs
/// the coordinator internally), verifying the three CI-polling paths that were extracted from
/// <c>QualityGateExecutor.ExternalCi.cs</c> in issue #2889.
///
/// Gaps covered:
/// 1. Not-started retry exhaustion — FailureReason is set and Failed status returned
/// 2. Branch-wide already-running CI guard — waits instead of re-pushing
/// 3. MaxInfrastructureRetries exact boundary — exactly N retries before exit
/// 4. InfrastructureRetryCount isolation in post-PR CI path
/// 5. Last-minute race avoidance guard before re-push
///
/// TODO [WARNING]: The ConflictRestart path in PollCiWithNotStartedRetryAsync is not covered by
/// any of these tests. This path is one of the two early-exit branches in both
/// PollCiWithNotStartedRetryAsync (mergeability check → CheckForMergeConflictAsync) and
/// HandleBranchMovedRetryLoopAsync. The issue prerequisites require pinning CI-polling paths
/// before refactoring; a silent regression (e.g. moved/skipped conflict check) would not be
/// caught. Consider adding a Gap 6 test: stub IsPullRequestBehindBaseAsync to return Conflicted
/// and verify that AppendExternalCiIfNeededAsync returns a ConflictRestart report without
/// pushing an empty commit.
/// </summary>
public class CiPollingCoordinatorTests
{
    private readonly Mock<IPipelineCallbacks> _mockCallbacks;
    private readonly Mock<IAgentIssueOperations> _mockIssueOps;
    private readonly Mock<IRepositoryProvider> _mockRepoProvider;
    private readonly Mock<IPipelineProvider> _mockPipelineProvider;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly QualityGateExecutor _executor;

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "OK" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "OK" }
    };

    public CiPollingCoordinatorTests()
    {
        _mockCallbacks = new Mock<IPipelineCallbacks>();
        _mockIssueOps = new Mock<IAgentIssueOperations>();
        _mockRepoProvider = new Mock<IRepositoryProvider>();
        _mockPipelineProvider = new Mock<IPipelineProvider>();
        _mockLogger = new Mock<Serilog.ILogger>();

        _executor = new QualityGateExecutor(
            new Mock<IQualityGateValidator>().Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object);

        SetupDefaultMocks();
    }

    // ── Gap 1: PollCiWithNotStartedRetryAsync — not-started retry exhaustion ──

    /// <summary>
    /// When CI never starts after CiNotStartedMaxRetries empty-commit pushes,
    /// PollCiWithNotStartedRetryAsync should:
    ///   - Return a Failed status (not block on WaitForCompletionAsync)
    ///   - Set run.FailureReason to "CI never started after N retries"
    ///   - Push exactly CiNotStartedMaxRetries empty commits (one per retry attempt, not on exhaustion)
    /// </summary>
    [Fact]
    public async Task WhenCiNeverStarts_AfterMaxRetries_SetFailureReasonAndReturnsFailed()
    {
        const int maxRetries = 2;
        var run = CreateRun();
        // No PR number — skip mergeability check
        run.PullRequestNumber = null;

        var context = BuildContext(run, ciNotStartedMaxRetries: maxRetries);

        // GetRunStatusAsync always returns Pending (CI never starts)
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Pending,
                Jobs = new List<PipelineJobResult>()
            });

        var result = await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        // Must return failed gate — not a timeout or error
        result.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeFalse();
        result.ExternalCi.GateName.Should().Be("External CI");

        // FailureReason must be set
        run.FailureReason.Should().NotBeNullOrEmpty();
        run.FailureReason.Should().Contain("CI never started after");
        run.FailureReason.Should().Contain(maxRetries.ToString());

        // WaitForCompletionAsync must NOT have been called — deterministic failure path
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "must not call WaitForCompletionAsync when CI never started");

        // Exactly maxRetries empty commits pushed (one per non-final retry attempt)
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Exactly(maxRetries),
            "must push one empty commit per retry attempt (not on the exhaustion pass)");
    }

    /// <summary>
    /// Each empty-commit re-trigger must fire a <see cref="PipelineRunEventKind.CiNotStartedRetrigger"/>
    /// event via <see cref="QualityGateContext.ReportPipelineRunEvent"/> immediately after the push.
    /// This is the key acceptance criterion: "a run stuck in the CI-not-started loop shows up within
    /// one re-trigger interval" (issue #2979). Without this test, removing or misplacing the Invoke call
    /// in PollCiWithNotStartedRetryAsync would silently break CI re-trigger observability.
    /// </summary>
    [Fact]
    public async Task WhenCiNeverStarts_EachRetriggerPushFiresServerSideReportEvent()
    {
        const int maxRetries = 3;
        var run = CreateRun();
        run.PullRequestNumber = null;

        var reportedEvents = new List<PipelineRunEventReport>();
        var context = BuildContextWithReporting(run, ciNotStartedMaxRetries: maxRetries, reportEvent: reportedEvents.Add);

        // GetRunStatusAsync always returns Pending (CI never starts)
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Pending,
                Jobs = new List<PipelineJobResult>()
            });

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        // One CiNotStartedRetrigger event must be fired per empty-commit push (maxRetries events total)
        var retrigerEvents = reportedEvents
            .Where(e => e.Kind == PipelineRunEventKind.CiNotStartedRetrigger)
            .ToList();

        retrigerEvents.Should().HaveCount(maxRetries,
            $"one CiNotStartedRetrigger event must be reported per empty-commit push (expected {maxRetries}, one per retry attempt before exhaustion check)");
    }

    // ── Gap 2: PollCiWithNotStartedRetryAsync — already-running branch guard ──

    /// <summary>
    /// When CI is already running on a prior SHA of the branch (detected in the branch-wide check),
    /// PollCiWithNotStartedRetryAsync should wait for completion instead of pushing a re-trigger
    /// commit. No additional empty commit should be pushed.
    /// </summary>
    [Fact]
    public async Task WhenCiAlreadyRunningOnBranch_WaitsForCompletionWithoutRepush()
    {
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContext(run, ciNotStartedMaxRetries: 1);

        // SHA-specific check always returns Pending (no runs for our SHA yet)
        // Branch-wide check returns Running (CI running on a prior SHA)
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((BranchName _, string? sha, CancellationToken _) =>
                sha == null
                    ? new PipelineRunStatus
                    {
                        State = PipelineRunState.Running,
                        Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
                    }
                    : new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        _mockPipelineProvider.Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
            });

        var result = await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        result.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeTrue("CI was running and then passed");

        // WaitForCompletionAsync must be called with null SHA (branch-wide wait)
        // TODO [WARNING] (TestQualityReviewer): This is the only Verify call in the test suite that pins
        // the exact BranchName value for a provider method. All other Verify calls use It.IsAny<BranchName>(),
        // which would not catch accidental transposition of the branch and SHA arguments. Consider adding
        // specific-value Verify calls to GetRunStatusAsync and DeleteBranchAsync tests as well.
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                (BranchName)run.BranchName!, null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "must wait on null-SHA (branch-wide) when CI already running on a prior SHA");

        // No empty re-trigger commit should be pushed
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Never,
            "must NOT push a re-trigger commit when CI is already running");
    }

    // ── Gap 3: PollAndHandleInfraRetryAsync — MaxInfrastructureRetries exact boundary ──

    /// <summary>
    /// Verifies that the infrastructure-retry loop stops after exactly MaxInfrastructureRetries
    /// retries. With MaxInfrastructureRetries = 2, a run that always fails with an infra error
    /// must see exactly 3 WaitForCompletionAsync calls: initial poll + 2 retries.
    /// </summary>
    [Fact]
    public async Task InfraRetryLoop_StopsAfterExactlyMaxInfrastructureRetries()
    {
        const int maxInfraRetries = 2;
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContext(run, maxInfraRetries: maxInfraRetries);

        // GetRunStatusAsync returns non-Pending so WaitForCiRunsToAppearAsync passes through
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
            });

        // All WaitForCompletionAsync calls return infrastructure failure
        var infraFailure = new PipelineRunStatus
        {
            State = PipelineRunState.Failed,
            Jobs = [new()
            {
                Name = "build",
                State = PipelineRunState.Failed,
                LogContent = "lost communication with the server"
            }]
        };
        _mockPipelineProvider.Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(infraFailure);

        // Empty commits for infra retries
        _mockRepoProvider.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>);

        var result = await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        result.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeFalse();

        // 1 initial call + exactly maxInfraRetries retry calls
        // TODO [WARNING]: This mock stubs all WaitForCompletionAsync calls uniformly to infraFailure,
        // so the initial poll and every retry are indistinguishable. If the coordinator ever uses a
        // different call path (e.g. different overload or SHA argument) for the initial poll vs. a retry
        // poll, the Times.Exactly count would silently remain the same while the implementation diverged.
        // Consider making the initial call and retry calls distinguishable (e.g. via SHA argument
        // matching) and asserting failure details that can only come from the infra-retry classification.
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Exactly(1 + maxInfraRetries),
            $"must call WaitForCompletionAsync exactly {1 + maxInfraRetries} times (1 initial + {maxInfraRetries} retries)");

        run.InfrastructureRetryCount.Should().Be(maxInfraRetries);
    }

    // ── Gap 4: WaitForPostPrCiAsync — InfrastructureRetryCount isolation ──

    /// <summary>
    /// Verifies that WaitForPostPrCiAsync resets InfrastructureRetryCount to 0 before polling
    /// (so post-PR CI gets its own budget) and restores the prior count afterward (so the run
    /// summary reflects the total infra retries across both pre-PR and post-PR CI polls).
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCi_ResetsAndRestoresInfrastructureRetryCount()
    {
        const int priorInfraRetries = 2;
        const int maxInfraRetries = 3;

        var mockValidator = new Mock<IQualityGateValidator>();
        var mockAgent = new Mock<IAgentProvider>();
        var mockHistoryService = new Mock<IPipelineRunHistoryService>();

        mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new QualityGateReport
            {
                Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "ok" },
                Tests = new GateResult { GateName = "Tests", Passed = true, Details = "ok" }
            });

        var executor = new QualityGateExecutor(
            mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            mockHistoryService.Object);

        // Commit sequence: first succeeds (pre-PR CI), second throws no-changes (cleanup skip)
        // TODO [WARNING]: This test uses SetupSequence on CommitAllAsync to steer the orchestrator
        // through the pre-PR CI → cleanup → post-PR CI pipeline path. If the orchestrator adds a new
        // CommitAllAsync call before the post-PR CI phase (e.g. a new pipeline step), the sequence
        // misaligns: the "no-changes" exception fires at the wrong point and the test either fails for
        // the wrong reason or passes vacuously. Additionally, if PipelineProvider is null or BranchName
        // is empty, WaitForPostPrCiAsync returns early leaving InfrastructureRetryCount unchanged —
        // the assertion would then pass without the post-PR CI path having executed. To make this test
        // more robust, add explicit assertions that WaitForCompletionAsync was called at least twice
        // (once pre-PR, once post-PR) to confirm the post-PR CI path ran.
        _mockRepoProvider.SetupSequence(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>() as IReadOnlyList<string>)
            .ThrowsAsync(new InvalidOperationException("No changes to commit"));

        // GetRunStatusAsync returns Running so WaitForCiRunsToAppearAsync passes through
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
            });

        // All CI calls pass
        _mockPipelineProvider.Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
            });

        SetupDefaultCallbackMocks();
        mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());
        mockAgent.Setup(a => a.GetHealthStatus()).Returns(new AgentHealthStatus { IsExecuting = false });
        mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["done"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });

        var run = new PipelineRun
        {
            RunId = "infra-count-isolation-test",
            IssueIdentifier = "2889",
            IssueTitle = "InfraRetryCount isolation",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-infracount-{Guid.NewGuid():N}"),
            BranchName = "feature/auto-2889-infracount-test",
            InfrastructureRetryCount = priorInfraRetries  // simulate pre-PR CI already consumed 2 retries
        };

        var context = new QualityGateContext
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                MaxRetries = 0,
                MaxInfrastructureRetries = maxInfraRetries,
                ExternalCiTimeout = TimeSpan.FromMinutes(5),
                CiNotStartedTimeout = TimeSpan.FromMilliseconds(50),
                ExternalCiPollInterval = TimeSpan.FromMilliseconds(50),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1)
            },
            AgentProvider = mockAgent.Object,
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
                Identifier = "2889",
                Title = "InfraRetryCount isolation",
                Description = "test",
                Labels = []
            }
        };

        await executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        // After post-PR CI completes, InfrastructureRetryCount must be restored to the prior value
        // (priorInfraRetries + 0 post-PR retries = priorInfraRetries, since CI passed).
        run.InfrastructureRetryCount.Should().Be(priorInfraRetries,
            "WaitForPostPrCiAsync must restore the prior InfrastructureRetryCount after post-PR CI completes");
    }

    // ── Gap 4b: WaitForPostPrCiAsync — IsInfrastructureFailure propagation (issue #3843) ──

    /// <summary>
    /// Regression test for issue #3843: when <c>PollAndHandleInfraRetryAsync</c> returns a
    /// <see cref="PipelineRunStatus"/> with <see cref="PipelineRunStatus.IsInfrastructureFailure"/>
    /// set to <c>true</c>, <c>WaitForPostPrCiAsync</c> must propagate that flag onto the returned
    /// <see cref="GateResult.IsInfrastructureFailure"/>. Without propagation, the CI-never-started
    /// short-circuit in <c>RunRetryLoopAsync</c> never fires after post-PR CI, and the LLM fix agent
    /// is invoked against an infrastructure problem it cannot resolve.
    /// </summary>
    [Fact]
    public async Task WaitForPostPrCiAsync_WhenCiStatusIsInfrastructureFailure_GateHasIsInfrastructureFailureTrue()
    {
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContextForPostPrCi(run);

        // GetRunStatusAsync returns Running so WaitForCiRunsToAppearAsync passes through immediately
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
            });

        // CI completes with a failure flagged as infrastructure failure
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Failed,
                IsInfrastructureFailure = true,
                Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "runner lost" }]
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore: null, CancellationToken.None);

        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeFalse("infrastructure failure is still a failure");
        report.ExternalCi!.IsInfrastructureFailure.Should().BeTrue(
            "IsInfrastructureFailure must be propagated from PipelineRunStatus to the post-PR ExternalCi gate");
    }

    // ── Gap 5: PollCiWithNotStartedRetryAsync — last-minute race guard ──

    /// <summary>
    /// Verifies the last-minute race-avoidance guard: when GetRunStatusAsync (SHA-specific)
    /// returns a non-Pending state just before an empty-commit push, WaitForCompletionAsync
    /// is called immediately without pushing an empty commit.
    /// </summary>
    [Fact]
    public async Task WhenCiAppearsJustBeforeRepush_SkipsEmptyCommitAndWaitsForCompletion()
    {
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContext(run, ciNotStartedMaxRetries: 1);

        // WaitForCiRunsToAppearAsync uses GetRunStatusAsync with non-null SHA → Pending (no runs yet)
        // The last-check guard also calls GetRunStatusAsync with the specific SHA → Running (just appeared)
        // Branch-wide check (SHA=null) is never reached when SHA-specific returns non-Pending
        // TODO [WARNING]: This test uses a shared callCount to distinguish the WaitForCiRunsToAppearAsync
        // poll from the last-check guard call. With CiNotStartedTimeout = 50ms and ExternalCiPollInterval
        // = 50ms, the polling loop may fire more than once before the timeout expires, causing callCount
        // to reach 2 inside WaitForCiRunsToAppearAsync rather than at the last-check guard. The test
        // would then pass by testing "CI appeared during the appearance-wait" rather than the documented
        // "CI appeared just before re-push" path. To make the path deterministic, set CiNotStartedTimeout
        // to ~1ms and ExternalCiPollInterval to a larger value (e.g. 500ms) so the appearance-wait exits
        // after exactly one poll and the second GetRunStatusAsync call is unambiguously the last-check guard.
        var callCount = 0;
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((BranchName _, string? sha, CancellationToken _) =>
            {
                var call = Interlocked.Increment(ref callCount);
                // First call from WaitForCiRunsToAppearAsync → Pending (CI not started)
                // Second call (last-check guard before re-push) → Running (race caught)
                if (sha != null && call >= 2)
                    return new PipelineRunStatus
                    {
                        State = PipelineRunState.Running,
                        Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
                    };

                return new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] };
            });

        _mockPipelineProvider.Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
            });

        var result = await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        result.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeTrue("CI was caught by the last-check race guard and then passed");

        // No empty re-trigger commit should be pushed when the race is caught
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Never,
            "must NOT push a re-trigger commit when the last-check guard catches CI appearing");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void SetupDefaultMocks()
    {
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
            .ReturnsAsync("sha-head-test");
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(
                It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private void SetupDefaultCallbackMocks()
    {
        _mockCallbacks.Setup(c => c.CreateDraftPrIfNotExists(
                It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.SwapAgentLabel(
                It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.RemoveAllAgentLabels(
                It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.FinalizePullRequest(
                It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockIssueOps.Setup(o => o.SwapLabelAsync(
                It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private static PipelineRun CreateRun() => new()
    {
        RunId = "coordinator-test",
        IssueIdentifier = "2889",
        IssueTitle = "CiPollingCoordinator tests",
        IssueProviderConfigId = "ip-1",
        RepoProviderConfigId = "rp-1",
        WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-coord-{Guid.NewGuid():N}"),
        BranchName = "feature/auto-2889-coordinator-test"
    };

    private QualityGateContext BuildContext(
        PipelineRun run,
        int ciNotStartedMaxRetries = 1,
        int maxInfraRetries = 0) => new()
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                MaxRetries = 0,
                MaxInfrastructureRetries = maxInfraRetries,
                ExternalCiTimeout = TimeSpan.FromMinutes(5),
                CiNotStartedTimeout = TimeSpan.FromMilliseconds(50),
                CiNotStartedMaxRetries = ciNotStartedMaxRetries,
                ExternalCiPollInterval = TimeSpan.FromMilliseconds(50),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1)
            },
            AgentProvider = new Mock<IAgentProvider>().Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            RepoProvider = _mockRepoProvider.Object,
            PipelineProvider = _mockPipelineProvider.Object,
            QualityGateConfigs = new List<QualityGateConfiguration>()
        };

    /// <summary>
    /// Variant of <see cref="BuildContext"/> that wires <see cref="QualityGateContext.ReportPipelineRunEvent"/>
    /// to allow tests to capture server-side pipeline run events (issue #2979).
    /// </summary>
    private QualityGateContext BuildContextWithReporting(
        PipelineRun run,
        Action<PipelineRunEventReport> reportEvent,
        int ciNotStartedMaxRetries = 1,
        int maxInfraRetries = 0)
    {
        var ctx = BuildContext(run, ciNotStartedMaxRetries, maxInfraRetries);
        return ctx with { ReportPipelineRunEvent = reportEvent };
    }

    // ── Issue #2954: PR state checks in CI polling loop ───────────────────────

    /// <summary>
    /// When PR is merged mid-loop, CheckPullRequestStillOpenAsync returns PrMerged.
    /// No further CommitAllAsync (empty re-trigger commits) or PushBranchAsync should be called
    /// after detection. The initial commit of actual changes (before CI polling) is expected.
    /// </summary>
    // TODO [WARNING] (TestQualityReviewer): This test validates the first-iteration exit path, not a true mid-loop
    // scenario. GetPullRequestStateAsync always returns Merged, so detection fires on attempt 0 before any empty
    // commit is pushed. The actual mid-loop scenario — where N-1 iterations push empty commits and iteration N
    // detects the merge — is untested. Add a test where GetPullRequestStateAsync returns Open on the first N-1
    // calls and Merged on call N, verifying no further commits are pushed after detection.
    [Fact]
    public async Task PrMergedMidLoop_NoFurtherCommitOrPush_TerminatesSucceeded()
    {
        var run = CreateRun();
        run.PullRequestNumber = "42";

        var context = BuildContext(run, ciNotStartedMaxRetries: 2);

        // CI never starts
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // PR state: returns Merged on first call
        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Merged);

        var result = await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        // Must set terminal state
        run.CurrentStep.Should().Be(PipelineStep.PrMerged);
        run.FinalLabel.Should().BeNull("merged PR run has no error label");

        // No empty re-trigger commit (allowEmpty: true) should be pushed after PR merge detection
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Never,
            "must NOT push an empty re-trigger commit after detecting a merged PR");
    }

    /// <summary>
    /// When PR is closed mid-loop, run should terminate as Cancelled.
    /// </summary>
    [Fact]
    public async Task PrClosedMidLoop_TerminatesCancelled()
    {
        var run = CreateRun();
        run.PullRequestNumber = "43";

        var context = BuildContext(run, ciNotStartedMaxRetries: 2);

        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(43, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Closed);

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        run.CurrentStep.Should().Be(PipelineStep.PrClosed);
        run.FinalLabel.Should().Be(AgentLabels.Cancelled);
    }

    /// <summary>
    /// <c>BuildPrMergedStatus</c> must stamp <c>CompletedAt</c> (via <c>MarkCompleted()</c>) before it
    /// calls <c>callbacks.TransitionTo(PrMerged)</c>. A concurrent reader that observes
    /// <c>CurrentStep = PrMerged</c> must never see <c>CompletedAt = null</c>.
    ///
    /// This test captures <c>run.CompletedAtOffset</c> at the moment <c>TransitionTo</c> fires and
    /// asserts it is not null.  With the broken ordering (MarkCompleted after TransitionTo), the value
    /// is null at that point and the assertion fails.
    /// </summary>
    [Fact]
    public async Task PrMergedMidLoop_CompletedAtIsStampedBeforeTransitionTo()
    {
        var run = CreateRun();
        run.PullRequestNumber = "42";

        var context = BuildContext(run, ciNotStartedMaxRetries: 2);

        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Merged);

        // Capture run.CompletedAtOffset at the moment TransitionTo(PrMerged) fires.
        // If MarkCompleted() was called beforehand this will be non-null; if called after it will be null.
        // TODO [WARNING] (TestQualityReviewer): This hook fires at TransitionTo time, not at the moment
        // run.CurrentStep is set. A partial regression that ordered CurrentStep; MarkCompleted(); TransitionTo()
        // would yield a non-null value here and pass, while the race window (CurrentStep visible before CompletedAt
        // is stamped) would still exist. A fully discriminating test would require intercepting the CurrentStep
        // setter, which is not possible because PipelineRun is sealed.
        DateTimeOffset? capturedCompletedAt = null;
        _mockCallbacks.Setup(c => c.TransitionTo(PipelineStep.PrMerged))
            .Callback(() => capturedCompletedAt = run.CompletedAtOffset);

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        capturedCompletedAt.Should().NotBeNull(
            "MarkCompleted() must be called before TransitionTo(PrMerged) so CompletedAt is already " +
            "stamped when concurrent readers observe CurrentStep = PrMerged");
    }

    /// <summary>
    /// <c>BuildPrClosedStatus</c> must stamp <c>CompletedAt</c> (via <c>MarkCompleted()</c>) before it
    /// calls <c>callbacks.TransitionTo(PrClosed)</c>.
    ///
    /// This test captures <c>run.CompletedAtOffset</c> at the moment <c>TransitionTo</c> fires and
    /// asserts it is not null.  With the broken ordering (MarkCompleted after TransitionTo), the value
    /// is null at that point and the assertion fails.
    /// </summary>
    [Fact]
    public async Task PrClosedMidLoop_CompletedAtIsStampedBeforeTransitionTo()
    {
        var run = CreateRun();
        run.PullRequestNumber = "43";

        var context = BuildContext(run, ciNotStartedMaxRetries: 2);

        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(43, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Closed);

        // Capture run.CompletedAtOffset at the moment TransitionTo(PrClosed) fires.
        // TODO [WARNING] (TestQualityReviewer): Same partial-regression gap as PrMergedMidLoop_CompletedAtIsStampedBeforeTransitionTo:
        // the check is at TransitionTo time, not at the moment run.CurrentStep is set. A partial regression
        // ordering CurrentStep; MarkCompleted(); TransitionTo() would still pass. Full discrimination requires
        // intercepting the CurrentStep setter, which is not possible because PipelineRun is sealed.
        DateTimeOffset? capturedCompletedAt = null;
        _mockCallbacks.Setup(c => c.TransitionTo(PipelineStep.PrClosed))
            .Callback(() => capturedCompletedAt = run.CompletedAtOffset);

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        capturedCompletedAt.Should().NotBeNull(
            "MarkCompleted() must be called before TransitionTo(PrClosed) so CompletedAt is already " +
            "stamped when concurrent readers observe CurrentStep = PrClosed");
    }

    /// <summary>
    /// When PR state returns Open, the existing re-push behavior is unchanged.
    /// </summary>
    [Fact]
    public async Task PrOpen_CiNeverStarts_StillPushesEmptyCommit()
    {
        var run = CreateRun();
        run.PullRequestNumber = "44";

        var context = BuildContext(run, ciNotStartedMaxRetries: 1);

        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // PR is still open
        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(44, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Open);

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        // Empty commit must still be pushed when PR is open
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            // TODO [WARNING] (TestQualityReviewer): Times.AtLeastOnce is weaker than needed. With ciNotStartedMaxRetries: 1
            // the loop runs attempt 0 (push) then attempt 1 (exhaustion exit) — only one empty commit should be pushed.
            // Using Times.AtLeastOnce means a regression pushing multiple commits per iteration would not be caught.
            // Consider using Times.Once here.
            Times.AtLeastOnce,
            "must push empty commit when PR is still open and CI never started");
    }

    /// <summary>
    /// When PullRequestNumber is null but LinkedPullRequest.Number = 42, both
    /// CheckForMergeConflictAsync and CheckPullRequestStillOpenAsync must use number 42.
    /// </summary>
    [Fact]
    public async Task PrNumberResolvedFromLinkedPullRequest_WhenPullRequestNumberIsNull()
    {
        var run = CreateRun();
        run.PullRequestNumber = null;
        run.LinkedPullRequest = new LinkedPullRequest
        {
            Number = 42,
            BranchName = "feature/auto-42-linked",
            Url = "https://github.com/org/repo/pull/42",
            IsDraft = false
        };

        var context = BuildContext(run, ciNotStartedMaxRetries: 1);

        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // PR state returns Merged to confirm the call was made with number 42
        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Merged);

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        // GetPullRequestStateAsync must be called with 42 (resolved from LinkedPullRequest.Number)
        _mockRepoProvider.Verify(
            r => r.GetPullRequestStateAsync(42, It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "GetPullRequestStateAsync must be called with number from LinkedPullRequest when PullRequestNumber is null");

        // IsPullRequestBehindBaseAsync (conflict check) must also be called with 42
        // TODO [WARNING] (TestQualityReviewer): Times.AtLeastOnce is sufficient to confirm the number is used,
        // but does not rule out additional calls with a different number. The mock setup already constrains the
        // call to number 42 (GetPullRequestStateAsync returns Merged, terminating the loop on the first iteration
        // where the PR-state check fires), so in practice only one call is made. Consider using Times.Once to pin
        // the expected call count and catch regressions where the conflict check is called with a wrong number.
        _mockRepoProvider.Verify(
            r => r.IsPullRequestBehindBaseAsync(42, It.IsAny<CancellationToken>()),
            Times.AtLeastOnce,
            "IsPullRequestBehindBaseAsync must also use the LinkedPullRequest number");
    }

    /// <summary>
    /// When GetPullRequestStateAsync throws, the loop should continue (fail-open) and push
    /// an empty commit as if the PR were still open.
    /// </summary>
    [Fact]
    public async Task PrStateQueryThrows_FailOpen_LoopContinues()
    {
        var run = CreateRun();
        run.PullRequestNumber = "45";

        var context = BuildContext(run, ciNotStartedMaxRetries: 1);

        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // Simulate a transient provider error
        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(45, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection reset by peer"));

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        // Loop must continue and push empty commit — fail-open behavior
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.AtLeastOnce,
            "must still push empty commit when PR state query throws (fail-open)");
    }

    /// <summary>
    /// CI never started exhaustion: FailureCategory must be InfrastructureFailure
    /// and IsInfrastructureFailure must be true on the returned gate result.
    /// </summary>
    // TODO [WARNING] (TestQualityReviewer): This test uses MaxRetries = 0 (the BuildContext default), so RunRetryLoopAsync
    // is never entered and the IsInfrastructureFailure short-circuit guard in RetryLoop.cs:366 is not exercised.
    // This only verifies the flag is *set*, not that the LLM fix agent is *skipped*. See companion test
    // NotStartedExhaustion_WithMaxRetriesEnabled_DoesNotInvokeRetryAgent below, which goes through
    // ProceedToQualityGatesAsync with MaxRetries = 1 and verifies the agent is never called.
    [Fact]
    public async Task NotStartedExhaustion_SetsInfrastructureFailureCategory()
    {
        const int maxRetries = 1;
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContext(run, ciNotStartedMaxRetries: maxRetries);

        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        var result = await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        result.ExternalCi.Should().NotBeNull();
        result.ExternalCi!.Passed.Should().BeFalse();

        // The failure category must be InfrastructureFailure
        run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure,
            "CI-never-started exhaustion is an infrastructure failure, not a code-level failure");

        // The gate result must carry the IsInfrastructureFailure flag
        result.ExternalCi.IsInfrastructureFailure.Should().BeTrue(
            "IsInfrastructureFailure must propagate to GateResult so RunRetryLoopAsync can short-circuit");
    }

    /// <summary>
    /// Issue #2954 acceptance criterion: "CI never started exhaustion never triggers an LLM fix attempt."
    /// Goes through the full <see cref="QualityGateExecutor.ProceedToQualityGatesAsync"/> path with
    /// <c>MaxRetries = 1</c> so <c>RunRetryLoopAsync</c> is entered. Verifies the
    /// <c>IsInfrastructureFailure</c> guard breaks the loop before <c>IAgentProvider.ExecuteAsync</c>
    /// is called with a retry-fix prompt.
    /// </summary>
    [Fact]
    public async Task NotStartedExhaustion_WithMaxRetriesEnabled_DoesNotInvokeRetryAgent()
    {
        // Use a dedicated validator + agent mock so we can assert on ExecuteAsync precisely.
        var mockValidator = new Mock<IQualityGateValidator>();
        var mockAgent = new Mock<IAgentProvider>();
        var mockHistoryService = new Mock<IPipelineRunHistoryService>();

        var run = CreateRun();
        run.PullRequestNumber = null;

        // Validator returns a passing compilation/tests report — CI polling is what fails.
        mockValidator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(PassingReport);

        // CI never starts.
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // Agent returns a valid result for any call (e.g. the feedback-collection call).
        mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = false });
        mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["{}"],
                Usage = new TokenUsage { InputTokens = 10, OutputTokens = 5 }
            });

        mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());

        SetupDefaultCallbackMocks();
        _mockCallbacks.Setup(c => c.FinalizePullRequest(
                It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _mockCallbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
            .Returns(Task.CompletedTask);

        var executor = new QualityGateExecutor(
            mockValidator.Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            mockHistoryService.Object);

        var context = new QualityGateContext
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                // MaxRetries = 1 ensures RunRetryLoopAsync is entered and its guard is exercised.
                MaxRetries = 1,
                MaxInfrastructureRetries = 0,
                ExternalCiTimeout = TimeSpan.FromMinutes(5),
                CiNotStartedTimeout = TimeSpan.FromMilliseconds(50),
                CiNotStartedMaxRetries = 1,
                ExternalCiPollInterval = TimeSpan.FromMilliseconds(50),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1),
                TransientRetryDelay = TimeSpan.Zero
            },
            AgentProvider = mockAgent.Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            RepoProvider = _mockRepoProvider.Object,
            PipelineProvider = _mockPipelineProvider.Object,
            QualityGateConfigs = new List<QualityGateConfiguration>()
        };

        await executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        // run.RetryCount must be 0: it is only incremented inside RunFixAgentIterationAsync, which
        // must never be reached because the IsInfrastructureFailure guard breaks the loop first.
        run.RetryCount.Should().Be(0,
            "IsInfrastructureFailure guard must break the loop before RunFixAgentIterationAsync is called");

        // No prompt containing 'Quality gates failed' (the retry-fix prompt signature) must be
        // dispatched. The feedback-collection prompt contains 'Pipeline Failure Feedback' — its
        // possible call is excluded from this assertion so the test is not sensitive to that path.
        mockAgent.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<string>?>()),
            Times.Never,
            "the retry-fix agent must never be invoked for a CI-never-started infrastructure failure");
    }

    // ── Issue #3912: exact-SHA queries accept pre-mark-ready runs ─────────────

    /// <summary>
    /// Regression test for issue #3912: when a CI run for the exact head SHA already completed
    /// (Passed) before <c>notBefore</c> was captured, <c>WaitForCiRunsToAppearAsync</c> must
    /// accept it immediately — the SHA identity already guarantees we are looking at the correct
    /// commit, so <c>notBefore</c> is not applied to exact-SHA queries.
    ///
    /// Before the fix (issue #3114's guard was too broad): pre-mark-ready runs on the exact head
    /// SHA were filtered, causing a 15-minute timeout followed by a redundant re-trigger commit.
    ///
    /// Scenario:
    ///   - First GetRunStatusAsync call: Passed, StartedAt = one minute ago (before notBefore)
    ///   - WaitForCompletionAsync: Passed
    /// Expected: CI gate passes immediately using the pre-mark-ready run on the exact head SHA;
    /// the second mock response (Running) is never reached.
    /// </summary>
    [Fact]
    public async Task PostPrCi_HeadShaHasCompletedRunFromBeforeMarkReady_AcceptsAndPasses()
    {
        var notBefore = DateTime.UtcNow;
        var run = CreateRun();
        run.PullRequestNumber = null;

        // externalCiPollInterval: TimeSpan.Zero so the grace delay in WaitForPostPrCiAsync
        // does not add test latency. ciNotStartedTimeout long enough for at least one poll.
        var context = BuildContextForPostPrCi(run,
            ciNotStartedTimeout: TimeSpan.FromSeconds(10),
            externalCiPollInterval: TimeSpan.Zero);

        var callCount = 0;
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                var call = Interlocked.Increment(ref callCount);
                // First call: push-event CI already done, started BEFORE notBefore.
                // After the fix: accepted immediately (exact-SHA query, notBefore not applied).
                if (call == 1)
                    return new PipelineRunStatus
                    {
                        State = PipelineRunState.Passed,
                        Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                        StartedAt = notBefore.AddMinutes(-1)
                    };
                // Subsequent calls would only be reached if the first were incorrectly filtered.
                return new PipelineRunStatus
                {
                    State = PipelineRunState.Running,
                    Jobs = [new() { Name = "build", State = PipelineRunState.Running }],
                    StartedAt = notBefore.AddSeconds(1)
                };
            });

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = notBefore.AddSeconds(5)
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore, CancellationToken.None);

        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeTrue(
            "pre-mark-ready run on the exact head SHA must be accepted (issue #3912 fix)");

        // WaitForCompletionAsync must have been called exactly once (for the pre-mark-ready run
        // that was accepted immediately — not after waiting for a second run to appear).
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "WaitForCompletionAsync must be called once the pre-mark-ready run is accepted (issue #3912 fix)");

        // Discriminator for regression detection: with the fix, the pre-mark-ready Passed run is
        // accepted on the FIRST GetRunStatusAsync call (exact-SHA, notBefore not applied), so the
        // polling loop exits after one poll. If the fix were reverted, the first call would be
        // filtered and the loop would continue, making a second GetRunStatusAsync call. Times.Once
        // fails in the regressed case (where the second, post-mark-ready Running status is needed).
        _mockPipelineProvider.Verify(
            p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once,
            "GetRunStatusAsync must be called exactly once — the pre-mark-ready run must be accepted on the first poll");
    }

    /// <summary>
    /// Issue #3912 acceptance criterion 1: when the exact head SHA has a completed Passed CI run
    /// that started before mark-ready, the post-PR CI gate must pass immediately without pushing
    /// any re-trigger commit. The push-event CI result on the exact head SHA is authoritative.
    /// </summary>
    [Fact]
    public async Task PostPrCi_HeadShaHasCompletedRunFromBeforeMarkReady_UsesItWithoutReTrigger()
    {
        var notBefore = DateTime.UtcNow;
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContextForPostPrCi(run, externalCiPollInterval: TimeSpan.Zero);

        // Exact-SHA query returns Passed with StartedAt before mark-ready.
        // After the fix: accepted immediately (notBefore not applied to exact-SHA queries).
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = notBefore.AddMinutes(-10)
            });

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = notBefore.AddMinutes(-10)
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore, CancellationToken.None);

        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeTrue(
            "pre-mark-ready passed run on exact head SHA must satisfy the post-PR CI gate");

        // No re-trigger commit must be pushed.
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(),
                It.Is<string>(msg => msg.StartsWith("chore: re-trigger CI")),
                It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Never,
            "must not push a re-trigger commit when head SHA has a completed CI run");
    }

    /// <summary>
    /// Issue #3912 acceptance criterion 2: when the exact head SHA has a completed Failed CI run
    /// that started before mark-ready, the post-PR CI gate must fail without pushing any
    /// re-trigger commit. A failed result on the exact head SHA must still be surfaced.
    /// </summary>
    [Fact]
    public async Task PostPrCi_HeadShaHasCompletedFailedRunFromBeforeMarkReady_GateFails()
    {
        var notBefore = DateTime.UtcNow;
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContextForPostPrCi(run, externalCiPollInterval: TimeSpan.Zero);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Failed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "Test regression" }],
                StartedAt = notBefore.AddMinutes(-10)
            });

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Failed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Failed, FailureReason = "Test regression" }],
                StartedAt = notBefore.AddMinutes(-10)
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore, CancellationToken.None);

        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeFalse(
            "pre-mark-ready failed run on exact head SHA must surface as a CI gate failure");

        // No re-trigger commit must be pushed.
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(),
                It.Is<string>(msg => msg.StartsWith("chore: re-trigger CI")),
                It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Never,
            "must not push a re-trigger commit when head SHA has a completed (failed) CI run");
    }

    /// <summary>
    /// Issue #3912 acceptance criterion 3: when the exact head SHA has no runs (Pending, zero jobs)
    /// but the branch-wide query returns a Passed run that started BEFORE mark-ready, the
    /// branch-wide guard must still reject that stale result and push a re-trigger commit.
    /// This verifies the branch-wide <c>notBefore</c> filter is unchanged by the fix.
    /// </summary>
    [Fact]
    public async Task PostPrCi_HeadShaHasNoRuns_PriorShaPassedBeforeMarkReady_StillReTriggers()
    {
        var notBefore = DateTime.UtcNow;
        var run = CreateRun();
        run.PullRequestNumber = null;

        // ciNotStartedMaxRetries: 1 so the loop reaches TryDetectAlreadyRunningCiAsync on attempt 0
        // (with maxRetries=0 the loop exits immediately without ever pushing a re-trigger commit).
        var context = BuildContextForPostPrCi(run,
            ciNotStartedMaxRetries: 1,
            externalCiPollInterval: TimeSpan.Zero);

        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsNotNull<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Pending,
                Jobs = [],
                StartedAt = null
            });

        // Branch-wide query (null SHA): Passed but started BEFORE notBefore — must be rejected.
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = notBefore.AddMinutes(-5)
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore, CancellationToken.None);

        // Branch-wide guard rejected the stale result → re-trigger commit pushed.
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(),
                It.Is<string>(msg => msg.StartsWith("chore: re-trigger CI")),
                It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.AtLeastOnce,
            "branch-wide pre-mark-ready Passed result must not prevent a re-trigger commit");

        // The stale branch-wide Passed run must not have been accepted as the CI result.
        // WaitForCompletionAsync with null SHA would mean we waited on the prior SHA's run.
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "must not wait for completion of a pre-notBefore branch-wide (prior SHA) run");
    }

    /// <summary>
    /// Regression test for issue #3114: when the CI-never-started timeout fires and
    /// <c>TryDetectAlreadyRunningCiAsync</c> finds a branch-wide Passed run that started
    /// BEFORE <c>notBefore</c>, it must NOT return early with that stale result.
    ///
    /// Without the notBefore guard, the branch-wide Passed early-return would return the
    /// pre-mark-ready result and the pull_request-event CI failure would be missed.
    /// </summary>
    [Fact]
    public async Task WhenNotBefore_SetAndBranchWidePassedRunIsBeforeNotBefore_DoesNotEarlyReturn()
    {
        var notBefore = DateTime.UtcNow;
        var run = CreateRun();
        run.PullRequestNumber = null;

        // notBefore is passed through; CiNotStartedMaxRetries = 1 so the never-started path fires once
        var context = BuildContextForPostPrCi(run, ciNotStartedMaxRetries: 1);

        // SHA-specific GetRunStatusAsync: always Pending (CI never appeared on SHA-F)
        // Branch-wide GetRunStatusAsync (sha = null): Passed, but started BEFORE notBefore
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsNotNull<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Pending,
                Jobs = [],
                StartedAt = null
            });
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = notBefore.AddMinutes(-5)  // BEFORE notBefore — must not be accepted
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore, CancellationToken.None);

        // The branch-wide Passed result (started before notBefore) must be filtered out.
        // The CI-never-started exhaustion path fires → InfrastructureFailure gate result.
        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeFalse(
            "stale branch-wide Passed run (started before notBefore) must not satisfy post-PR CI check");

        // WaitForCompletionAsync must NOT have been called with the stale branch-wide result
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "must not wait for completion of a pre-notBefore branch-wide run");
        // TODO [WARNING] (TestQualityReviewer #3114): The It.IsNotNull<string?>() matcher for the
        // SHA-specific GetRunStatusAsync setup is dead code in this test. BuildCoordinator() constructs
        // a fresh CiPollingCoordinator that resolves the SHA via context.RepoProvider inside
        // WaitForPostPrCiAsync — but context.RepoProvider is _mockRepoProvider.Object which has no
        // GetHeadCommitShaAsync setup here. If TryReadHeadShaAsync returns null, pollSha is null and
        // both SHA-specific and branch-wide calls use the null-SHA matcher. The It.IsNotNull setup
        // matches nothing, making it a no-op. The test still correctly validates the branch-wide
        // filtering path, but the comment claiming SHA-specific vs branch-wide distinction is misleading.
    }

    /// <summary>
    /// When the branch-wide Passed run started AFTER notBefore, it IS a valid post-mark-ready
    /// result and should be accepted (existing skip-re-trigger behavior preserved).
    /// </summary>
    [Fact]
    public async Task WhenNotBefore_SetAndBranchWidePassedRunIsAfterNotBefore_EarlyReturnsCorrectly()
    {
        var notBefore = DateTime.UtcNow;
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContextForPostPrCi(run, ciNotStartedMaxRetries: 1);

        // SHA-specific: always Pending
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsNotNull<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [], StartedAt = null });

        // Branch-wide: Passed, started AFTER notBefore — should be accepted
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = notBefore.AddSeconds(30)  // AFTER notBefore — must be accepted
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore, CancellationToken.None);

        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeTrue(
            "branch-wide Passed run started after notBefore is a valid post-mark-ready result");

        // WaitForCompletionAsync with branch (null sha) must NOT be called — early-return skips it
        _mockPipelineProvider.Verify(
            p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), null, It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()),
            Times.Never,
            "branch-wide Passed run (after notBefore) must skip WaitForCompletionAsync via early-return");
        // TODO [WARNING] (TestQualityReviewer #3114): The Times.Never assertion above only verifies
        // WaitForCompletionAsync was not called with a null SHA. It does not verify that
        // WaitForCompletionAsync was not called with any SHA, nor that it was called with a non-null
        // SHA (which would indicate the code unexpectedly routed through TryCompleteCiOnCurrentShaAsync
        // rather than the branch-wide early-return). Adding Times.Never for any SHA variant would make
        // the early-return behavior fully conclusive.
    }

    /// <summary>
    /// When StartedAt is null (GitHub did not return timestamp), the notBefore filter must
    /// fail-open: treat the run as if it started after notBefore, preserving existing behavior.
    /// </summary>
    [Fact]
    public async Task WhenNotBefore_SetAndStartedAtIsNull_FailOpenAcceptsRun()
    {
        var notBefore = DateTime.UtcNow;
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContextForPostPrCi(run);

        // GetRunStatusAsync: Running with null StartedAt — should be accepted (fail-open)
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }],
                StartedAt = null   // no timestamp — must fail-open
            });

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
            });

        SetupDefaultCallbackMocks();

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore, CancellationToken.None);

        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeTrue(
            "null StartedAt must fail-open (treat as after notBefore) to preserve existing behavior");
    }

    /// <summary>
    /// When notBefore is null (non-post-PR call sites), the filter is disabled and all
    /// runs are accepted regardless of StartedAt — existing behavior is preserved.
    /// </summary>
    [Fact]
    public async Task WhenNotBefore_IsNull_AllRunsAreAccepted()
    {
        var run = CreateRun();
        run.PullRequestNumber = null;

        var context = BuildContextForPostPrCi(run);

        // Run started in the past — would be filtered if notBefore were set, but notBefore is null
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }],
                StartedAt = DateTime.UtcNow.AddHours(-1)  // very old, would be filtered
            });

        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Passed,
                Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
            });

        SetupDefaultCallbackMocks();

        // notBefore = null → filter disabled
        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore: null, CancellationToken.None);

        report.ExternalCi.Should().NotBeNull();
        report.ExternalCi!.Passed.Should().BeTrue(
            "notBefore = null means no filtering; any run status is accepted");
    }

    // ── Issue #5209: configured gates ─────────────────────────────────────────

    [Fact]
    public async Task WaitForPostPrCi_WithTwoConfiguredGates_KeepsTheirResults()
    {
        var run = CreateRun();
        run.PullRequestNumber = null;
        var context = BuildContextForPostPrCi(run);
        var ciPassed = new PipelineRunStatus
        {
            State = PipelineRunState.Passed,
            Jobs = [new() { Name = "build", State = PipelineRunState.Passed }]
        };
        _mockPipelineProvider
            .Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed);
        _mockPipelineProvider
            .Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ciPassed);
        SetupDefaultCallbackMocks();
        var input = TwoGateReports.Passing(TwoGateReports.StaleCiGate());

        var report = await BuildCoordinator().WaitForPostPrCiAsync(
            context, input, notBefore: null, CancellationToken.None);

        report.ShouldKeepLocalResultsOf(input);
        report.ExternalCi.Should().BeEquivalentTo(new GateResult
        {
            GateName = "External CI",
            Passed = true,
            Details = "Post-PR CI passed. 1 job(s) completed."
        });
    }

    // ── Issue #3114: helpers ──────────────────────────────────────────────────

    private QualityGateContext BuildContextForPostPrCi(
        PipelineRun run,
        int ciNotStartedMaxRetries = 0,
        TimeSpan? ciNotStartedTimeout = null,
        TimeSpan? externalCiPollInterval = null) => new()
        {
            Run = run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                MaxRetries = 0,
                MaxInfrastructureRetries = 0,
                ExternalCiTimeout = TimeSpan.FromMinutes(5),
                CiNotStartedTimeout = ciNotStartedTimeout ?? TimeSpan.FromMilliseconds(50),
                CiNotStartedMaxRetries = ciNotStartedMaxRetries,
                ExternalCiPollInterval = externalCiPollInterval ?? TimeSpan.FromMilliseconds(50),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1)
            },
            AgentProvider = new Mock<IAgentProvider>().Object,
            IssueOps = _mockIssueOps.Object,
            Callbacks = _mockCallbacks.Object,
            RepoProvider = _mockRepoProvider.Object,
            PipelineProvider = _mockPipelineProvider.Object,
            QualityGateConfigs = new List<QualityGateConfiguration>()
        };

    private CiPollingCoordinator BuildCoordinator() =>
        new CiPollingCoordinator(
            _mockLogger.Object,
            new CiLogWriter(_mockLogger.Object));

    /// <summary>
    /// True mid-loop scenario: N-1 CI-not-started iterations push empty re-trigger commits,
    /// then on iteration N the PR state check returns Merged. No further commits must be pushed
    /// after detection. This test supplements PrMergedMidLoop_NoFurtherCommitOrPush_TerminatesSucceeded
    /// (which only validates first-iteration detection) by exercising the actual "already pushed
    /// N-1 commits, then detected" path.
    /// </summary>
    [Fact]
    public async Task PrMergedAfterNIterations_StopsAfterNMinus1Pushes()
    {
        // With ciNotStartedMaxRetries: 3, the loop runs attempts 0, 1, 2.
        // GetPullRequestStateAsync returns Open on attempt 0 and 1, Merged on attempt 2.
        // Expected: exactly 2 empty re-trigger commits pushed (attempts 0 and 1),
        // then the merge is detected on attempt 2 and no further commit is pushed.
        const int ciNotStartedMaxRetries = 3;
        var run = CreateRun();
        run.PullRequestNumber = "99";

        var context = BuildContext(run, ciNotStartedMaxRetries: ciNotStartedMaxRetries);

        // CI never starts on any SHA.
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // PR state: Open → Open → Merged (detected on the third call).
        _mockRepoProvider.SetupSequence(r => r.GetPullRequestStateAsync(99, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Open)
            .ReturnsAsync(PullRequestState.Open)
            .ReturnsAsync(PullRequestState.Merged);

        await _executor.AppendExternalCiIfNeededAsync(
            context, PassingReport, allowEmptyCommit: false);

        // Terminal state must be PrMerged.
        run.CurrentStep.Should().Be(PipelineStep.PrMerged,
            "run must terminate as PrMerged when the PR is detected as merged mid-loop");
        run.FinalLabel.Should().BeNull("merged run ends Succeeded, not agent:state:error or agent:state:cancelled");

        // Exactly 2 empty re-trigger commits: one pushed on attempt 0, one on attempt 1.
        // Attempt 2 detects the merge before pushing, so no third commit is pushed.
        _mockRepoProvider.Verify(
            r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                true, It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()),
            Times.Exactly(2),
            "must push exactly N-1 empty commits before detecting the merge on iteration N");
    }

    // ── Issue #3957: redundant CheckPullRequestStillOpenAsync call on CI-exhaustion path ──

    /// <summary>
    /// Regression test for issue #3957: when all CI-not-started retries are exhausted while the
    /// PR remains open, <c>CheckPullRequestStillOpenAsync</c> must be called exactly once per
    /// loop iteration — not twice on the final iteration.
    ///
    /// Before the fix, the <c>if (attempt >= maxRetries)</c> block contained a second identical
    /// call to <c>CheckPullRequestStillOpenAsync</c>. On the final iteration (attempt == maxRetries),
    /// this caused two calls instead of one: the per-iteration call (which returned null because PR
    /// is open) and the redundant inner call (also null). The second call wasted one provider API
    /// round-trip per exhaustion event.
    ///
    /// With <c>ciNotStartedMaxRetries = 2</c> there are 3 loop iterations (attempts 0, 1, 2).
    /// This test asserts <c>Times.Exactly(3)</c> — one call per iteration. Before the fix, the
    /// assertion would fail with count 4 (2 calls on the final iteration).
    /// </summary>
    [Fact]
    public async Task WhenAllCiRetriesExhausted_PrOpen_CheckPullRequestCalledExactlyOncePerIteration()
    {
        const int maxRetries = 2;   // 3 iterations: attempts 0, 1, 2
        var run = CreateRun();
        run.PullRequestNumber = "46";

        var context = BuildContext(run, ciNotStartedMaxRetries: maxRetries);
        var coordinator = BuildCoordinator();

        // CI never starts on any call.
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // PR is always open — forces the loop to exhaust all retries.
        _mockRepoProvider.Setup(r => r.GetPullRequestStateAsync(46, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Open);

        var result = await coordinator.PollCiWithNotStartedRetryAsync(
            context, pollSha: null, context.Config, _mockCallbacks.Object, CancellationToken.None);

        // Exhaustion path must return a deterministic infrastructure failure.
        result.State.Should().Be(PipelineRunState.Failed,
            "exhausted CI-not-started retries with an open PR must produce a Failed status");
        result.IsInfrastructureFailure.Should().BeTrue(
            "CI never starting is an infrastructure problem, not a code-level failure");

        // Key regression assertion: exactly one call per iteration (3 total), not 4.
        // Before the fix this would fail with count 4 (the final iteration made two calls).
        _mockRepoProvider.Verify(
            r => r.GetPullRequestStateAsync(46, It.IsAny<CancellationToken>()),
            Times.Exactly(maxRetries + 1),
            $"CheckPullRequestStillOpenAsync must be called exactly once per iteration ({maxRetries + 1} total for maxRetries={maxRetries}); a count of {maxRetries + 2} indicates the redundant second call was not removed");
    }

    /// <summary>
    /// When CI retries are exhausted and the PR is closed on the final loop iteration, the
    /// per-iteration <c>CheckPullRequestStillOpenAsync</c> call correctly short-circuits and
    /// returns <c>PrClosed</c>. This verifies acceptance criterion 3: the per-iteration check
    /// still handles the PR-closed case after the redundant inner call has been removed.
    ///
    /// Note: this test does NOT detect the removed redundant call. With the sequence
    /// Open → Open → Closed, the PR closes before the <c>attempt >= maxRetries</c> block is
    /// evaluated, so <c>GetPullRequestStateAsync</c> is called 3 times regardless of whether
    /// the bug is present. The <c>Times.Exactly(3)</c> assertion here verifies that the
    /// per-iteration check fires correctly on each iteration and short-circuits on the third.
    /// </summary>
    // TODO [WARNING] (TestQualityReviewer, issue #3957): This test does not distinguish the pre-fix
    // from the post-fix code — with Open → Open → Closed the per-iteration check on attempt 2
    // consumes the "Closed" response and exits before the `attempt >= maxRetries` block is reached,
    // so the inner redundant call (if re-introduced) would never fire and both assertions would still
    // pass. A stronger variant would use Open → Open → Open → Closed: the buggy code would produce
    // 4 calls and return PrClosed (inner call gets Closed), while the fixed code produces 3 calls and
    // returns Failed (no 4th call). However that variant no longer verifies that the per-iteration
    // check handles PrClosed — a separate test would be needed to keep that coverage. Left as is
    // since WhenAllCiRetriesExhausted_PrOpen_CheckPullRequestCalledExactlyOncePerIteration is the
    // primary regression detector for the removed inner call.
    [Fact]
    public async Task WhenAllCiRetriesExhausted_PrClosedOnFinalIteration_ReturnsFromPerIterationCheck()
    {
        const int maxRetries = 2;   // 3 iterations: attempts 0, 1, 2
        var run = CreateRun();
        run.PullRequestNumber = "47";

        var context = BuildContext(run, ciNotStartedMaxRetries: maxRetries);
        var coordinator = BuildCoordinator();

        // CI never starts on any call.
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });

        // PR is open for the first two iterations, then closed on the third.
        _mockRepoProvider.SetupSequence(r => r.GetPullRequestStateAsync(47, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PullRequestState.Open)
            .ReturnsAsync(PullRequestState.Open)
            .ReturnsAsync(PullRequestState.Closed);

        var result = await coordinator.PollCiWithNotStartedRetryAsync(
            context, pollSha: null, context.Config, _mockCallbacks.Object, CancellationToken.None);

        // The per-iteration check on the final attempt must short-circuit to PrClosed.
        result.State.Should().Be(PipelineRunState.PrClosed,
            "the per-iteration CheckPullRequestStillOpenAsync call must still handle PR-closed after the redundant inner call was removed");

        // Terminal run-state mutations from BuildPrClosedStatus must have been applied.
        run.CurrentStep.Should().Be(PipelineStep.PrClosed);
        run.FinalLabel.Should().Be(AgentLabels.Cancelled);

        // Exactly one call per iteration (3 total). This confirms the per-iteration check
        // fires on every iteration and the third one correctly short-circuits the loop.
        _mockRepoProvider.Verify(
            r => r.GetPullRequestStateAsync(47, It.IsAny<CancellationToken>()),
            Times.Exactly(maxRetries + 1),
            "GetPullRequestStateAsync must be called exactly once per iteration");
    }

    // ── Issue #4829: a push refused because someone else pushed to the branch ──

    private const string PushRefusedMessage = "Not pushing feature/x: someone pushed to the branch during this run";

    [Fact]
    public async Task PushRefusedBecauseSomeonePushed_IsInfrastructureFailure()
    {
        var outputLines = new List<string>();
        _mockCallbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>())).Callback<string>(outputLines.Add);
        SetupRefusedPush();

        var result = await _executor.AppendExternalCiIfNeededAsync(
            BuildContext(CreateRun()), PassingReport, allowEmptyCommit: false);

        result.ExternalCi!.Passed.Should().BeFalse();
        result.ExternalCi.IsInfrastructureFailure.Should().BeTrue();
        result.ExternalCi.Details.Should().Be("External CI error: " + PushRefusedMessage);
        outputLines.Should().Equal("⛔ " + PushRefusedMessage);
    }

    [Fact]
    public async Task RePushRefusedBecauseSomeonePushed_DoesNotPollAgain()
    {
        var run = CreateRun();
        var context = BuildContext(run, ciNotStartedMaxRetries: 1, maxInfraRetries: 2);
        SetupCiNeverStarts();
        var pushes = 0;
        _mockRepoProvider.Setup(r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), true, It.IsAny<CancellationToken>()))
            .Returns(() => ++pushes == 1
                ? Task.CompletedTask
                : Task.FromException(new BranchPushRefusedException(PushRefusedMessage)));

        var result = await _executor.AppendExternalCiIfNeededAsync(context, PassingReport, allowEmptyCommit: false);

        result.ExternalCi!.IsInfrastructureFailure.Should().BeTrue();
        result.ExternalCi.Details.Should().NotContain("CI status unavailable");
        run.InfrastructureRetryCount.Should().Be(0);
        pushes.Should().Be(2);
    }

    [Fact]
    public async Task WaitForPostPrCiAsync_RePushRefusedBecauseSomeonePushed_IsInfrastructureFailure()
    {
        var run = CreateRun();
        var context = BuildContext(run, ciNotStartedMaxRetries: 1, maxInfraRetries: 2);
        SetupCiNeverStarts();
        SetupRefusedPush();

        var result = await BuildCoordinator().WaitForPostPrCiAsync(
            context, PassingReport, notBefore: null, CancellationToken.None);

        result.ExternalCi!.IsInfrastructureFailure.Should().BeTrue();
        result.ExternalCi.Details.Should().Be("Post-PR CI error: " + PushRefusedMessage);
        run.InfrastructureRetryCount.Should().Be(0);
        _mockRepoProvider.Verify(r => r.PushBranchAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), true, It.IsAny<CancellationToken>()), Times.Once);
        _mockCallbacks.Verify(c => c.EmitOutputLine("⛔ " + PushRefusedMessage), Times.Once);
    }

    [Fact]
    public async Task PushRefusedBecauseSomeonePushed_StartsNoFixAgentAndRecordsTheReason()
    {
        var mockAgent = new Mock<IAgentProvider>();
        var mockHistoryService = new Mock<IPipelineRunHistoryService>();
        var run = CreateRun();

        // Agent returns a valid result for any call (e.g. the feedback-collection call).
        mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = false });
        mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = ["{}"] });
        mockHistoryService.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());

        SetupDefaultCallbackMocks();
        SetupRefusedPush();
        // The real finalize pushes too, so it is refused as well.
        _mockCallbacks.Setup(c => c.FinalizePullRequest(
                It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BranchPushRefusedException(PushRefusedMessage));

        var executor = new QualityGateExecutor(
            new Mock<IQualityGateValidator>().Object,
            new PullRequestOrchestrator(_mockLogger.Object),
            new CiLogWriter(_mockLogger.Object),
            new FeedbackService(_mockLogger.Object),
            _mockLogger.Object,
            mockHistoryService.Object);
        var baseContext = BuildContext(run);
        var context = baseContext with
        {
            AgentProvider = mockAgent.Object,
            // MaxRetries = 1 ensures RunRetryLoopAsync is entered and its guard is exercised.
            Config = baseContext.Config with { MaxRetries = 1, TransientRetryDelay = TimeSpan.Zero }
        };

        await executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        run.RetryCount.Should().Be(0);
        mockAgent.Verify(
            a => a.ExecuteAsync(
                It.Is<AgentRequest>(r => r.Prompt.Contains("Quality gates failed")),
                It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()),
            Times.Never);
        run.FailureReason.Should().Be("Quality gate validation error: " + PushRefusedMessage);
        run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        run.FinalLabel.Should().Be(AgentLabels.Error);
    }

    /// <summary>Every force push is refused, as when the run's changes conflict with what someone else pushed.</summary>
    private void SetupRefusedPush() =>
        _mockRepoProvider.Setup(r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), true, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new BranchPushRefusedException(PushRefusedMessage));

    private void SetupCiNeverStarts() =>
        _mockPipelineProvider.Setup(p => p.GetRunStatusAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });
}
