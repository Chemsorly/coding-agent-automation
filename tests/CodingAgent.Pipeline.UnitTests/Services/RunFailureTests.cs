using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Moq;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Unit tests for <see cref="RunFailure.FailAsync"/> — the single terminal sequence every pipeline
/// failure path uses. Each branch and the history-write contract are pinned here, independently of the
/// callers.
/// </summary>
public class RunFailureTests
{
    private readonly Mock<IPipelineCallbacks> _callbacks = new();
    private readonly Mock<IAgentIssueOperations> _issueOps = new();
    private readonly PipelineRun _run;

    public RunFailureTests()
    {
        _run = new PipelineRun
        {
            RunId = "run-failure",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            WorkspacePath = Path.Combine(Path.GetTempPath(), "run-failure")
        };
    }

    private FailPhaseRequest Request(
        string reason = "boom",
        PipelineStep step = PipelineStep.Failed,
        CancellationToken ct = default) =>
        new(_run, reason, step, _callbacks.Object, ct);

    [Fact]
    public async Task FailAsync_SetsFailureReasonMarksCompletedTransitionsAndRecords()
    {
        var before = DateTime.UtcNow;

        var result = await RunFailure.FailAsync(Request("boom"));

        result.Should().BeFalse("the helper always tells the phase to stop");
        _run.FailureReason.Should().Be("boom");
        _run.CompletedAt.Should().NotBeNull();
        _run.CompletedAt!.Value.Should().BeOnOrAfter(before);
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Once);
        _callbacks.Verify(c => c.AddRunToHistoryAsync(_run), Times.Once);
    }

    [Fact]
    public async Task FailAsync_TransitionsToTheRequestedStep()
    {
        await RunFailure.FailAsync(Request("not ready", PipelineStep.Completed));

        _callbacks.Verify(c => c.TransitionTo(PipelineStep.Completed), Times.Once);
        _callbacks.Verify(c => c.TransitionTo(PipelineStep.Failed), Times.Never);
    }

    [Fact]
    public async Task FailAsync_WithSwap_SetsFinalLabelAndSwapsThroughIssueOps()
    {
        var request = Request() with
        {
            Swap = LabelSwap.ViaIssueOps(_issueOps.Object, _run.IssueIdentifier, AgentLabels.Error)
        };

        await RunFailure.FailAsync(request);

        _run.FinalLabel.Should().Be(AgentLabels.Error);
        _issueOps.Verify(
            o => o.SwapLabelAsync(_run.IssueIdentifier, AgentLabels.Error, It.IsAny<CancellationToken>()),
            Times.Once);
        _callbacks.Verify(
            c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FailAsync_WithSwap_CanUseTheCallbacksChannel()
    {
        var request = Request() with
        {
            Swap = LabelSwap.ViaCallbacks(_callbacks.Object, _run.IssueIdentifier, AgentLabels.Error)
        };

        await RunFailure.FailAsync(request);

        _run.FinalLabel.Should().Be(AgentLabels.Error);
        _callbacks.Verify(
            c => c.SwapAgentLabel(_run.IssueIdentifier, AgentLabels.Error, It.IsAny<CancellationToken>()),
            Times.Once);
        _issueOps.Verify(
            o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FailAsync_MarksCompletedBeforeSwapping()
    {
        DateTime? completedAtDuringSwap = null;
        var request = Request() with
        {
            Swap = new LabelSwap(AgentLabels.Error, _ =>
            {
                completedAtDuringSwap = _run.CompletedAt;
                return Task.CompletedTask;
            })
        };

        await RunFailure.FailAsync(request);

        completedAtDuringSwap.Should().NotBeNull(
            "Run.MarkCompleted() must run before the label swap, as it did in every replaced copy");
    }

    [Fact]
    public async Task FailAsync_PassesTheRequestTokenToTheSwap()
    {
        using var cts = new CancellationTokenSource();
        var capturedToken = CancellationToken.None;
        var request = Request(ct: cts.Token) with
        {
            Swap = new LabelSwap(AgentLabels.Error, token =>
            {
                capturedToken = token;
                return Task.CompletedTask;
            })
        };

        await RunFailure.FailAsync(request);

        capturedToken.Should().Be(cts.Token);
    }

    [Fact]
    public async Task FailAsync_WithoutSwap_LeavesFinalLabelUnsetAndSwapsNothing()
    {
        await RunFailure.FailAsync(Request());

        _run.FinalLabel.Should().BeNull("a path with no label must not record one");
        _issueOps.Verify(
            o => o.SwapLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _callbacks.Verify(
            c => c.SwapAgentLabel(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FailAsync_WithFailureCategory_SetsIt()
    {
        var request = Request() with { FailureCategory = FailureReason.InfrastructureFailure };

        await RunFailure.FailAsync(request);

        _run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
    }

    [Fact]
    public async Task FailAsync_WithoutFailureCategory_LeavesItUnset()
    {
        _run.FailureCategory = FailureReason.GateRejected;

        await RunFailure.FailAsync(Request());

        _run.FailureCategory.Should().Be(FailureReason.GateRejected,
            "the helper must not clear a category the caller already set");
    }

    [Fact]
    public async Task FailAsync_WithOutputLine_EmitsItExactly()
    {
        var emitted = new List<string>();
        _callbacks.Setup(c => c.EmitOutputLine(It.IsAny<string>()))
            .Callback<string>(emitted.Add);
        var request = Request() with { OutputLine = "❌ Pipeline failed: boom" };

        await RunFailure.FailAsync(request);

        emitted.Should().Equal("❌ Pipeline failed: boom");
    }

    [Fact]
    public async Task FailAsync_WithoutOutputLine_EmitsNothing()
    {
        await RunFailure.FailAsync(Request());

        _callbacks.Verify(c => c.EmitOutputLine(It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task FailAsync_WhenAddRunToHistoryThrows_Propagates()
    {
        _callbacks.Setup(c => c.AddRunToHistoryAsync(It.IsAny<PipelineRun>()))
            .ThrowsAsync(new InvalidOperationException("history down"));

        var act = () => RunFailure.FailAsync(Request());

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("history down");
        _run.CompletedAt.Should().NotBeNull("the write happens last, after the run was finalized");
    }

    [Fact]
    public async Task FailAsync_WithNullRequest_Throws()
    {
        var act = () => RunFailure.FailAsync(null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }
}
