using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure;
using Moq;
using Octokit;

namespace CodingAgent.Infrastructure.UnitTests;

public class GitHubActionsPipelineProviderTests
{
    // Timeout for WaitForCompletionAsync tests that end on a terminal state: they do not exercise the
    // timeout, and any shorter wall-clock budget lets a stalled test host turn the result into Pending.
    private static readonly TimeSpan TerminalPollTimeout = TimeSpan.FromMinutes(10);

    private readonly Mock<IGitHubClient> _mockClient;
    private readonly Mock<IActionsClient> _mockActions;
    private readonly Mock<IActionsWorkflowsClient> _mockWorkflows;
    private readonly Mock<IActionsWorkflowRunsClient> _mockRuns;
    private readonly Mock<IActionsWorkflowJobsClient> _mockJobs;
    private readonly GitHubActionsPipelineProvider _provider;

    public GitHubActionsPipelineProviderTests()
    {
        _mockClient = new Mock<IGitHubClient>();
        _mockActions = new Mock<IActionsClient>();
        _mockWorkflows = new Mock<IActionsWorkflowsClient>();
        _mockRuns = new Mock<IActionsWorkflowRunsClient>();
        _mockJobs = new Mock<IActionsWorkflowJobsClient>();

        _mockClient.Setup(c => c.Actions).Returns(_mockActions.Object);
        _mockActions.Setup(a => a.Workflows).Returns(_mockWorkflows.Object);
        _mockWorkflows.Setup(w => w.Runs).Returns(_mockRuns.Object);
        _mockWorkflows.Setup(w => w.Jobs).Returns(_mockJobs.Object);

        _provider = new GitHubActionsPipelineProvider(
            new GitHubConnectionInfo("https://api.github.com", "owner", "repo"), _mockClient.Object, TimeSpan.FromMilliseconds(50));
    }

    [Fact]
    public async Task GetRunStatus_NoRuns_ReturnsPending()
    {
        SetupWorkflowRuns(Array.Empty<WorkflowRun>());

        var result = await _provider.GetRunStatusAsync("main", null, CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Pending);
        result.Jobs.Should().BeEmpty();
    }

    [Fact]
    public async Task GetRunStatus_AllPassed_ReturnsPassed()
    {
        var run = CreateWorkflowRun(1, "abc123", WorkflowRunStatus.Completed, WorkflowRunConclusion.Success);
        SetupWorkflowRuns(new[] { run });
        SetupJobs(1, new[] { CreateJob("build", WorkflowJobStatus.Completed, WorkflowJobConclusion.Success) });

        var result = await _provider.GetRunStatusAsync("main", "abc123", CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Passed);
        result.Jobs.Should().HaveCount(1);
        result.Jobs[0].Name.Should().Be("build");
        result.Jobs[0].State.Should().Be(PipelineRunState.Passed);
        result.CommitSha.Should().Be("abc123");
    }

    [Fact]
    public async Task GetRunStatus_OneFailed_ReturnsFailed()
    {
        var run = CreateWorkflowRun(1, "abc123", WorkflowRunStatus.Completed, WorkflowRunConclusion.Failure);
        SetupWorkflowRuns(new[] { run });
        SetupJobs(1, new[] { CreateJob("build", WorkflowJobStatus.Completed, WorkflowJobConclusion.Failure) });

        var result = await _provider.GetRunStatusAsync("main", "abc123", CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Failed);
        result.Jobs[0].State.Should().Be(PipelineRunState.Failed);
        result.Jobs[0].FailureReason.Should().Contain("build");
    }

    [Fact]
    public async Task GetRunStatus_InProgress_ReturnsRunning()
    {
        var run = CreateWorkflowRun(1, "abc123", WorkflowRunStatus.InProgress, null);
        SetupWorkflowRuns(new[] { run });
        SetupJobs(1, new[] { CreateJob("build", WorkflowJobStatus.InProgress, null) });

        var result = await _provider.GetRunStatusAsync("main", "abc123", CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Running);
    }

    [Fact]
    public async Task GetRunStatus_FiltersByCommitSha()
    {
        // The provider passes HeadSha="abc123" to the GitHub API as a server-side filter.
        // The mock simulates the real API by returning only the matching run (run1).
        // If the mock returned both runs, the provider would try to list jobs for run2
        // (which has no stub) and crash — so this test verifies the server-side filter contract.
        var run1 = CreateWorkflowRun(1, "abc123", WorkflowRunStatus.Completed, WorkflowRunConclusion.Success);
        SetupWorkflowRuns(new[] { run1 });
        SetupJobs(1, new[] { CreateJob("build", WorkflowJobStatus.Completed, WorkflowJobConclusion.Success) });

        var result = await _provider.GetRunStatusAsync("main", "abc123", CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Passed);
    }

