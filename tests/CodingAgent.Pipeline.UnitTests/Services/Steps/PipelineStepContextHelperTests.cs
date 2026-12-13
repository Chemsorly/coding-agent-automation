using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Services.Steps;

public class PipelineStepContextHelperTests
{
    private readonly Mock<IRepositoryProvider> _repoProvider = new();
    private readonly Mock<IAgentProvider> _agentProvider = new();
    private readonly Mock<IConfigurationStore> _configStore = new();
    private readonly Mock<IAgentIssueOperations> _issueOps = new();
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Serilog.ILogger _logger = new Serilog.LoggerConfiguration().CreateLogger();
    private readonly PipelineRun _run;

    public PipelineStepContextHelperTests()
    {
        _run = new PipelineRun
        {
            RunId = "test-run-id",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "issue-config",
            RepoProviderConfigId = "repo-config",
            StartedAt = DateTime.UtcNow,
            CurrentStep = PipelineStep.Created,
            RepositoryName = "owner/repo"
        };

        _callbacks.Setup(c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    private PipelineStepContext BuildContext()
    {
        var prOrchestrator = new PullRequestOrchestrator(_logger);
        return new PipelineStepContext
        {
            Run = _run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() },
            RepoProvider = _repoProvider.Object,
            AgentProvider = _agentProvider.Object,
            BrainProvider = null,
            PipelineProvider = null,
            Cts = new CancellationTokenSource(),
            ConfigStore = _configStore.Object,
            IssueProvider = null,
            Callbacks = _callbacks.Object,
            IssueOps = _issueOps.Object,
            AgentExecution = new AgentPhaseExecutor(_logger),
            QualityGates = new QualityGateExecutor(
                Mock.Of<IQualityGateValidator>(), prOrchestrator, new CiLogWriter(_logger), new FeedbackService(_logger), _logger),
            BrainSync = null,
            PrOrchestrator = prOrchestrator,
            Logger = _logger
        };
    }

    // ── TryCriticalAsync ──

    [Fact]
    public async Task TryCriticalAsync_Success_ReturnsContinue()
    {
        var context = BuildContext();
        var result = await context.TryCriticalAsync(() => Task.CompletedTask, "test action");
        result.Should().Be(StepResult.Continue);
    }

    [Fact]
    public async Task TryCriticalAsync_Exception_ReturnsStop()
    {
        var context = BuildContext();
        var result = await context.TryCriticalAsync(
            () => throw new InvalidOperationException("boom"), "test action");
        result.Should().Be(StepResult.Stop);
    }

    [Fact]
    public async Task TryCriticalAsync_Exception_SetsFailureReason()
    {
        var context = BuildContext();
        await context.TryCriticalAsync(
            () => throw new InvalidOperationException("boom"), "test action");
        _run.FailureReason.Should().Be("test action failed: boom");
    }

    [Fact]
    public async Task TryCriticalAsync_OperationCanceledException_Propagates()
    {
        var context = BuildContext();
        var act = () => context.TryCriticalAsync(
            () => throw new OperationCanceledException(), "test action");
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── TryNonCriticalAsync ──

    [Fact]
    public async Task TryNonCriticalAsync_Success_ReturnsContinue()
    {
        var context = BuildContext();
        var result = await context.TryNonCriticalAsync(() => Task.CompletedTask, "test action");
        result.Should().Be(StepResult.Continue);
    }

    [Fact]
    public async Task TryNonCriticalAsync_Exception_ReturnsContinue()
    {
        var context = BuildContext();
        var result = await context.TryNonCriticalAsync(
            () => throw new InvalidOperationException("boom"), "test action");
        result.Should().Be(StepResult.Continue);
    }

    [Fact]
    public async Task TryNonCriticalAsync_Exception_InvokesOnFailure()
    {
        var context = BuildContext();
        var called = false;
        await context.TryNonCriticalAsync(
            () => throw new InvalidOperationException("boom"), "test action",
            onFailure: () => called = true);
        called.Should().BeTrue();
    }

    [Fact]
    public async Task TryNonCriticalAsync_Success_DoesNotInvokeOnFailure()
    {
        var context = BuildContext();
        var called = false;
        await context.TryNonCriticalAsync(
            () => Task.CompletedTask, "test action",
            onFailure: () => called = true);
        called.Should().BeFalse();
    }

    [Fact]
    public async Task TryNonCriticalAsync_OperationCanceledException_Propagates()
    {
        var context = BuildContext();
        var act = () => context.TryNonCriticalAsync(
            () => throw new OperationCanceledException(), "test action");
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── FailRunAsync ──

    [Fact]
    public async Task FailRunAsync_SwapsThroughCallbacks_NotIssueOps()
    {
        var emitted = new List<string>();
        _callbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>()))
            .Callback<string>(emitted.Add);
        var context = BuildContext();

        await context.FailRunAsync("boom", CancellationToken.None);

        _run.FailureReason.Should().Be("boom");
        _run.CompletedAt.Should().NotBeNull();
        _run.FinalLabel.Should().Be(AgentLabels.Error);
        _callbacks.Verify(
            c => c.SwapAgentLabel(_run.IssueIdentifier, AgentLabels.Error, It.IsAny<CancellationToken>()),
            Times.Once);
        _issueOps.Verify(
            o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        emitted.Should().Equal("❌ Pipeline failed: boom");
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
        _callbacks.Verify(c => c.AddRunToHistoryAsync(_run), Times.Once);
    }

    [Fact]
    public async Task FailRunAsync_WithFailureCategory_SetsIt()
    {
        var context = BuildContext();

        await context.FailRunAsync("boom", FailureReason.InfrastructureFailure, CancellationToken.None);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        _run.FinalLabel.Should().Be(AgentLabels.Error);
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
    }

    [Fact]
    public async Task FailRunAsync_WhenHistoryWriteThrows_Propagates()
    {
        _callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
            .ThrowsAsync(new InvalidOperationException("history down"));
        var context = BuildContext();

        var act = () => context.FailRunAsync("boom");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("history down");
        _run.CompletedAt.Should().NotBeNull("the run is finalized before the history write");
    }
}
