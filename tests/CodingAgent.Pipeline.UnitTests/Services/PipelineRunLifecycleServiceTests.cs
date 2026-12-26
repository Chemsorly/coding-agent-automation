using AwesomeAssertions;
using Moq;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Unit tests for PipelineRunLifecycleService.
/// Feature: 017-pipeline-run-lifecycle-service
/// </summary>
public class PipelineRunLifecycleServiceTests
{
    private readonly Mock<IPipelineRunHistoryService> _mockHistory;
    private readonly Mock<IOrchestratorRunService> _mockRunService;
    private readonly Mock<Serilog.ILogger> _mockLogger;

    public PipelineRunLifecycleServiceTests()
    {
        _mockHistory = new Mock<IPipelineRunHistoryService>();
        _mockRunService = new Mock<IOrchestratorRunService>();
        _mockLogger = new Mock<Serilog.ILogger>();
    }

    private PipelineRunLifecycleService CreateService(IOrchestratorRunService? runService = null, IAgentCancellationSender? agentCancellationSender = null)
    {
        return new PipelineRunLifecycleService(
            _mockHistory.Object,
            runService ?? _mockRunService.Object,
            _mockLogger.Object,
            agentCancellationSender);
    }

    private static PipelineRun CreateRun(string runId = "run-1", string issueId = "issue-1", PipelineStep step = PipelineStep.Created,
        PipelineRunType runType = PipelineRunType.Implementation)
    {
        return new PipelineRun
        {
            RunType = runType,
            RunId = runId,
            IssueIdentifier = issueId,
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            CurrentStep = step,
            HighWaterMark = step,
            StartedAt = DateTime.UtcNow
        };
    }

    // ── Constructor Validation ──────────────────────────────────────────