    [Fact]
    public async Task WaitForCompletion_ReturnsWhenComplete()
    {
        var callCount = 0;
        _mockRuns.Setup(r => r.List("owner", "repo", It.IsAny<WorkflowRunsRequest>()))
            .ReturnsAsync(() =>
            {
                callCount++;
                var status = callCount < 3 ? WorkflowRunStatus.InProgress : WorkflowRunStatus.Completed;
                var conclusion = callCount < 3 ? (WorkflowRunConclusion?)null : WorkflowRunConclusion.Success;
                return new WorkflowRunsResponse(1, new[] { CreateWorkflowRun(1, "abc", status, conclusion) });
            });
        SetupJobs(1, new[] { CreateJob("build", WorkflowJobStatus.Completed, WorkflowJobConclusion.Success) });

        // This test validates polling behavior, not the timeout, so it uses a timeout that only a hang reaches.
        var result = await _provider.WaitForCompletionAsync("main", "abc", TerminalPollTimeout, CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Passed);
        callCount.Should().BeGreaterThanOrEqualTo(3);
    }

    [Fact]
    public async Task WaitForCompletion_TimesOut_ReturnsLastStatus()
    {
        var run = CreateWorkflowRun(1, "abc", WorkflowRunStatus.InProgress, null);
        SetupWorkflowRuns(new[] { run });
        SetupJobs(1, new[] { CreateJob("build", WorkflowJobStatus.InProgress, null) });

        // A poll interval far beyond the timeout: after the first poll returns Running, the loop waits
        // until the timeout cancels it, so no later poll races the timeout and the result can only be
        // the first poll's status. The timeout only has to outlast that first poll, which completes
        // synchronously against the mocks; 1s was not enough when CI stalled the test host mid-poll
        // (the timeout fired first and Pending came back), so 5s leaves room for such a stall.
        var provider = new GitHubActionsPipelineProvider(
            new GitHubConnectionInfo("https://api.github.com", "owner", "repo"), _mockClient.Object, TimeSpan.FromHours(1));

        var result = await provider.WaitForCompletionAsync("main", "abc", TimeSpan.FromSeconds(5), CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Running);
        _mockRuns.Verify(r => r.List("owner", "repo", It.IsAny<WorkflowRunsRequest>()), Times.Once,
            "only the first poll may run before the timeout");
    }

    [Theory]
    [InlineData(WorkflowJobStatus.Queued, null, PipelineRunState.Pending)]
    [InlineData(WorkflowJobStatus.InProgress, null, PipelineRunState.Running)]
    [InlineData(WorkflowJobStatus.Completed, WorkflowJobConclusion.Success, PipelineRunState.Passed)]
    [InlineData(WorkflowJobStatus.Completed, WorkflowJobConclusion.Failure, PipelineRunState.Failed)]
    [InlineData(WorkflowJobStatus.Completed, WorkflowJobConclusion.Cancelled, PipelineRunState.Cancelled)]
    // Skipped jobs (e.g. docker-push / publish-chart whose `if:` condition is false on a PR branch)
    // are intentionally not run — they are not failures. Mapping them to Failed caused the quality
    // gate to report "CI Cancelled. 2 job(s) failed: 'docker-push', 'publish-chart'" on every
    // PR-branch CI run where concurrency:cancel-in-progress killed the prior workflow run.
    // Neutral jobs did not fail either; reporting them as Failed sent the agent after a non-failure.
    [InlineData(WorkflowJobStatus.Completed, WorkflowJobConclusion.Skipped, PipelineRunState.Passed)]
    [InlineData(WorkflowJobStatus.Completed, WorkflowJobConclusion.Neutral, PipelineRunState.Passed)]
    [InlineData(WorkflowJobStatus.Completed, WorkflowJobConclusion.TimedOut, PipelineRunState.Failed)]
    public void MapJobState_MapsCorrectly(WorkflowJobStatus status, WorkflowJobConclusion? conclusion, PipelineRunState expected)
    {
        GitHubActionsPipelineProvider.MapJobState(status, conclusion).Should().Be(expected);
    }

