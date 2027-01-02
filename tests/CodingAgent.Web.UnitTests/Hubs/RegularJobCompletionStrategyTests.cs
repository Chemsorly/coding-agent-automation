using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Unit tests for <see cref="RegularJobCompletionStrategy"/> in isolation.
/// Tests verify the regular completion path independently of consolidation logic.
/// </summary>
public sealed class RegularJobCompletionStrategyTests
{
    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<IRunLifecycleManager> _lifecycleManager = new();
    private readonly Mock<IChangeNotifier> _changeNotifier = new();
    private readonly Mock<ILogger> _logger = new();

    private RegularJobCompletionStrategy CreateStrategy() => new(
        _facade.Object,
        _lifecycleManager.Object,
        _changeNotifier.Object,
        _logger.Object);

    private static PipelineRun MakeRun(string jobId = "job-1") => new()
    {
        RunId = jobId,
        IssueIdentifier = "org/repo#42",
        IssueTitle = "Test Issue",
        IssueProviderConfigId = "issue-cfg-1",
        RepoProviderConfigId = "repo-cfg-1",
        AgentProviderConfigId = "agent-cfg-1"
    };

    // ── Status routing ────────────────────────────────────────────────────────

    [Fact]
    public async Task Completed_step_calls_CompleteRunAsync_with_Succeeded()
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync("job-1", WorkItemStatus.Succeeded, null, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        _lifecycleManager.Verify(l => l.CompleteRunAsync(
            "job-1", WorkItemStatus.Succeeded, null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Failed_step_with_explicit_reason_calls_CompleteRunAsync_with_that_reason()
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            FailureReason = "build failed",
            FailureCategory = FailureReason.AgentError
        };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync("job-1", WorkItemStatus.Failed, "build failed", FailureReason.AgentError, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        _lifecycleManager.Verify(l => l.CompleteRunAsync(
            "job-1", WorkItemStatus.Failed, "build failed", FailureReason.AgentError, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Failed_step_with_null_reason_uses_agent_reported_failure_fallback()
    {
        // Fills the gap identified in prior review: no test pinned the "Agent reported failure" fallback string.
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            FailureReason = null,
            FailureCategory = null
        };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync("job-1", WorkItemStatus.Failed, "Agent reported failure", FailureReason.AgentError, It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        _lifecycleManager.Verify(l => l.CompleteRunAsync(
            "job-1", WorkItemStatus.Failed, "Agent reported failure", FailureReason.AgentError, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ── Race condition (null CompleteRunAsync result) ─────────────────────────

    [Fact]
    public async Task Null_CompleteRunAsync_result_falls_back_to_direct_TransitionWorkItemAsync()
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };

        // CompleteRunAsync returns null — simulates race with RevertFailedDistributionAsync
        _lifecycleManager
            .Setup(l => l.CompleteRunAsync("job-1", WorkItemStatus.Succeeded, It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineRun?)null);

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        _facade.Verify(f => f.TransitionWorkItemAsync(
            "job-1", WorkItemStatus.Succeeded, It.IsAny<CancellationToken>(), null, null), Times.Once);
    }

    [Theory]
    [InlineData(false, false)] // rejected: the other path's status and label stand
    [InlineData(true, true)]   // took effect (timeout recovery): this payload's label must follow
    public async Task Null_CompleteRunAsync_result_returns_whether_the_direct_transition_took_effect(
        bool transitioned, bool expected)
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };
        _lifecycleManager
            .Setup(l => l.CompleteRunAsync("job-1", WorkItemStatus.Succeeded, It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineRun?)null);
        _facade
            .Setup(f => f.TransitionWorkItemAsync("job-1", WorkItemStatus.Succeeded, It.IsAny<CancellationToken>(), null, null))
            .ReturnsAsync(transitioned);

        var result = await CreateStrategy().ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        result.Should().Be(expected);
    }

    // ── Defensive cleanup path ────────────────────────────────────────────────

    [Theory]
    [InlineData(false, false)] // rejected (e.g. the JobController's timeout won, #3009): its label stands
    [InlineData(true, true)]   // took effect: this payload's label follows
    public async Task Fallback_transition_throws_returns_whether_the_defensive_transition_took_effect(
        bool defensiveTransitioned, bool expected)
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Cancelled, CompletedAt = DateTimeOffset.UtcNow };
        _lifecycleManager
            .Setup(l => l.CompleteRunAsync("job-1", WorkItemStatus.Cancelled, It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineRun?)null);
        // The fallback transition fails (a DB blip); the defensive one runs after the DB recovered.
        _facade
            .SetupSequence(f => f.TransitionWorkItemAsync("job-1", WorkItemStatus.Cancelled, It.IsAny<CancellationToken>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>()))
            .ThrowsAsync(new InvalidOperationException("DB failure"))
            .ReturnsAsync(defensiveTransitioned);

        var result = await CreateStrategy().ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task CompleteRunAsync_throws_invokes_defensive_cleanup_with_defensive_fallback_string()
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            FailureReason = null,   // null forces fallback to be used
            FailureCategory = null
        };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync("job-1", WorkItemStatus.Failed, It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB failure"));

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        // Must use the defensive-cleanup specific fallback, not "Agent reported failure"
        _facade.Verify(f => f.TransitionWorkItemAsync(
            "job-1", WorkItemStatus.Failed, It.IsAny<CancellationToken>(),
            "Agent reported failure (defensive cleanup after exception)",
            FailureReason.AgentError), Times.Once);
    }

    [Fact]
    public async Task CompleteRunAsync_throws_removes_run_and_marks_issue_complete()
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB failure"));

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        _facade.Verify(f => f.RemoveRun("job-1"), Times.Once);
    }
    // ── JobCompletionMapper ───────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_applies_JobCompletionMapper_to_run()
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            PullRequestUrl = "https://github.com/org/repo/pull/99"
        };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        // Verify JobCompletionMapper.Apply was called by checking the observable side-effect
        run.PullRequestUrl.Should().Be("https://github.com/org/repo/pull/99");
    }

    [Fact]
    public async Task ExecuteAsync_calls_ReplaceRun_with_mutated_run_before_CompleteRunAsync()
    {
        // Regression guard for distributed mode: _facade.ReplaceRun must be called with
        // PullRequestUrl and CompletedAtOffset already set (from JobCompletionMapper.Apply),
        // and it must be called BEFORE CompleteRunAsync. Without ReplaceRun, DistributedRunService
        // re-deserializes from Redis on CompleteRunAsync's RemoveRun call and gets the pre-Apply
        // snapshot, causing CompletedAt/PullRequestUrl/TotalTokens to be null/zero in the DB.
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            PullRequestUrl = "https://github.com/org/repo/pull/99"
        };

        var callOrder = new List<string>();

        _facade
            .Setup(f => f.ReplaceRun(It.IsAny<PipelineRun>()))
            .Callback<PipelineRun>(_ => callOrder.Add("ReplaceRun"));

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(run)
            .Callback(() => callOrder.Add("CompleteRunAsync"));

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        // ReplaceRun was called exactly once, with PullRequestUrl and CompletedAtOffset already set
        _facade.Verify(f => f.ReplaceRun(It.Is<PipelineRun>(r =>
            r.PullRequestUrl == "https://github.com/org/repo/pull/99" &&
            r.CompletedAtOffset.HasValue)), Times.Once);

        // ReplaceRun came before CompleteRunAsync
        callOrder.Should().ContainInOrder("ReplaceRun", "CompleteRunAsync");
    }

    // ── BrainInboxFileUrl warning ─────────────────────────────────────────────

    [Theory]
    [InlineData("http://example.com/x")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative/path")]
    public async Task ExecuteAsync_DroppedBrainInboxFileUrl_LogsWarning(string url)
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            BrainInboxFileUrl = url
        };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        await CreateStrategy().ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        run.BrainInboxFileUrl.Should().BeNull();
        _logger.Verify(
            l => l.Warning(
                It.Is<string>(s => s.Contains("dropped agent link BrainInboxFileUrl")),
                It.Is<string>(id => id == "job-1")),
            Times.Once);
    }

    [Fact]
    public async Task ExecuteAsync_KeptBrainInboxFileUrl_DoesNotLogWarning()
    {
        const string link = "https://github.com/org/repo/commit/abc123";
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            BrainInboxFileUrl = link
        };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        await CreateStrategy().ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        run.BrainInboxFileUrl.Should().Be(link);
        _logger.Verify(
            l => l.Warning(
                It.Is<string>(s => s.Contains("dropped agent link BrainInboxFileUrl")),
                It.Is<string>(id => id == "job-1")),
            Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://github.com/org/repo/commit/existing")]
    public async Task ExecuteAsync_NullPayloadBrainInboxFileUrl_KeepsExistingLinkAndDoesNotLogWarning(string? existingLink)
    {
        var run = MakeRun();
        run.BrainInboxFileUrl = existingLink;
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Completed,
            CompletedAt = DateTimeOffset.UtcNow,
            BrainInboxFileUrl = null
        };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        await CreateStrategy().ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        run.BrainInboxFileUrl.Should().Be(existingLink);
        _logger.Verify(
            l => l.Warning(
                It.Is<string>(s => s.Contains("dropped agent link BrainInboxFileUrl")),
                It.Is<string>(id => id == "job-1")),
            Times.Never);
    }

    // ── Notifications ─────────────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_calls_NotifyChange()
    {
        var run = MakeRun();
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        _changeNotifier.Verify(c => c.NotifyChange(), Times.Once);
    }

    [Fact]
    public async Task WhenDefensiveCleanupIsCancelledToken_TransitionStillAttempted()
    {
        // Regression guard: DefensiveRunCleanupAsync must use CancellationToken.None, not the
        // caller-supplied ct, so the transition is attempted even when ct is already cancelled
        // (e.g., during host shutdown).
        var run = MakeRun();
        var payload = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Failed,
            CompletedAt = DateTimeOffset.UtcNow,
            FailureReason = null,
            FailureCategory = null
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // ct is already cancelled — simulates host shutdown

        // TODO [WARNING]: The mock throws unconditionally regardless of the CancellationToken state,
        // so the pre-cancelled token above is scenery rather than the mechanism that triggers the
        // defensive path. A more precise test would set up CompleteRunAsync to throw
        // OperationCanceledException when called with a cancelled token (matching the actual
        // shutdown-cancellation scenario), ensuring the defensive path fires for the right reason.
        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB failure"));

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, cts.Token);

        // Must call TransitionWorkItemAsync with CancellationToken.None, not the pre-cancelled token
        _facade.Verify(f => f.TransitionWorkItemAsync(
            "job-1",
            It.IsAny<WorkItemStatus>(),
            It.Is<CancellationToken>(ct => ct == CancellationToken.None),
            It.IsAny<string?>(),
            It.IsAny<FailureReason?>()), Times.Once);
    }

    // ── Agent isolation ───────────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_does_not_call_TransitionStatus()
    {
        // Strategy must not touch agent state — that is the caller's responsibility
        var run = MakeRun();
        var payload = new JobCompletionPayload { FinalStep = PipelineStep.Completed, CompletedAt = DateTimeOffset.UtcNow };

        _lifecycleManager
            .Setup(l => l.CompleteRunAsync(It.IsAny<RunId>(), It.IsAny<WorkItemStatus>(),
                It.IsAny<string?>(), It.IsAny<FailureReason?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(run);

        var strategy = CreateStrategy();
        await strategy.ExecuteAsync(new JobId("job-1"), run, payload, null, CancellationToken.None);

        _facade.Verify(f => f.TransitionStatus(It.IsAny<AgentId>(), It.IsAny<AgentStatus>()), Times.Never);
    }
}