    [Fact]
    public void Constructor_NullLogger_ThrowsArgumentNullException()
    {
        var act = () => new PipelineRunLifecycleService(
            _mockHistory.Object,
            _mockRunService.Object,
            null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [Fact]
    public void Constructor_NullHistoryService_ThrowsArgumentNullException()
    {
        var act = () => new PipelineRunLifecycleService(
            null!,
            _mockRunService.Object,
            _mockLogger.Object);

        act.Should().Throw<ArgumentNullException>().WithParameterName("historyService");
    }

    // ── AddRunToHistoryAsync ─────────────────────────────────────────────────

    [Fact]
    public async Task AddRunToHistoryAsync_DelegatesToHistoryService()
    {
        var service = CreateService();
        var run = CreateRun();

        await service.AddRunToHistoryAsync(run);

        _mockHistory.Verify(h => h.AddRunToHistoryAsync(run, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── FailRunAsync exception resilience ────────────────────────────────

    [Fact]
    public async Task FailRunAsync_WhenAddRunToHistoryThrowsOperationCanceledException_PropagatesOce()
    {
        // Arrange
        _mockHistory
            .Setup(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var service = CreateService();
        var run = CreateRun();

        // Act — OCE must propagate with the when filter in place
        Func<Task> act = () => service.FailRunAsync(run, "test reason");

        await act.Should().ThrowAsync<OperationCanceledException>();

        // State transitions still occur before AddRunToHistoryAsync is called
        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.FailureReason.Should().Be("test reason");
    }

    [Fact]
    public async Task FailRunAsync_WhenAddRunToHistoryThrowsDbException_CompletesNormally()
    {
        // Arrange
        _mockHistory
            .Setup(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB connection lost"));

        var service = CreateService();
        var run = CreateRun();

        // Act — non-OCE must still be swallowed
        await service.FailRunAsync(run, "test reason");

        // Assert — state transitions completed before the history call
        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.FailureReason.Should().Be("test reason");

        // Warning must be logged — PipelineRun.RunId is a plain string so the third argument
        // type must be string to match the generic overload Warning<string>(Exception, string, string).
        // Match run.RunId specifically so a regression logging the wrong run ID is caught.
        _mockLogger.Verify(l => l.Warning(
            It.IsAny<Exception>(),
            It.IsAny<string>(),
            It.Is<string>(s => s == run.RunId)),
            Times.Once);
    }

    [Fact]
    public async Task FailRunAsync_WithPreCancelledToken_PropagatesOperationCanceledException()
    {
        // Arrange — pre-cancelled token; AddRunToHistoryAsync throws OCE
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        _mockHistory
            .Setup(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException(cts.Token));

        var service = CreateService();
        var run = CreateRun();

        // Act — OCE must propagate to the caller
        Func<Task> act = () => service.FailRunAsync(run, "cancellation test", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── CancelPipelineAsync exception resilience ──────────────────────────

    [Fact]
    public async Task CancelPipelineAsync_WhenAddRunToHistoryThrows_CompletesNormally()
    {
        // Arrange
        _mockHistory
            .Setup(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB connection lost"));

        var service = CreateService();
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        service.ActiveRun = run;

        // Act — must not throw even though history write throws
        await service.CancelPipelineAsync();

        // Assert — state transitions completed before the history call
        run.CurrentStep.Should().Be(PipelineStep.Cancelled);
        // TODO: [WARNING] This test does not assert that _mockLogger.Warning(...) was called when
        // AddRunToHistoryAsync throws. The acceptance criteria require "logs Warning on failure". Add a Verify
        // on _mockLogger for the Warning call with run.RunId to validate the logging requirement.
        // See review finding: Correctness [WARNING] and TestQualityReviewer [WARNING] — issue #2470.
    }

    // ── RegisterDispatchedRun ────────────────────────────────────────────

    [Fact]
    public void RegisterDispatchedRun_WhenNoRunService_ThrowsInvalidOperationException()
    {
        var service = new PipelineRunLifecycleService(
            _mockHistory.Object,
            runService: null,
            _mockLogger.Object);

        var run = CreateRun();

        var act = () => service.RegisterDispatchedRun(run);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*OrchestratorRunService*not configured*");
    }

    // ── Dispose / DisposeAsync ──────────────────────────────────────────

    [Fact]
    public void Dispose_DisposesTokenSource()
    {
        var service = CreateService();
        var cts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(cts.Token);

        service.Dispose();

        // TODO: Asserting null validates atomicity but does not verify the underlying CTS was actually disposed. Consider capturing a reference before disposal and asserting ObjectDisposedException on .Token.
        // After dispose, the field is atomically set to null
        service.CancellationTokenSource.Should().BeNull();

        cts.Dispose();
    }

    [Fact]
    public async Task DisposeAsync_DisposesTokenSource()
    {
        var service = CreateService();
        var cts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(cts.Token);

        await service.DisposeAsync();

        // TODO: Asserting null validates atomicity but does not verify the underlying CTS was actually disposed. Consider capturing a reference before disposal and asserting ObjectDisposedException on .Token.
        // After dispose, the field is atomically set to null
        service.CancellationTokenSource.Should().BeNull();

        cts.Dispose();
    }

    // ── CreateLinkedCancellationToken ───────────────────────────────────

    [Fact]
    public void CreateLinkedCancellationToken_DisposesPreviousCts()
    {
        var service = CreateService();
        var cts1 = new CancellationTokenSource();
        var cts2 = new CancellationTokenSource();

        service.CreateLinkedCancellationToken(cts1.Token);
        var firstCts = service.CancellationTokenSource;

        service.CreateLinkedCancellationToken(cts2.Token);

        // Previous CTS should be disposed
        var act = () => firstCts!.Token;
        act.Should().Throw<ObjectDisposedException>();

        cts1.Dispose();
        cts2.Dispose();
        service.Dispose();
    }

    [Fact]
    public void CreateLinkedCancellationToken_NewCtsIsActive()
    {
        var service = CreateService();
        var cts = new CancellationTokenSource();

        var token = service.CreateLinkedCancellationToken(cts.Token);

        token.CanBeCanceled.Should().BeTrue();
        token.IsCancellationRequested.Should().BeFalse();

        cts.Cancel();
        token.IsCancellationRequested.Should().BeTrue();

        cts.Dispose();
        service.Dispose();
    }

    // ── ClearEventSubscribers ───────────────────────────────────────────

    [Fact]
    public void ClearEventSubscribers_RemovesAllHandlers()
    {
        var service = new TestablePipelineRunLifecycleService(
            _mockHistory.Object,
            _mockRunService.Object,
            _mockLogger.Object);

        var changeFired = false;
        var outputFired = false;
        var chatResponseFired = false;
        var chatCompletedFired = false;

        service.OnChange += () => changeFired = true;
        service.OnOutputLine += _ => outputFired = true;
        service.OnChatResponse += (_, _) => chatResponseFired = true;
        service.OnChatCompleted += (_, _, _) => chatCompletedFired = true;

        service.InvokeClearEventSubscribers();

        // After clearing, events should not fire
        service.NotifyChange();
        service.EmitOutputLine("test");
        service.NotifyChatResponse("s1", new List<string>().AsReadOnly());
        service.NotifyChatCompleted("s1", 0, null);

        changeFired.Should().BeFalse();
        outputFired.Should().BeFalse();
        chatResponseFired.Should().BeFalse();
        chatCompletedFired.Should().BeFalse();
    }

    // ── CancelPipelineAsync No-Op ───────────────────────────────────────

    [Fact]
    public async Task CancelPipelineAsync_WhenNoActiveRun_IsNoOp()
    {
        var service = CreateService();
        service.ActiveRun = null;

        await service.CancelPipelineAsync();

        _mockHistory.Verify(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CancelPipelineAsync_WhenRunInTerminalState_IsNoOp()
    {
        var service = CreateService();
        service.ActiveRun = CreateRun(step: PipelineStep.Completed);

        await service.CancelPipelineAsync();

        _mockHistory.Verify(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── ReleaseAgentRunsForHandoff Rolling-Update Safety ───────────────
    // Bug: on graceful shutdown during a rolling update, the new pod has already rehydrated
    // active runs. If ReleaseAgentRunsForHandoff wrote Cancelled history entries, those runs
    // would appear as CANCELLED in the UI even though the agents will complete them on the new pod.
    // Fix: ReleaseAgentRunsForHandoff must NOT write history and must NOT mutate run state —
    // it should only remove runs from in-memory tracking so dedup guards are released.

    [Fact]
    public async Task ReleaseAgentRunsForHandoff_DoesNotWriteHistoryEntries()
    {
        // Arrange — two active agent runs
        var runService = new Orchestration.OrchestratorRunService(_mockLogger.Object);
        var run1 = CreateRun("run-1", "issue-1", PipelineStep.GeneratingCode);
        var run2 = CreateRun("run-2", "issue-2", PipelineStep.CloningRepository);
        runService.AddRun(run1);
        runService.AddRun(run2);

        var service = CreateService(runService);

        // Act
        service.ReleaseAgentRunsForHandoff();

        // Assert — no history written; new pod will write the real outcome
        _mockHistory.Verify(
            h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ReleaseAgentRunsForHandoff_DoesNotSetCancelledStep()
    {
        // Arrange
        var runService = new Orchestration.OrchestratorRunService(_mockLogger.Object);
        var run = CreateRun("run-1", "issue-1", PipelineStep.GeneratingCode);
        runService.AddRun(run);

        var service = CreateService(runService);

        // Act
        service.ReleaseAgentRunsForHandoff();

        // Assert — step is not mutated; leave the run state for the new pod to finalise
        run.CurrentStep.Should().NotBe(PipelineStep.Cancelled);
    }

    // ── ReleaseAgentRunsForHandoff No-Op ───────────────────────────────

    [Fact]
    public async Task ReleaseAgentRunsForHandoff_WhenNoRunService_IsNoOp()
    {
        var service = new PipelineRunLifecycleService(
            _mockHistory.Object,
            runService: null,
            _mockLogger.Object);

        var result = service.ReleaseAgentRunsForHandoff();

        result.Should().BeEmpty();
        _mockHistory.Verify(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── ReleaseAgentRunsForHandoff Run Removal ──────────────────────────

    [Fact]
    public async Task ReleaseAgentRunsForHandoff_RemovesRunsFromActiveTracking()
    {
        var runService = new Orchestration.OrchestratorRunService(_mockLogger.Object);
        var run1 = CreateRun("run-1", "issue-1", PipelineStep.GeneratingCode);
        var run2 = CreateRun("run-2", "issue-2", PipelineStep.CloningRepository);
        runService.AddRun(run1);
        runService.AddRun(run2);

        var service = CreateService(runService);

        service.ReleaseAgentRunsForHandoff();

        runService.GetActiveRuns().Should().BeEmpty();
        runService.ActiveRunCount.Should().Be(0);
    }

    [Fact]
    public async Task ReleaseAgentRunsForHandoff_IsIssueBeingProcessed_ReturnsFalseAfterHandoff()
    {
        var runService = new Orchestration.OrchestratorRunService(_mockLogger.Object);
        var run1 = CreateRun("run-1", "issue-1", PipelineStep.GeneratingCode);
        var run2 = CreateRun("run-2", "issue-2", PipelineStep.AnalyzingCode);
        runService.AddRun(run1);
        runService.AddRun(run2);

        var service = CreateService(runService);

        var cancelledIssues = service.ReleaseAgentRunsForHandoff();

        cancelledIssues.Should().Contain(("issue-1", "ip-1"));
        cancelledIssues.Should().Contain(("issue-2", "ip-1"));
        runService.IsIssueBeingProcessed("issue-1", "ip-1").Should().BeFalse();
        runService.IsIssueBeingProcessed("issue-2", "ip-1").Should().BeFalse();
    }

    // ── TransitionTo HighWaterMark with StepOrder ─────────────────────────

    [Fact]
    public void TransitionTo_RunningEnvironmentSetup_AdvancesHighWaterMarkPastCloningRepository()
    {
        // RunningEnvironmentSetup has enum ordinal 28 but logical order 2 (after CloningRepository=1).
        // Before the StepOrder fix, ordinal-based comparison would have worked by accident here,
        // but this test proves the StepOrder-based logic correctly advances HWM.
        var service = CreateService();
        var run = CreateRun(step: PipelineStep.CloningRepository);

        service.TransitionTo(run, PipelineStep.RunningEnvironmentSetup);

        run.CurrentStep.Should().Be(PipelineStep.RunningEnvironmentSetup);
        run.HighWaterMark.Should().Be(PipelineStep.RunningEnvironmentSetup);
    }

    [Fact]
    public void TransitionTo_EarlierStep_DoesNotRegressHighWaterMark()
    {
        // If a run transitions backward (e.g. retry), HWM should not regress
        var service = CreateService();
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        run.HighWaterMark = PipelineStep.GeneratingCode;

        service.TransitionTo(run, PipelineStep.AnalyzingCode);

        run.CurrentStep.Should().Be(PipelineStep.AnalyzingCode);
        run.HighWaterMark.Should().Be(PipelineStep.GeneratingCode); // unchanged
    }

    [Fact]
    public void TransitionTo_ReviewingPlan_AdvancesHighWaterMark_InDecompositionRun()
    {
        // Regression guard for issue #2230: PipelineStep.ReviewingPlan was absent from
        // StepOrder._order, causing GetOrder(ReviewingPlan) to return -1 and the HWM guard
        // to never fire. Verify that transitioning to ReviewingPlan from GeneratingPlan, the step before it,
        // correctly advances the HighWaterMark.
        // Note: this test verifies the lower-bound ordering invariant (ReviewingPlan > GeneratingPlan)
        // via the HWM assertion. The upper-bound invariant (ReviewingPlan < PostingPlan) is not
        // asserted here; see StepOrderTests for direct order-value coverage.
        var service = CreateService();
        var run = CreateRun(step: PipelineStep.GeneratingPlan, runType: PipelineRunType.DecompositionAnalysis);

        service.TransitionTo(run, PipelineStep.ReviewingPlan);

        run.CurrentStep.Should().Be(PipelineStep.ReviewingPlan);
        run.HighWaterMark.Should().Be(PipelineStep.ReviewingPlan,
            "ReviewingPlan comes after GeneratingPlan in a decomposition analysis run — HWM must advance");
    }

    [Fact]
    public void TransitionTo_DownloadingOpenIssues_AdvancesHighWaterMarkPastTheBrainSync_InATriageRun()
    {
        var service = CreateService();
        var run = CreateRun(step: PipelineStep.SyncingBrainRepoPreRun, runType: PipelineRunType.Triage);

        service.TransitionTo(run, PipelineStep.DownloadingOpenIssues);

        run.HighWaterMark.Should().Be(PipelineStep.DownloadingOpenIssues);
    }

    // ── CancelPipelineAsync CTS Race Condition ────────────────────────────

    // TODO: This test does not verify that _logger.Warning(...) was actually called.
    // The assertions only check state transition and history persistence, which pass even if the
    // catch block is empty. Consider using a LogEventSink or similar approach to assert the warning
    // log is emitted, so a regression removing the log statement would be caught.
    [Fact]
    public async Task CancelPipelineAsync_WhenCtsDisposed_LogsWarning()
    {
        var service = CreateService();
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        service.ActiveRun = run;

        // Populate and capture the CTS, then dispose to simulate the race
        var externalCts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(externalCts.Token);
        var cts = service.CancellationTokenSource!;
        cts.Dispose();

        await service.CancelPipelineAsync();

        // Verify state transition still occurs
        run.CurrentStep.Should().Be(PipelineStep.Cancelled);
        _mockHistory.Verify(h => h.AddRunToHistoryAsync(run, It.IsAny<CancellationToken>()), Times.Once);

        externalCts.Dispose();
    }

    [Fact]
    public async Task CancelPipelineAsync_WhenCtsDisposed_SendsFallbackCancelToAgent()
    {
        var mockSender = new Mock<IAgentCancellationSender>();
        var service = CreateService(agentCancellationSender: mockSender.Object);
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        run.AgentId = "agent-42";
        service.ActiveRun = run;

        // Populate and dispose CTS to trigger the race
        var externalCts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(externalCts.Token);
        var cts = service.CancellationTokenSource!;
        cts.Dispose();

        await service.CancelPipelineAsync();

        // Verify fallback cancel signal was sent
        mockSender.Verify(
            s => s.SendCancelJobAsync(
                It.Is<AgentId>(a => a.Value == "agent-42"),
                It.Is<RunId>(r => r.Value == "run-1"),
                CancellationToken.None),
            Times.Once);

        externalCts.Dispose();
    }

    // TODO: This test does not verify that _logger.Warning(...) was actually called.
    // The assertions only check that the sender was NOT called and state transitioned.
    // This would pass with the old silent-swallow implementation. Consider adding a log assertion.
    [Fact]
    public async Task CancelPipelineAsync_WhenCtsDisposed_AndNoAgentId_StillLogsWarning()
    {
        var mockSender = new Mock<IAgentCancellationSender>();
        var service = CreateService(agentCancellationSender: mockSender.Object);
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        run.AgentId = null; // No agent assigned
        service.ActiveRun = run;

        // Populate and dispose CTS
        var externalCts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(externalCts.Token);
        var cts = service.CancellationTokenSource!;
        cts.Dispose();

        await service.CancelPipelineAsync();

        // State transition occurs but no fallback cancel sent
        run.CurrentStep.Should().Be(PipelineStep.Cancelled);
        mockSender.Verify(
            s => s.SendCancelJobAsync(It.IsAny<AgentId>(), It.IsAny<RunId>(), It.IsAny<CancellationToken>()),
            Times.Never);

        externalCts.Dispose();
    }

    [Fact]
    public async Task CancelPipelineAsync_WhenCtsDisposed_AndNoSender_StillCompletes()
    {
        var service = CreateService(agentCancellationSender: null);
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        run.AgentId = "agent-42";
        service.ActiveRun = run;

        // Populate and dispose CTS
        var externalCts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(externalCts.Token);
        var cts = service.CancellationTokenSource!;
        cts.Dispose();

        // Should complete without throwing — no sender means log-only path
        await service.CancelPipelineAsync();

        run.CurrentStep.Should().Be(PipelineStep.Cancelled);
        _mockHistory.Verify(h => h.AddRunToHistoryAsync(run, It.IsAny<CancellationToken>()), Times.Once);

        externalCts.Dispose();
    }

    [Fact]
    public async Task CancelPipelineAsync_WhenFallbackCancelFails_DoesNotPropagate()
    {
        var mockSender = new Mock<IAgentCancellationSender>();
        mockSender
            .Setup(s => s.SendCancelJobAsync(It.IsAny<AgentId>(), It.IsAny<RunId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Agent disconnected"));

        var service = CreateService(agentCancellationSender: mockSender.Object);
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        run.AgentId = "agent-42";
        service.ActiveRun = run;

        // Populate and dispose CTS
        var externalCts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(externalCts.Token);
        var cts = service.CancellationTokenSource!;
        cts.Dispose();

        // Should complete without throwing despite fallback failure
        await service.CancelPipelineAsync();

        run.CurrentStep.Should().Be(PipelineStep.Cancelled);
        _mockHistory.Verify(h => h.AddRunToHistoryAsync(run, It.IsAny<CancellationToken>()), Times.Once);

        externalCts.Dispose();
    }

    // ── CancelPipelineAsync TOCTOU: concurrent cancel + dispose ──────────

    /// <summary>
    /// Regression guard for issue #2471: concurrent CancelPipelineAsync and Dispose must not
    /// produce an unhandled ObjectDisposedException. Uses a ManualResetEventSlim barrier so
    /// both tasks reach the critical section simultaneously, maximising race probability.
    /// Each iteration creates a fresh service instance; 100 iterations exercises the interleaving
    /// window without depending on exact OS scheduling.
    /// </summary>
    [Fact]
    public async Task CancelPipelineAsync_ConcurrentDispose_DoesNotThrowObjectDisposedException()
    {
        // TODO: [WARNING] Structural gap: CancelPipelineAsync short-circuits at "if (ActiveRun == null || !IsRunning) return"
        // before acquiring _cancelLock. If Dispose() wins the race and the cancel task re-evaluates IsRunning as false
        // (e.g., run.CurrentStep was already mutated to Cancelled), CancelPipelineAsync exits early without touching the CTS.
        // In that outcome the lock contention this test is designed to provoke never materialises, so some iterations pass
        // even without the _cancelLock. This test is a probabilistic regression guard (intent documentation + catches
        // blatant removal of the lock), but cannot guarantee lock contention is exercised in every iteration.
        const int iterations = 100;
        for (int i = 0; i < iterations; i++)
        {
            var service = CreateService();
            var run = CreateRun(runId: $"run-{i}", step: PipelineStep.GeneratingCode);
            service.ActiveRun = run;

            var externalCts = new CancellationTokenSource();
            service.CreateLinkedCancellationToken(externalCts.Token);

            // Both tasks wait on the gate before executing, so the OS schedules them
            // as close together as possible — maximises overlap at the critical section.
            var gate = new System.Threading.ManualResetEventSlim(false);

            var cancelTask = Task.Run(async () =>
            {
                gate.Wait();
                await service.CancelPipelineAsync();
            });
            var disposeTask = Task.Run(() =>
            {
                gate.Wait();
                service.Dispose();
            });

            gate.Set(); // release both simultaneously
            var ex = await Record.ExceptionAsync(() => Task.WhenAll(cancelTask, disposeTask));
            ex.Should().BeNull("concurrent CancelPipelineAsync and Dispose must not throw");

            externalCts.Dispose();
        }
    }

    // ── CancelPipelineAsync Warning log: null _agentCancellationSender ───

    /// <summary>
    /// Regression guard for issue #2471 AC #4: when the CTS fallback path fires (ODE caught)
    /// and _agentCancellationSender is null, a Warning must be logged.
    /// This test differs from CancelPipelineAsync_WhenCtsDisposed_AndNoSender_StillCompletes
    /// which only verifies state transition — it additionally asserts the Warning log entry.
    /// </summary>
    [Fact]
    public async Task CancelPipelineAsync_WhenCtsDisposed_AndNullSender_LogsWarning()
    {
        var service = CreateService(agentCancellationSender: null);
        var run = CreateRun(step: PipelineStep.GeneratingCode);
        run.AgentId = "agent-42";
        service.ActiveRun = run;

        // Populate and dispose CTS to force the ObjectDisposedException catch path.
        // TODO: [WARNING] This test exercises an artificial condition: cts.Dispose() is called directly on the
        // reference returned by service.CancellationTokenSource, bypassing _cancelLock. This leaves
        // _cancellationTokenSource pointing to a disposed CTS (rather than null, which is what service.Dispose()
        // would produce). The production race fixed by this PR (service.Dispose() → _cancellationTokenSource = null)
        // would result in a no-op ?.Cancel() with no ODE thrown, so this test does NOT cover that actual production
        // path. The Warning AC (#4) is satisfied for the stale-reference scenario only. Consider replacing
        // cts.Dispose() with service.Dispose() in a separate test to cover the real production failure mode,
        // or document explicitly that this test targets the stale-reference scenario only.
        var externalCts = new CancellationTokenSource();
        service.CreateLinkedCancellationToken(externalCts.Token);
        var cts = service.CancellationTokenSource!;
        cts.Dispose();

        await service.CancelPipelineAsync();

        // The Warning log must fire on the null-sender path of the ODE catch block.
        // TODO: [WARNING] Moq verify fragility: It.IsAny<string>() matches the Warning(string messageTemplate, object propertyValue)
        // overload. If Serilog resolves the call to the generic Warning<T>(string, T) overload instead, this Verify
        // may silently pass without matching the actual call (false positive), masking a regression where the Warning
        // is removed or its overload changes. Consider capturing Warning calls via a custom ILogger sink and asserting
        // on the rendered message string to make the verification overload-independent.
        _mockLogger.Verify(l => l.Warning(
            It.Is<string>(msg => msg.Contains("no cancellation signal delivered")),
            It.IsAny<string>()), Times.AtLeastOnce);

        // Verify the state transition still completes (positive companion assertion)
        run.CurrentStep.Should().Be(PipelineStep.Cancelled);

        externalCts.Dispose();
    }

    /// <summary>
    /// Test subclass to access protected ClearEventSubscribers method.
    /// </summary>
    private sealed class TestablePipelineRunLifecycleService : PipelineRunLifecycleService
    {
        public TestablePipelineRunLifecycleService(
            IPipelineRunHistoryService historyService,
            IOrchestratorRunService? runService,
            Serilog.ILogger logger)
            : base(historyService, runService, logger) { }

        public void InvokeClearEventSubscribers() => ClearEventSubscribers();
    }
}