    // --- GetJobLogsAsync Tests (REQ-4.1) ---

    [Fact]
    public async Task GetJobLogsAsync_PassesCorrectJobIdToOctokitApi()
    {
        const long expectedJobId = 42;
        const string expectedLogs = "Build output line 1\nBuild output line 2";

        _mockJobs.Setup(j => j.GetLogs("owner", "repo", expectedJobId))
            .ReturnsAsync(expectedLogs);

        var result = await _provider.GetJobLogsAsync(expectedJobId, CancellationToken.None);

        result.Should().Be(expectedLogs);
        _mockJobs.Verify(j => j.GetLogs("owner", "repo", expectedJobId), Times.Once);
    }

    [Fact]
    public async Task GetJobLogsAsync_ApiError_ReturnsNull()
    {
        _mockJobs.Setup(j => j.GetLogs("owner", "repo", It.IsAny<long>()))
            .ThrowsAsync(new ApiException("Not Found", System.Net.HttpStatusCode.NotFound));

        var result = await _provider.GetJobLogsAsync(99, CancellationToken.None);

        result.Should().BeNull();
    }

    [Fact]
    public async Task EnrichFailedJobsWithLogs_DelegatesToGetJobLogsAsync()
    {
        const long failedJobId = 100;
        const string logContent = "Error: compilation failed";

        // Set up a completed/failed run so WaitForCompletionAsync triggers enrichment
        var run = CreateWorkflowRun(1, "abc123", WorkflowRunStatus.Completed, WorkflowRunConclusion.Failure);
        SetupWorkflowRuns(new[] { run });
        SetupJobs(1, new[] { CreateJob("build", WorkflowJobStatus.Completed, WorkflowJobConclusion.Failure, failedJobId) });

        _mockJobs.Setup(j => j.GetLogs("owner", "repo", failedJobId))
            .ReturnsAsync(logContent);

        var result = await _provider.WaitForCompletionAsync("main", "abc123", TerminalPollTimeout, CancellationToken.None);

        result.State.Should().Be(PipelineRunState.Failed);
        result.Jobs.Should().HaveCount(1);
        result.Jobs[0].LogContent.Should().Be(logContent);
        _mockJobs.Verify(j => j.GetLogs("owner", "repo", failedJobId), Times.Once);
    }

    // --- AggregateState Tests ---
    // These tests exercise the AggregateState method and its extracted ClassifyRun helper,
    // covering all run-status classification paths (running, pending, failed, cancelled, passed).

    [Fact]
    public void AggregateState_EmptyList_ReturnsPending()
    {
        GitHubActionsPipelineProvider.AggregateState(Array.Empty<WorkflowRun>())
            .Should().Be(PipelineRunState.Pending);
    }

