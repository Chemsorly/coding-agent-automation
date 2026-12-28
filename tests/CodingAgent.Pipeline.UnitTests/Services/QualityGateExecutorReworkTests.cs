using System.Collections.Concurrent;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// The quality gates of a PR rework run (issue #4906): no cleanup, no code review and no failure feedback, its own
/// commit message, and one explanation for each way the changes cannot reach the pull request or CI.
/// </summary>
public class QualityGateExecutorReworkTests
{
    private const int PrNumber = 61;
    private const string ConflictReason =
        "The commits are pushed, but the pull request has merge conflicts, so CI does not start. Resolve them, then add `agent:rework` again.";
    private const string WorkflowReason =
        "The pipeline may not push changes to files under .github/workflows. Make that change yourself, then add `agent:rework` again.";
    private const string WorkflowPushError =
        "Push failed: the GitHub App may not create or update workflow files (.github/workflows).";

    private readonly Mock<IQualityGateValidator> _validator = new();
    private readonly Mock<IAgentProvider> _agent = new();
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IRepositoryProvider> _repo = new();
    private readonly Mock<IPipelineProvider> _ci = new();
    private readonly ConcurrentQueue<string> _output = new();
    private readonly List<string> _commitMessages = [];
    private readonly QualityGateExecutor _executor;
    private PipelineRun _run = CreateRun(PipelineRunType.Rework);

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build succeeded" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "All tests passed" }
    };

    private static readonly QualityGateReport FailingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build error CS1234" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "All tests passed" }
    };

    public QualityGateExecutorReworkTests()
    {
        var logger = Mock.Of<Serilog.ILogger>();
        _executor = new QualityGateExecutor(
            _validator.Object,
            new PullRequestOrchestrator(logger),
            new CiLogWriter(logger),
            new FeedbackService(logger),
            logger);

        SetupGates(PassingReport);
        _repo.Setup(r => r.BaseBranch).Returns("main");
        _repo.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("sha-head");
        _repo.Setup(r => r.GetWorkingTreeFingerprintAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, string>());
        _repo.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .Callback<WorkspacePath, string, IReadOnlyList<string>?, CancellationToken, IReadOnlyList<string>?>(
                (_, message, _, _, _) => _commitMessages.Add(message))
            .ReturnsAsync(Array.Empty<string>());
        _repo.Setup(r => r.CommitAllAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        SetupPush().Returns(Task.CompletedTask);

        _ci.Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus
            {
                State = PipelineRunState.Running,
                Jobs = [new() { Name = "build", State = PipelineRunState.Running }]
            });
        _ci.Setup(p => p.WaitForCompletionAsync(
                It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Passed, Jobs = [] });

        _callbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>()))
            .Callback<string>(line => _output.Enqueue(line));
        _callbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _callbacks.Setup(c => c.CreateDraftPrIfNotExists(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>())).Returns(Task.CompletedTask);

        _agent.Setup(a => a.GetHealthStatus()).Returns(new AgentHealthStatus { IsExecuting = false });
        SetupAgent(new AgentResult
        {
            ExitCode = 0,
            OutputLines = ["done"],
            Usage = new TokenUsage { InputTokens = 1, OutputTokens = 1 }
        });
    }

    // ── After the retries ─────────────────────────────────────────────────────

    [Fact]
    public async Task PassingGates_FinalizeOnceAsSucceeded_WithoutACleanupAgent()
    {
        await _executor.ProceedToQualityGatesAsync(BuildContext(), CancellationToken.None);

        VerifyValidatorCalls(Times.Once());
        VerifyAgentCalls(Times.Never());
        VerifyFinalized(isDraft: false);
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.PreparingForPullRequest), Times.Never);
        _run.FailureCategory.Should().BeNull();
        _run.RetryErrors.Should().BeEmpty();
    }

    [Fact]
    public async Task ExhaustedRetries_FinalizeAsFailedGates_WithoutAFeedbackAgent()
    {
        SetupGates(FailingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 0), CancellationToken.None);

        VerifyFinalized(isDraft: true);
        VerifyAgentCalls(Times.Never());
        _run.FailureCategory.Should().Be(FailureReason.QualityGateExhausted);
        _run.RetryErrors.Should().ContainSingle().Which.Should().Contain("Build error CS1234");
        _output.Should().NotContain(line => line.Contains("draft", StringComparison.OrdinalIgnoreCase));
        _output.Should().Contain("⚠️ Quality gates still fail — nothing more is pushed");
    }

    [Fact]
    public async Task WhenTheFixAgentsProviderFails_IsAnInfrastructureFailure()
    {
        SetupGates(FailingReport);
        // An empty answer: the agent's session is dead.
        SetupAgent(new AgentResult { ExitCode = 0, OutputLines = [], Usage = new TokenUsage() });

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 5), CancellationToken.None);

        VerifyAgentCalls(Times.Exactly(3));
        VerifyFinalized(isDraft: true);
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
    }

    [Fact]
    public async Task WhenTheFixAgentChangesNothingTwice_NoDraftPrIsClaimed()
    {
        SetupGates(FailingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 5), CancellationToken.None);

        VerifyAgentCalls(Times.Exactly(2));
        _output.Should().Contain(line => line.Contains("changed nothing twice"));
        VerifyFinalized(isDraft: true);
        _run.FailureReason.Should().BeNull("the shared reason speaks of a draft PR; the finalization writes its own");
    }

    // ── CI cannot run or the changes cannot be pushed ─────────────────────────

    [Fact]
    public async Task ConflictedPullRequest_SaysSo_WithoutARestartOrAFixAgent()
    {
        _ci.Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });
        _repo.Setup(r => r.IsPullRequestBehindBaseAsync(PrNumber, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PrMergeabilityStatus.Conflicted);

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3, withCi: true), CancellationToken.None);

        _repo.Verify(r => r.IsPullRequestBehindBaseAsync(PrNumber, It.IsAny<CancellationToken>()), Times.Once);
        AssertStopped(ConflictReason);
        _run.FinalLabel.Should().NotBe(AgentLabels.Next);
        _run.CurrentStep.Should().NotBe(PipelineStep.ConflictRestart);
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.ConflictRestart), Times.Never);
    }

    [Fact]
    public async Task PushRefusedForWorkflowFiles_SaysSo_WithoutAFixAgent()
    {
        SetupPush().ThrowsAsync(new InvalidOperationException(WorkflowPushError));

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3, withCi: true), CancellationToken.None);

        AssertStopped(WorkflowReason);
        _run.HasPushedCommits.Should().BeFalse();
    }

    [Fact]
    public async Task PushRefusedBecauseTheHistoryWasRewritten_SaysTheChangesWereNotPushed()
    {
        SetupPush().ThrowsAsync(new BranchPushRefusedException("the branch history was rewritten during the run"));

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3, withCi: true), CancellationToken.None);

        AssertStopped("The changes could not be pushed: the branch history was rewritten during the run");
        _output.Should().Contain("⛔ the branch history was rewritten during the run");
    }

    [Fact]
    public async Task AnyOtherPushError_SaysTheChangesWereNotPushed_WithSecretsMasked()
    {
        SetupPush().ThrowsAsync(new InvalidOperationException("Push failed: branch protected for token hunter2-secret"));

        var context = BuildContext(maxRetries: 3, withCi: true,
            secrets: new Dictionary<string, string> { ["TOKEN"] = "hunter2-secret" });
        await _executor.ProceedToQualityGatesAsync(context, CancellationToken.None);

        _run.FailureReason.Should().StartWith("The changes could not be pushed: Push failed: branch protected")
            .And.NotContain("hunter2-secret");
        VerifyAgentCalls(Times.Never());
        VerifyFinalized(isDraft: true);
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _run.LatestQualityReport!.ExternalCi!.Details.Should().NotContain("hunter2-secret");
    }

    [Fact]
    public async Task ARefusedCiRetriggerPush_AfterAGoodPush_SaysTheChangesWereNotPushed()
    {
        _ci.Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineRunStatus { State = PipelineRunState.Pending, Jobs = [] });
        _repo.SetupSequence(r => r.PushBranchAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask)
            .ThrowsAsync(new BranchPushRefusedException("rewritten"));

        await _executor.ProceedToQualityGatesAsync(BuildContext(maxRetries: 3, withCi: true), CancellationToken.None);

        AssertStopped("The changes could not be pushed: rewritten");
        _run.HasPushedCommits.Should().BeTrue("the first push went through");
    }

    [Fact]
    public async Task ACiStatusErrorAfterAGoodPush_IsNotReportedAsAPushFailure()
    {
        _ci.Setup(p => p.GetRunStatusAsync(It.IsAny<BranchName>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("502 from the CI provider"));

        var report = await _executor.AppendExternalCiIfNeededAsync(
            BuildContext(withCi: true), PassingReport, allowEmptyCommit: false);

        report.ExternalCi!.Details.Should().Contain("502 from the CI provider").And.NotContain("could not be pushed");
        _run.FailureReason.Should().BeNull();
    }

    [Fact]
    public async Task APushErrorOfAnotherRunType_KeepsItsOwnGate()
    {
        _run = CreateRun(PipelineRunType.Implementation);
        SetupPush().ThrowsAsync(new InvalidOperationException("Push failed: branch protected"));

        var report = await _executor.AppendExternalCiIfNeededAsync(
            BuildContext(withCi: true), PassingReport, allowEmptyCommit: false);

        report.ExternalCi!.Details.Should().Be("External CI error: Push failed: branch protected");
        report.ExternalCi.IsInfrastructureFailure.Should().BeNull();
        _run.FailureReason.Should().BeNull();
    }

    // ── Commit and push ───────────────────────────────────────────────────────

    [Theory]
    [InlineData(PipelineRunType.Rework, "fix: address review feedback\n\nAutomated implementation via pipeline")]
    [InlineData(PipelineRunType.Implementation, "feat: Add caching (#61)\n\nAutomated implementation via pipeline")]
    public async Task CommitAndPush_UsesTheRunsCommitMessage_AndRecordsThePush(PipelineRunType runType, string message)
    {
        _run = CreateRun(runType);

        await _executor.AppendExternalCiIfNeededAsync(BuildContext(withCi: true), PassingReport, allowEmptyCommit: false);

        _commitMessages.Should().Equal(message);
        _run.HasPushedCommits.Should().BeTrue();
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private void AssertStopped(string reason)
    {
        _run.FailureReason.Should().Be(reason);
        VerifyAgentCalls(Times.Never());
        VerifyFinalized(isDraft: true);
        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        var gate = _run.LatestQualityReport!.ExternalCi!;
        gate.Passed.Should().BeFalse();
        gate.Details.Should().Be(reason);
        gate.IsInfrastructureFailure.Should().BeTrue();
    }

    private Moq.Language.Flow.ISetup<IRepositoryProvider, Task> SetupPush() =>
        _repo.Setup(r => r.PushBranchAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()));

    private void SetupGates(QualityGateReport report) =>
        _validator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<QualityGateConfiguration>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(report);

    private void SetupAgent(AgentResult result) =>
        _agent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(result);

    private void VerifyAgentCalls(Times times) =>
        _agent.Verify(a => a.ExecuteAsync(
            It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()), times);

    private void VerifyValidatorCalls(Times times) =>
        _validator.Verify(v => v.ValidateAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<QualityGateConfiguration>>(), It.IsAny<CancellationToken>()), times);

    private void VerifyFinalized(bool isDraft)
    {
        _callbacks.Verify(c => c.FinalizePullRequest(_run, isDraft, It.IsAny<CancellationToken>()), Times.Once);
        _callbacks.Verify(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    private static PipelineRun CreateRun(PipelineRunType runType) => new()
    {
        RunId = "rework-gates-test",
        IssueIdentifier = "61",
        IssueTitle = "Add caching",
        IssueProviderConfigId = "rp-1",
        RepoProviderConfigId = "rp-1",
        RunType = runType,
        WorkspacePath = Path.GetTempPath(),
        BranchName = "fix/cache",
        LinkedPullRequest = new LinkedPullRequest
        {
            Number = PrNumber,
            BranchName = "fix/cache",
            Url = "https://github.com/org/repo/pull/61",
            IsDraft = false
        }
    };

    private QualityGateContext BuildContext(
        int maxRetries = 0, bool withCi = false, IReadOnlyDictionary<string, string>? secrets = null) => new()
        {
            Run = _run,
            Config = new PipelineConfiguration
            {
                AgentTimeout = TimeSpan.FromMinutes(10),
                MaxRetries = maxRetries,
                MaxInfrastructureRetries = 0,
                CiCancelledMoveMaxRetries = 0,
                CiNotStartedTimeout = TimeSpan.FromMilliseconds(1),
                CiNotStartedMaxRetries = 1,
                ExternalCiPollInterval = TimeSpan.FromMilliseconds(5),
                ExternalCiTimeout = TimeSpan.FromMinutes(5),
                TransientRetryDelay = TimeSpan.FromMilliseconds(1),
                StallPollInterval = TimeSpan.FromMilliseconds(50),
                StallWarningInterval = TimeSpan.FromHours(1)
            },
            AgentProvider = _agent.Object,
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            Callbacks = _callbacks.Object,
            RepoProvider = _repo.Object,
            PipelineProvider = withCi ? _ci.Object : null,
            InjectedSecrets = secrets,
            QualityGateConfigs = [new QualityGateConfiguration { Id = "qg-1", DisplayName = "Default" }]
        };
}
