using AwesomeAssertions;
using Moq;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Verifies every quality gate evaluation reaches the host callback (issue #4654),
/// alongside the default no-op implementations on the callback interface and base class.
/// </summary>
public sealed class QualityGateExecutorGateReportTests
{
    private readonly Mock<IQualityGateValidator> _validator = new();
    private readonly Mock<IAgentProvider> _agent = new();
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IAgentIssueOperations> _issueOps = new();
    private readonly Mock<IRepositoryProvider> _repo = new();
    private readonly Mock<IPipelineRunHistoryService> _history = new();
    private readonly Mock<Serilog.ILogger> _logger = new();
    private readonly PipelineRun _run;
    private readonly QualityGateExecutor _executor;
    private readonly List<QualityGateReport> _reported = [];

    private static readonly QualityGateReport FailingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build failed for gate report test" },
        Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests failed for gate report test" }
    };

    private static readonly QualityGateReport PassingReport = new()
    {
        Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "Build passed for gate report test" },
        Tests = new GateResult { GateName = "Tests", Passed = true, Details = "Tests passed for gate report test" }
    };

    public QualityGateExecutorGateReportTests()
    {
        _run = new PipelineRun
        {
            RunId = $"gate-report-{Guid.NewGuid():N}",
            IssueIdentifier = "4654",
            IssueTitle = "Quality gate reports every evaluation",
            IssueProviderConfigId = "ip-gate-report",
            RepoProviderConfigId = "rp-gate-report",
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"qg-gate-report-{Guid.NewGuid():N}")
        };
        _executor = new QualityGateExecutor(
            _validator.Object,
            new PullRequestOrchestrator(_logger.Object),
            new CiLogWriter(_logger.Object),
            new FeedbackService(_logger.Object),
            _logger.Object,
            _history.Object);

        _callbacks.Setup(c => c.FinalizePullRequest(It.IsAny<PipelineRun>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        _callbacks.Setup(c => c.ReportQualityGateResult(It.IsAny<QualityGateReport>()))
            .Callback<QualityGateReport>(_reported.Add);
        _history.Setup(h => h.GetRunHistoryAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PipelineRunSummary>());
        _agent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = false });
        _agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult
            {
                ExitCode = 0,
                OutputLines = ["Applied fix"],
                Usage = new TokenUsage { InputTokens = 20, OutputTokens = 10 }
            });
    }

    [Fact]
    public async Task FailingThenPassingGates_ReportsEachEvaluation()
    {
        var validationCount = 0;
        _validator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>(),
                It.IsAny<Action<PipelineRunEventReport>?>()))
            .ReturnsAsync(() => ++validationCount == 1 ? FailingReport : PassingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig()), CancellationToken.None);

        var recorded = _run.QualityGateHistory.ToArray();
        _reported.Count.Should().BeGreaterThanOrEqualTo(2);
        _reported.Should().HaveCount(recorded.Length);
        for (var i = 0; i < _reported.Count; i++)
            _reported[i].Should().BeSameAs(recorded[i]);
        _reported[0].AllPassed.Should().BeFalse();
        _reported[1].AllPassed.Should().BeTrue();
        _reported.Skip(1).All(r => r.AllPassed).Should().BeTrue();
    }

    [Fact]
    public async Task RetryExhaustion_ReportsEveryAttempt()
    {
        _validator.Setup(v => v.ValidateAsync(
                It.IsAny<WorkspacePath>(),
                It.IsAny<IReadOnlyList<QualityGateConfiguration>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(FailingReport);

        await _executor.ProceedToQualityGatesAsync(BuildContext(CreateConfig(maxRetries: 2)), CancellationToken.None);

        var recorded = _run.QualityGateHistory.ToArray();
        recorded.Length.Should().Be(3);
        _reported.Should().HaveCount(recorded.Length);
        for (var i = 0; i < _reported.Count; i++)
            _reported[i].Should().BeSameAs(recorded[i]);
        _reported.All(r => !r.AllPassed).Should().BeTrue();
    }

    [Fact]
    public void ReportQualityGateResult_DefaultInterfaceImplementation_IsNoOp()
    {
        IPipelineCallbacks callbacks = new DefaultCallbacks();

        var act = () => callbacks.ReportQualityGateResult(PassingReport);

        act.Should().NotThrow();
    }

    [Fact]
    public void ReportQualityGateResult_BaseClassImplementation_IsNoOp()
    {
        PipelineCallbacksBase callbacks = new BaseCallbacks(_run);

        var act = () => callbacks.ReportQualityGateResult(PassingReport);

        act.Should().NotThrow();
    }

    private static PipelineConfiguration CreateConfig(int maxRetries = 1) => new()
    {
        MaxRetries = maxRetries,
        AgentTimeout = TimeSpan.FromMinutes(10),
        StallPollInterval = TimeSpan.FromMilliseconds(50),
        StallWarningInterval = TimeSpan.FromHours(1),
        TransientRetryDelay = TimeSpan.Zero
    };

    private QualityGateContext BuildContext(PipelineConfiguration config) => new()
    {
        Run = _run,
        Config = config,
        AgentProvider = _agent.Object,
        IssueOps = _issueOps.Object,
        Callbacks = _callbacks.Object,
        RepoProvider = _repo.Object,
        QualityGateConfigs = [new QualityGateConfiguration { DisplayName = "Gate report QGC", CompilationCommand = "dotnet" }]
    };

    private sealed class DefaultCallbacks : IPipelineCallbacks
    {
        public void TransitionTo(PipelineStep step) { }
        public void EmitOutputLine(string line) { }
        public void NotifyChange() { }
        public Task AddRunToHistoryAsync(PipelineRun run) => Task.CompletedTask;
        public Task UpdateFileChangeStats(PipelineRun run) => Task.CompletedTask;
        public Task SwapAgentLabel(IssueIdentifier issueIdentifier, string label, CancellationToken ct) => Task.CompletedTask;
        public Task RemoveAllAgentLabels(IssueIdentifier issueIdentifier, CancellationToken ct) => Task.CompletedTask;
        public Task CreatePullRequest(PipelineRun run, bool isDraft, CancellationToken ct) => Task.CompletedTask;
        public Task CreateDraftPrIfNotExists(PipelineRun run, CancellationToken ct) => Task.CompletedTask;
        public Task FinalizePullRequest(PipelineRun run, bool isDraft, CancellationToken ct) => Task.CompletedTask;
        public Task ReportBrainSyncResult(bool contextLoaded, int knowledgeFileCount) => Task.CompletedTask;
    }

    private sealed class BaseCallbacks(PipelineRun run) : PipelineCallbacksBase
    {
        protected override PipelineRun Run => run;
        public override void TransitionTo(PipelineStep step) { }
        public override void EmitOutputLine(string line) { }
        public override void NotifyChange() { }
        public override Task AddRunToHistoryAsync(PipelineRun r) => Task.CompletedTask;
        public override Task UpdateFileChangeStats(PipelineRun r) => Task.CompletedTask;
        public override Task SwapAgentLabel(IssueIdentifier id, string label, CancellationToken ct) => Task.CompletedTask;
        public override Task RemoveAllAgentLabels(IssueIdentifier id, CancellationToken ct) => Task.CompletedTask;
        public override Task CreatePullRequest(PipelineRun r, bool isDraft, CancellationToken ct) => Task.CompletedTask;
        public override Task FinalizePullRequest(PipelineRun r, bool isDraft, CancellationToken ct) => Task.CompletedTask;
        public override Task ReportBrainSyncResult(bool loaded, int count) => Task.CompletedTask;
    }
}