    [Fact]
    public void AggregateState_AllPassed_ReturnsPassed()
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Completed, WorkflowRunConclusion.Success),
            CreateWorkflowRun(2, "a", WorkflowRunStatus.Completed, WorkflowRunConclusion.Success)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Passed);
    }

    [Fact]
    public void AggregateState_OneInProgress_ReturnsRunning()
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Completed, WorkflowRunConclusion.Success),
            CreateWorkflowRun(2, "a", WorkflowRunStatus.InProgress, null)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Running);
    }

    [Fact]
    public void AggregateState_OneWaiting_ReturnsRunning()
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Waiting, null)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Running);
    }

    [Fact]
    public void AggregateState_OneQueued_ReturnsPending()
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Queued, null)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Pending);
    }

    [Fact]
    public void AggregateState_OneFailed_ReturnsFailed_EvenWithRunning()
    {
        // Early-return semantics: failed is surfaced immediately
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.InProgress, null),
            CreateWorkflowRun(2, "a", WorkflowRunStatus.Completed, WorkflowRunConclusion.Failure)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Failed);
    }

    [Fact]
    public void AggregateState_OneCancelled_ReturnsCancelled()
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Completed, WorkflowRunConclusion.Cancelled)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Cancelled);
    }

    [Fact]
    public void AggregateState_FailedTakesPriorityOverCancelled()
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Completed, WorkflowRunConclusion.Cancelled),
            CreateWorkflowRun(2, "a", WorkflowRunStatus.Completed, WorkflowRunConclusion.Failure)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Failed);
    }

    [Theory]
    [InlineData(WorkflowRunConclusion.TimedOut)]
    [InlineData(WorkflowRunConclusion.StartupFailure)]
    [InlineData(WorkflowRunConclusion.ActionRequired)]
    [InlineData(WorkflowRunConclusion.Stale)]
    public void AggregateState_RunThatTestedNothing_ReturnsFailed(WorkflowRunConclusion conclusion)
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Completed, conclusion)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Failed);
    }

    [Theory]
    [InlineData(WorkflowRunConclusion.Success)]
    [InlineData(WorkflowRunConclusion.Neutral)]
    [InlineData(WorkflowRunConclusion.Skipped)]
    public void AggregateState_RunThatDidNotFail_ReturnsPassed(WorkflowRunConclusion conclusion)
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Completed, conclusion)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Passed);
    }

    [Fact]
    public void AggregateState_CompletedRunWithNullConclusion_ReturnsFailed()
    {
        var runs = new[]
        {
            CreateWorkflowRun(1, "a", WorkflowRunStatus.Completed, null)
        };
        GitHubActionsPipelineProvider.AggregateState(runs).Should().Be(PipelineRunState.Failed);
    }

    // TODO: Missing test coverage — the `hasPending && hasFailed` combined state is not tested.
    // The production code's early-return ("surface failures immediately even if other runs are still
    // in progress") is only tested for the hasFailed && hasRunning combination. A test with one
    // Queued/Requested run alongside one Failed run would pin the priority semantics for that path.
    // See review finding: TestQualityReviewer WARNING GitHubActionsPipelineProviderTests.cs:195

    // --- Helpers ---

    private void SetupWorkflowRuns(IReadOnlyList<WorkflowRun> runs)
    {
        _mockRuns.Setup(r => r.List("owner", "repo", It.IsAny<WorkflowRunsRequest>()))
            .ReturnsAsync(new WorkflowRunsResponse(runs.Count, runs));
    }

    private void SetupJobs(long runId, IReadOnlyList<WorkflowJob> jobs)
    {
        _mockJobs.Setup(j => j.List("owner", "repo", runId))
            .ReturnsAsync(new WorkflowJobsResponse(jobs.Count, jobs));
    }

    private static WorkflowRun CreateWorkflowRun(long id, string headSha, WorkflowRunStatus status, WorkflowRunConclusion? conclusion)
    {
        return new WorkflowRun(
            id: id,
            name: "CI",
            nodeId: "node",
            checkSuiteId: 0,
            checkSuiteNodeId: "node",
            headBranch: "main",
            headSha: headSha,
            path: ".github/workflows/ci.yml",
            runNumber: 1,
            @event: "push",
            displayTitle: "CI",
            status: status,
            conclusion: conclusion,
            workflowId: 1,
            url: $"https://api.github.com/repos/owner/repo/actions/runs/{id}",
            htmlUrl: $"https://github.com/owner/repo/actions/runs/{id}",
            pullRequests: Array.Empty<PullRequest>(),
            createdAt: DateTimeOffset.UtcNow.AddMinutes(-5),
            updatedAt: DateTimeOffset.UtcNow,
            actor: null,
            runAttempt: 1,
            referencedWorkflows: null,
            runStartedAt: DateTimeOffset.UtcNow.AddMinutes(-5),
            triggeringActor: null,
            jobsUrl: "",
            logsUrl: "",
            checkSuiteUrl: "",
            artifactsUrl: "",
            cancelUrl: "",
            rerunUrl: "",
            previousAttemptUrl: null,
            workflowUrl: "",
            headCommit: null,
            repository: null,
            headRepository: null,
            headRepositoryId: 0);
    }

    private static WorkflowJob CreateJob(string name, WorkflowJobStatus status, WorkflowJobConclusion? conclusion, long id = 1)
    {
        return new WorkflowJob(
            id: id,
            runId: 1,
            runUrl: "",
            nodeId: "node",
            headSha: "abc",
            url: "",
            htmlUrl: $"https://github.com/owner/repo/actions/runs/1/job/1",
            status: status,
            conclusion: conclusion,
            createdAt: DateTimeOffset.UtcNow,
            startedAt: DateTimeOffset.UtcNow,
            completedAt: status == WorkflowJobStatus.Completed ? DateTimeOffset.UtcNow : null,
            name: name,
            steps: null,
            checkRunUrl: "",
            labels: new[] { "ubuntu-latest" },
            runnerId: 1,
            runnerName: "runner",
            runnerGroupId: 1,
            runnerGroupName: "default");
    }
}
