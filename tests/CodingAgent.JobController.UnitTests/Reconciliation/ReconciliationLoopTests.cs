using AwesomeAssertions;
using CodingAgent.JobController.Dispatch;
using CodingAgent.JobController.Reconciliation;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Web.TestUtilities;
using k8s.Models;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Time.Testing;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;

namespace CodingAgent.JobController.UnitTests.Reconciliation;

/// <summary>
/// Unit tests for ReconciliationLoop — the K8s Job watch and timeout enforcement logic.
/// Tests are written before implementation (TDD: Task 12b).
/// </summary>
/// <remarks>
/// Placed in the "Metrics" collection to serialize execution with
/// <see cref="ReconciliationLoopMetricTests"/> and <see cref="ReconciliationLoopErrorTests"/>.
/// Tests here call <c>ReconcileOnceAsync</c> with terminal K8s jobs; without serialization,
/// emissions on the shared static meters could bleed
/// into the snapshot-delta assertions in <see cref="ReconciliationLoopMetricTests"/> and
/// cause a spurious "delta of 2 instead of 1" failure.
/// </remarks>
[Collection("Metrics")]
public sealed class ReconciliationLoopTests : IDisposable
{
    private readonly Mock<IPipelineApiWorkItemClient> _workItemClient = new();
    private readonly Mock<IKubernetesJobClient> _k8sClient = new();
    private readonly DispatchServiceOptions _options;

    private static readonly Guid ItemId = Guid.NewGuid();

    // Class-level ActivityListener for span assertions (issue #2977).
    // Class-level (not per-method inline 'using var') avoids listener accumulation across tests.
    // [Collection("Metrics")] serialises this class against ReconciliationLoopMetricTests and
    // ReconciliationLoopErrorTests, preventing cross-class ActivitySource races.
    private readonly ActivityListener _activityListener;
    private readonly ConcurrentBag<Activity> _capturedActivities = [];

    public ReconciliationLoopTests()
    {
        _options = new DispatchServiceOptions
        {
            Namespace = "test-ns",
            ChatPodConnectTimeoutSeconds = 120
        };

        // Default: no active jobs
        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        // Default: no active work items
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        _activityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = a => _capturedActivities.Add(a)
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    public void Dispose() { _activityListener.Dispose(); GC.SuppressFinalize(this); }

    private ReconciliationLoop CreateLoop() =>
        new(_workItemClient.Object, _k8sClient.Object, _options);

    private static string JobNameFor(Guid id) => $"caa-agent-{id:N}"[..21];

    // ─── K8s Succeeded event ─────────────────────────────────────────────────

    [Fact]
    public async Task WhenJobSucceeds_ShouldCallPostStatusAsync_WithSucceeded()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, succeeded: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Succeeded job reconciliation must not proactively delete the job —
        // K8s TTL or CleanupOrphans handles that separately.
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── K8s Failed event ────────────────────────────────────────────────────

    [Fact]
    public async Task WhenJobFails_AfterAgentClaimed_ShouldPost_ExitCodeFailure()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        // WorkItem was claimed (Running) and every counted pod failed: the agent never recorded an
        // outcome, so the pods' exits are the failure.
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "ExitCodeFailure"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Failed job reconciliation must not proactively delete the job —
        // only timeout enforcement deletes jobs.
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Issue #2956: a K8s Job that failed before any agent claimed it (WorkItem still Dispatched)
    /// must be recorded as InfrastructureFailure, not AgentError.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_AndWorkItemNeverClaimed_ShouldPost_InfrastructureFailure()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        // WorkItem was never claimed: still Dispatched → infrastructure failure
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Dispatched);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "InfrastructureFailure"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// When GetStatusAsync fails, the failure is classified from the Job alone: a Job that is not
    /// past its deadline exhausted its pods, which is an ExitCodeFailure.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_AndGetStatusThrows_ClassifiesFromJob_ExitCodeFailure()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        // GetStatusAsync throws — classification continues from the Job alone
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network error"));

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "ExitCodeFailure"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A Job that Kubernetes failed for activeDeadlineSeconds (condition reason DeadlineExceeded)
    /// is a Timeout, not a pod failure.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_WithDeadlineExceeded_ShouldPost_Timeout()
    {
        var job = MakeJob(JobNameFor(ItemId), ItemId, failed: true);
        job.Status!.Conditions![0].Reason = "DeadlineExceeded";
        job.Status!.Conditions![0].Message = "Job was active longer than specified deadline";

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"
                && u.ErrorMessage == "Job was active longer than specified deadline"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A pod that never started leaves the work item Dispatched; even when the Job then fails on its
    /// deadline, no agent ran, so it stays an InfrastructureFailure.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_WithDeadlineExceeded_AndNeverClaimed_ShouldPost_InfrastructureFailure()
    {
        var job = MakeJob(JobNameFor(ItemId), ItemId, failed: true);
        job.Status!.Conditions![0].Reason = "DeadlineExceeded";

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Dispatched);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "InfrastructureFailure"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// The failure message names how the last counted pod ended, so an operator can tell an OOM
    /// from a crash without reading pod events. Older and successful containers are ignored.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_ErrorMessageNamesLastFailedPodTermination()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);
        job.Status!.Conditions![0].Reason = "BackoffLimitExceeded";
        job.Status!.Conditions![0].Message = "Job has reached the specified backoff limit";

        static V1Pod Pod(string name, int exitCode, string? reason, DateTime finishedAt) => new()
        {
            Metadata = new V1ObjectMeta { Name = name },
            Status = new V1PodStatus
            {
                ContainerStatuses =
                [
                    new V1ContainerStatus
                    {
                        Name = JobSpecBuilder.AgentContainerName,
                        State = new V1ContainerState
                        {
                            Terminated = new V1ContainerStateTerminated { ExitCode = exitCode, Reason = reason, FinishedAt = finishedAt }
                        }
                    }
                ]
            }
        };
        var now = DateTime.UtcNow;

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList
            {
                Items =
                [
                    Pod("pod-first", 1, "Error", now.AddMinutes(-20)),
                    Pod("pod-last", 137, "OOMKilled", now.AddMinutes(-1)),
                    Pod("pod-clean", 0, "Completed", now)
                ]
            });
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.FailureReason == "ExitCodeFailure"
                && u.ErrorMessage == "Job has reached the specified backoff limit Last pod pod-last: OOMKilled (exit code 137)."),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Listing the pods is best effort: when it fails, the Job's own condition message is used.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_AndPodListingThrows_ErrorMessageFromConditionOnly()
    {
        var job = MakeJob(JobNameFor(ItemId), ItemId, failed: true);
        job.Status!.Conditions![0].Message = "Job has reached the specified backoff limit";

        _k8sClient.Setup(c => c.ListPodsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("forbidden"));
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.FailureReason == "ExitCodeFailure"
                && u.ErrorMessage == "Job has reached the specified backoff limit"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── Failed pods while the Job retries (Issue #4498) ──────────────────────

    [Fact]
    public async Task ReconcileOnce_RetryingJobWithFailedPod_LogsItOnce()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, active: true);
        job.Status!.Failed = 1;

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList { Items = [MakeFailedAgentPod("pod-1", 137, "OOMKilled")] });

        var mockLogger = new Mock<Serilog.ILogger>();
        var loop = CreateLoopWithMockLogger(mockLogger);

        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        mockLogger.Verify(l => l.Warning(
            It.Is<string>(t => t.StartsWith("Agent pod {PodName}")),
            It.Is<object?[]>(args =>
                args.Length == 5
                && Equals(args[0], "pod-1")
                && Equals(args[3], "OOMKilled")
                && Equals(args[4], 137))), Times.Once);
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileOnce_SucceededJobAfterRetry_LogsOnlyTheFailedPod()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, succeeded: true);
        job.Status!.Failed = 1;

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList
            {
                Items =
                [
                    MakeFailedAgentPod("pod-1", 1, "Error"),
                    MakeFailedAgentPod("pod-2", 0, "Completed")
                ]
            });
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var mockLogger = new Mock<Serilog.ILogger>();
        var loop = CreateLoopWithMockLogger(mockLogger);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        mockLogger.Verify(l => l.Warning(
            It.Is<string>(t => t.StartsWith("Agent pod {PodName}")),
            It.Is<object?[]>(args =>
                args.Length == 5
                && Equals(args[0], "pod-1")
                && Equals(args[3], "Error")
                && Equals(args[4], 1))), Times.Once);
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileOnce_FailedJob_DoesNotRecordFailedPods()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList { Items = [MakeFailedAgentPod("pod-1", 137, "OOMKilled")] });
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        var mockLogger = new Mock<Serilog.ILogger>();
        var loop = CreateLoopWithMockLogger(mockLogger);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        mockLogger.Verify(l => l.Warning(
            It.Is<string>(t => t.StartsWith("Agent pod {PodName}")),
            It.IsAny<object?[]>()), Times.Never);
        _k8sClient.Verify(c => c.ListPodsAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileOnce_ActiveJobWithoutFailedPods_DoesNotListPods()
    {
        var job = MakeJob(JobNameFor(ItemId), ItemId, active: true);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _k8sClient.Verify(c => c.ListPodsAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileOnce_RetryingJob_PodListingThrows_LogsAndContinues()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, active: true);
        job.Status!.Failed = 1;

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("forbidden"));

        var mockLogger = new Mock<Serilog.ILogger>();
        var loop = CreateLoopWithMockLogger(mockLogger);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        mockLogger.Verify(
            l => l.Warning(
                It.IsAny<Exception>(),
                It.Is<string>(t => t.StartsWith("Failed to list the pods of K8s Job {JobName}; its failed pods")),
                It.IsAny<string>()),
            Times.Once);
    }

    // ─── Timeout enforcement ──────────────────────────────────────────────────

    [Fact]
    public async Task WhenTimeoutExceeded_ShouldCallPostStatusAsync_AndDeleteJob()
    {
        var jobName = JobNameFor(ItemId);
        // Use the global default (30 min = 1800s) as the per-item timeout.
        // The item has been running for 1801s, exceeding its timeout.
        const int itemTimeoutSeconds = 1800; // PipelineConstants.DefaultAgentTimeout
        var timedOutItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = jobName // stored at dispatch time — exercises the non-legacy fast path
        };

        // EnforceTimeoutsAsync queries with TimeoutCanaryMinAgeSeconds (60s) as the pre-filter
        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([timedOutItem]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        _k8sClient.Verify(c => c.DeleteJobAsync(jobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);

        // Verify GetActiveAsync was called with the canary threshold (60s) — closes the gap where
        // a wrong argument causes the mock to return empty and PostStatusAsync never fires, making
        // this test a false green that masks the root cause.
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenPerProjectTimeoutExceeded_ShouldEnforcePerItemTimeout()
    {
        var jobName = JobNameFor(ItemId);
        // Per-project AgentTimeout = 15 min (900s).
        // Item has been running for 901s — must be timed out.
        const int itemTimeoutSeconds = 900;
        var timedOutItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = jobName // stored at dispatch time — exercises the non-legacy fast path
        };

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([timedOutItem]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        _k8sClient.Verify(c => c.DeleteJobAsync(jobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task WhenPerProjectTimeoutNotYetExceeded_ShouldNotTimeout()
    {
        // Per-project AgentTimeout = 15 min (900s).
        // Item has been running for only 500s — must NOT be timed out.
        const int itemTimeoutSeconds = 900;
        var notYetTimedOutItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-500),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([notYetTimedOutItem]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(),
            It.IsAny<WorkItemStatusUpdate>(),
            It.IsAny<CancellationToken>()), Times.Never);

        // Verify GetActiveAsync was called with the canary threshold — confirms the query was issued
        // rather than being silently skipped (a wrong threshold would still return empty and
        // PostStatusAsync Times.Never would pass, masking the regression).
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n > 0),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A Running work item with <c>TimeoutSeconds = 0</c> must be silently skipped by
    /// <c>EnforceTimeoutsAsync</c> — it must never be force-failed, regardless of how long
    /// it has been running.
    /// <para>
    /// Rationale: the insert-path guard (issue #2745) ensures new rows always have a positive
    /// value. A zero value indicates a pre-migration or pre-guard row; the migration back-fills
    /// existing rows to 1800s. The defensive <c>continue</c> guard closes the rolling-deploy
    /// window: if the binary is updated before the migration runs, zero-valued rows must not be
    /// immediately force-failed.
    /// </para>
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenTimeoutSecondsIsZero_SkipsItem()
    {
        // Item has been running far longer than any default timeout — the guard must still skip it.
        var item = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-7200),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = 0, // zero sentinel — pre-migration or pre-guard row
            K8sJobName = JobNameFor(ItemId)
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Must not be force-failed — guard must skip the item entirely.
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

        // Confirm the query ran so the Times.Never assertions are not vacuously true.
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    /// <summary>
    /// A Running work item with a negative <c>TimeoutSeconds</c> must be silently skipped by
    /// <c>EnforceTimeoutsAsync</c> — same guard as the zero case.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenTimeoutSecondsIsNegative_SkipsItem()
    {
        var item = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-7200),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = -1, // negative — not a valid timeout value
            K8sJobName = JobNameFor(ItemId)
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);

        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    // ─── null DispatchedAt — timeout must not fire within grace window ────────

    /// <summary>
    /// A Running WorkItem with null DispatchedAt and CreatedAt within the grace window
    /// must not be timed out. The fix uses an explicit <c>continue</c> before any metric
    /// recording when the item is within the <c>NullDispatchedAtGraceWindowSeconds</c> window,
    /// so no status post or job deletion occurs.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenDispatchedAtIsNull_ItemIsNotTimedOut()
    {
        var nullDispatchedItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-60), // within default 3600s grace window
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([nullDispatchedItem]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Item must survive — no status post, no job deletion
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Confirm the query was actually issued (guards against vacuous Times.Never pass)
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// A null-DispatchedAt item within the grace window must remain un-timed-out across multiple
    /// reconciliation cycles. On every cycle the grace-window check fires and the item is skipped
    /// via <c>continue</c> before any metric recording.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenDispatchedAtIsNull_ItemRemainsUntimed_AcrossMultipleCycles()
    {
        var nullDispatchedItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-60), // within default 3600s grace window
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([nullDispatchedItem]);

        var loop = CreateLoop();

        // Three consecutive cycles — item must never be timed out
        await loop.EnforceTimeoutsAsync(CancellationToken.None);
        await loop.EnforceTimeoutsAsync(CancellationToken.None);
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // No timeout enforcement across all three cycles
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Confirm the loop ran all three cycles (guards against vacuous Times.Never pass)
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Exactly(3));
    }

    // ─── null DispatchedAt — grace window boundary tests ─────────────────────

    // TODO [WARNING]: EnforceTimeouts_NullDispatchedAt_CreatedAtWithinGraceWindow_DoesNotTimeout
    // is functionally identical to the pre-existing EnforceTimeouts_WhenDispatchedAtIsNull_ItemIsNotTimedOut
    // test above (both set CreatedAt = UtcNow.AddSeconds(-60), both assert PostStatusAsync/DeleteJobAsync
    // are Times.Never over a single cycle). The duplicate adds no coverage. Consider collapsing the two
    // into a single well-named test or removing the older one. (TestQualityReviewer review [WARNING])

    /// <summary>
    /// AC (within grace): null DispatchedAt + CreatedAt within the grace window → no timeout.
    /// The item is skipped without any status post or job deletion.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_NullDispatchedAt_CreatedAtWithinGraceWindow_DoesNotTimeout()
    {
        var item = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-60), // well within default 3600s grace
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Confirm the query ran (guards against vacuous Times.Never pass)
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC (beyond grace): null DispatchedAt + CreatedAt beyond the grace window → force-fail
    /// within one reconciliation cycle. PostStatusAsync is called with Status="Failed" and
    /// FailureReason="Timeout"; DeleteJobAsync is called with the stored K8s Job name.
    /// </summary>
    // TODO [WARNING]: graceWindowSeconds is a hardcoded magic constant (3600) that re-declares
    // the DispatchServiceOptions default. If the default changes, this test will silently stop
    // exercising the beyond-grace path (the item will fall inside the new grace window and no
    // force-fail will occur). Derive the anchor from _options.NullDispatchedAtGraceWindowSeconds
    // so the test is self-consistent with the loop under test. (TestQualityReviewer review [WARNING])
    //
    // TODO [WARNING]: This test does not assert that a Warning log is emitted on the escalation path,
    // which is required by acceptance criterion 3. If the Log.Warning call were removed or moved to
    // the wrong branch, this test would still pass. Use a Serilog test sink (e.g.
    // Serilog.Sinks.TestCorrelator) to assert the Warning message is emitted when the grace window
    // expires. (Correctness + TestQualityReviewer review [WARNING])
    [Fact]
    public async Task EnforceTimeouts_NullDispatchedAt_CreatedAtBeyondGraceWindow_ForceFails()
    {
        const int graceWindowSeconds = 3600; // matches DispatchServiceOptions default
        var item = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-(graceWindowSeconds + 1)), // 1s beyond grace
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = "caa-test-1234",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Must be force-failed
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u =>
                u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // K8s Job must be deleted
        _k8sClient.Verify(c => c.DeleteJobAsync(
            "caa-test-1234", _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── Short-circuit Dispatched sweep ──────────────────────────────────────

    [Fact]
    public async Task EnforceDispatchedTimeoutAsync_UsesTheFixedTimeout_NotTheChatConnectTimeout()
    {
        _options.ChatPodConnectTimeoutSeconds = 5;
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(ReconciliationLoop.DispatchedWithoutJobTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);
        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var mockLogger = new Mock<Serilog.ILogger>();
        var loop = CreateLoopWithMockLogger(mockLogger);

        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == ReconciliationLoop.DispatchedWithoutJobTimeoutSeconds),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 5),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u =>
                u.Status == "Failed"
                && u.ErrorMessage == $"No live K8s Job found {ReconciliationLoop.DispatchedWithoutJobTimeoutSeconds}s after dispatch"),
            It.IsAny<CancellationToken>()), Times.Once);
        mockLogger.Verify(l => l.Warning(
            It.Is<string>(t => t.StartsWith("WorkItem {Id} stuck in Dispatched")),
            It.IsAny<Guid>(),
            It.Is<int>(seconds => seconds == ReconciliationLoop.DispatchedWithoutJobTimeoutSeconds),
            It.IsAny<string>()), Times.Once);
    }

    [Fact]
    public async Task WhenDispatchedItemExceedsConnectTimeout_ShouldCallPostStatusAsync_Immediately()
    {
        // WorkItem in Dispatched state for > chatPodConnectTimeoutSeconds with no K8s Job
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // No K8s Job exists for this work item
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        // Verify GetActiveAsync was called with the correct timeout parameter.
        // Without this, a wrong parameter would cause the mock to return empty, PostStatusAsync
        // would never be called, and the test would silently pass as a false green.
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds),
            It.IsAny<string?>(),
            It.IsAny<CancellationToken>()), Times.Once);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// When <c>PostStatusAsync</c> throws (transient error) while failing an orphaned Dispatched
    /// item (no live K8s Job), the exception must be swallowed and reconciliation must continue.
    /// This covers the catch block at lines 363-366 of <c>EnforceDispatchedTimeoutAsync</c>.
    /// </summary>
    [Fact]
    public async Task WhenDispatchedItemExceedsConnectTimeout_AndPostStatusThrows_ExceptionIsSwallowed()
    {
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#99"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // No K8s Job for this item
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        // PostStatusAsync throws — the catch block must absorb it
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("transient network error"));

        var loop = CreateLoop();

        // Act — must not throw; the catch block swallows the exception
        var act = async () => await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);
        await act.Should().NotThrowAsync(
            "PostStatusAsync exception in the orphaned-Dispatched catch block must be swallowed");

        // PostStatusAsync was attempted exactly once (anti-vacuity)
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// When <c>ListJobsAsync</c> returns an empty list while resolving a K8s Job name via
    /// label selector (legacy WorkItem with null <c>K8sJobName</c>), <c>ResolveJobNameAsync</c>
    /// returns null and deletion is skipped. This exercises the label-based resolution path
    /// and covers lines 570-574 of <c>ResolveJobNameAsync</c>.
    /// </summary>
    [Fact]
    public async Task WhenTimeoutItem_AndK8sJobNameIsNull_AndLabelQueryReturnsEmpty_SkipsDeletion()
    {
        const int itemTimeoutSeconds = 1800;
        var jobName = JobNameFor(ItemId);
        // Simulate a legacy work item: K8sJobName is null — requires label-based resolution.
        var timeoutItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "kiro,dotnet",
            IssueIdentifier = "owner/repo#5",
            K8sJobName = null, // triggers label-based resolution in ResolveJobNameAsync
            TimeoutSeconds = itemTimeoutSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([timeoutItem]);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Label query returns empty (no job found) — covers the null-K8sJobName path
        _k8sClient.Setup(c => c.ListJobsAsync(
                _options.Namespace,
                $"caa/work-item-id={ItemId}",
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Deletion must be skipped — no job found via label query
        _k8sClient.Verify(c => c.DeleteJobAsync(
            jobName, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        // TODO (issue #3243): Add a positive anti-vacuity assertion here to confirm that PostStatusAsync
        // was actually called (timeout enforcement actually fired), e.g.:
        //   _workItemClient.Verify(c => c.PostStatusAsync(ItemId, It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"), ...), Times.Once);
        // Without it, if GetActiveAsync's matcher (It.Is<int>(n => n == 60)) silently misses (e.g. threshold
        // constant changes), Times.Never on DeleteJobAsync always passes vacuously — no item returned,
        // no deletion, but enforcement never ran either. (TestQualityReviewer WARNING)
    }

    /// <summary>
    /// When a failed K8s Job has no terminated failed pods (all pods completed cleanly or no
    /// pods at all), <c>EnrichErrorMessageWithPodInfoAsync</c> must return the original condition
    /// message unchanged. This covers line 725 where <c>lastFailedPod.Terminated is null</c>.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_AndNoPodHasNonZeroExitCode_ErrorMessageIsConditionMessage()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);
        job.Status!.Conditions![0].Message = "Job has reached the specified backoff limit";


        // Return a pod list where ALL pods exited with code 0 (no failed pod) —
        // EnrichErrorMessageWithPodInfoAsync finds no non-zero exit code → returns conditionMessage unchanged
        _k8sClient.Setup(c => c.ListPodsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList
            {
                Items =
                [
                    new V1Pod
                    {
                        Metadata = new V1ObjectMeta { Name = "pod-clean" },
                        Status = new V1PodStatus
                        {
                            ContainerStatuses =
                            [
                                new V1ContainerStatus
                                {
                                    Name = CodingAgent.Kubernetes.JobSpecBuilder.AgentContainerName,
                                    State = new V1ContainerState
                                    {
                                        Terminated = new V1ContainerStateTerminated { ExitCode = 0 }
                                    }
                                }
                            ]
                        }
                    }
                ]
            });

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Error message must be the condition message (no failed pod suffix appended)
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.ErrorMessage == "Job has reached the specified backoff limit"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── Failed pods without a readable agent termination (Issue #4253) ───────

    private const string PodShapeStatusNull = "StatusNull";
    private const string PodShapeContainerStatusesNull = "ContainerStatusesNull";
    private const string PodShapeNoAgentContainer = "NoAgentContainer";
    private const string PodShapeStateNull = "StateNull";
    private const string PodShapeNotTerminated = "NotTerminated";

    private static readonly string[] PodShapesWithoutAgentTermination =
    [
        PodShapeStatusNull, PodShapeContainerStatusesNull, PodShapeNoAgentContainer,
        PodShapeStateNull, PodShapeNotTerminated
    ];

    /// <summary>
    /// A pod from which no agent-container termination can be read, in one of the shapes the
    /// null-conditional chain in <c>AgentTermination</c> has to survive.
    /// </summary>
    private static V1Pod MakePodWithoutAgentTermination(string shape) => shape switch
    {
        PodShapeStatusNull => new V1Pod { Metadata = new V1ObjectMeta { Name = "pod-x" }, Status = null },
        PodShapeContainerStatusesNull => new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "pod-x" },
            Status = new V1PodStatus { ContainerStatuses = null }
        },
        // A different container that DID fail: if the name filter were dropped, this pod would be
        // reported as the failed agent pod.
        PodShapeNoAgentContainer => new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "pod-x" },
            Status = new V1PodStatus
            {
                ContainerStatuses =
                [
                    new V1ContainerStatus
                    {
                        Name = "sidecar",
                        State = new V1ContainerState
                        {
                            Terminated = new V1ContainerStateTerminated { ExitCode = 1, Reason = "Error", FinishedAt = DateTime.UtcNow }
                        }
                    }
                ]
            }
        },
        PodShapeStateNull => new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "pod-x" },
            Status = new V1PodStatus
            {
                ContainerStatuses = [new V1ContainerStatus { Name = JobSpecBuilder.AgentContainerName, State = null }]
            }
        },
        PodShapeNotTerminated => new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "pod-x" },
            Status = new V1PodStatus
            {
                ContainerStatuses =
                [
                    new V1ContainerStatus { Name = JobSpecBuilder.AgentContainerName, State = new V1ContainerState() }
                ]
            }
        },
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown pod shape")
    };

    private static V1Pod MakeFailedAgentPod(string name, int exitCode, string reason, DateTime? finishedAt = null) => new()
    {
        Metadata = new V1ObjectMeta { Name = name },
        Status = new V1PodStatus
        {
            ContainerStatuses =
            [
                new V1ContainerStatus
                {
                    Name = JobSpecBuilder.AgentContainerName,
                    State = new V1ContainerState
                    {
                        Terminated = new V1ContainerStateTerminated { ExitCode = exitCode, Reason = reason, FinishedAt = finishedAt ?? DateTime.UtcNow }
                    }
                }
            ]
        }
    };

    private ReconciliationLoop CreateLoopWithMockLogger(Mock<Serilog.ILogger> mockLogger)
    {
        // ForContext<T>() is called in the constructor — return the mock itself so every log call
        // lands on the one instance that is verified.
        mockLogger.Setup(l => l.ForContext<ReconciliationLoop>()).Returns(mockLogger.Object);
        return new ReconciliationLoop(_workItemClient.Object, _k8sClient.Object, _options, logger: mockLogger.Object);
    }

    /// <summary>
    /// Issue #4253: a failed Job whose only pod has no readable agent termination (no Status, no
    /// container statuses, no container named after the agent, or an agent container that has no
    /// state / is not terminated) yields no "Last pod" detail and no pod log read, and — crucially —
    /// without logging the "Failed to list the pods" warning, which is what a swallowed
    /// NullReferenceException inside the pod scan would produce.
    /// </summary>
    [Theory]
    [InlineData(PodShapeStatusNull)]
    [InlineData(PodShapeContainerStatusesNull)]
    [InlineData(PodShapeNoAgentContainer)]
    [InlineData(PodShapeStateNull)]
    [InlineData(PodShapeNotTerminated)]
    public async Task WhenJobFails_AndAgentContainerTerminationIsMissing_PostsConditionMessageOnly(string podShape)
    {
        const string conditionMessage = "Job has reached the specified backoff limit";
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);
        job.Status!.Conditions![0].Message = conditionMessage;

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList { Items = [MakePodWithoutAgentTermination(podShape)] });
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        // Running (not Dispatched): a Dispatched item is classified before the pods are ever read
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        var mockLogger = new Mock<Serilog.ILogger>();
        var loop = CreateLoopWithMockLogger(mockLogger);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"
                && u.FailureReason == "ExitCodeFailure"
                && u.ErrorMessage == conditionMessage
                && u.PodLogTail == null),
            It.IsAny<CancellationToken>()), Times.Once);
        _k8sClient.Verify(c => c.ReadPodLogTailAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        mockLogger.Verify(
            l => l.Warning(It.IsAny<Exception>(), It.Is<string>(s => s.Contains("Failed to list the pods")), It.IsAny<string>()),
            Times.Never,
            "a pod without an agent termination must be skipped, not fail the pod scan");
    }

    /// <summary>
    /// Paired positive control for the test above: when listing the pods does throw, the
    /// "Failed to list the pods" warning IS logged. Proves the Times.Never matcher above binds to
    /// the overload the production code actually calls.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_AndPodListingThrows_LogsFailedToListPodsWarning()
    {
        var job = MakeJob(JobNameFor(ItemId), ItemId, failed: true);

        _k8sClient.Setup(c => c.ListPodsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("forbidden"));
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        var mockLogger = new Mock<Serilog.ILogger>();
        var loop = CreateLoopWithMockLogger(mockLogger);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        mockLogger.Verify(
            l => l.Warning(It.IsAny<Exception>(), It.Is<string>(s => s.Contains("Failed to list the pods")), It.IsAny<string>()),
            Times.Once);
    }

    /// <summary>
    /// Issue #4253: pods without a readable agent termination are skipped while a healthy failed pod
    /// in the same list is still found. Were any of the malformed pods to throw inside the scan, the
    /// whole result would collapse to "no pod detail" and the pod log would not be read.
    /// </summary>
    [Fact]
    public async Task WhenJobFails_AndSomePodsLackAgentTermination_ErrorMessageNamesTheHealthyFailedPod()
    {
        const string conditionMessage = "Job has reached the specified backoff limit";
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);
        job.Status!.Conditions![0].Message = conditionMessage;

        var pods = PodShapesWithoutAgentTermination.Select(MakePodWithoutAgentTermination).ToList();
        // The sidecar pod finished (failed) at "now"; the healthy agent pod finished an hour before it.
        // MaxBy(FinishedAt) therefore only picks pod-good if the sidecar's failure is ignored — i.e. if
        // the container-name filter holds — and the outcome does not depend on two UtcNow reads.
        pods.Add(MakeFailedAgentPod("pod-good", 137, "OOMKilled", finishedAt: DateTime.UtcNow.AddHours(-1)));

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList { Items = pods });
        _k8sClient.Setup(c => c.ReadPodLogTailAsync("pod-good", "test-ns", JobSpecBuilder.AgentContainerName, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync("boom\n");
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.FailureReason == "ExitCodeFailure"
                && u.ErrorMessage == $"{conditionMessage} Last pod pod-good: OOMKilled (exit code 137)."
                && u.PodLogTail != null && u.PodLogTail.Count == 1 && u.PodLogTail[0] == "boom"),
            It.IsAny<CancellationToken>()), Times.Once);
        _k8sClient.Verify(c => c.ReadPodLogTailAsync(
            It.Is<string>(n => n != "pod-good"), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Issue #4253 (direct call): <c>AgentTermination</c> returns null — and does not throw — for
    /// every pod shape that carries no termination of the agent container.
    /// </summary>
    [Theory]
    [InlineData(PodShapeStatusNull)]
    [InlineData(PodShapeContainerStatusesNull)]
    [InlineData(PodShapeNoAgentContainer)]
    [InlineData(PodShapeStateNull)]
    [InlineData(PodShapeNotTerminated)]
    public void AgentTermination_WhenAgentContainerTerminationIsMissing_ReturnsNull_DirectCall(string podShape)
    {
        var method = GetPrivateMethod("AgentTermination", BindingFlags.Static);

        var result = method.Invoke(null, [MakePodWithoutAgentTermination(podShape)]);

        result.Should().BeNull();
    }

    [Fact]
    public void AgentTermination_WhenAgentContainerTerminated_ReturnsItsTermination_DirectCall()
    {
        // Positive control for the reflection plumbing above
        var method = GetPrivateMethod("AgentTermination", BindingFlags.Static);

        var result = method.Invoke(null, [MakeFailedAgentPod("pod-good", 137, "OOMKilled")]);

        var terminated = result.Should().BeOfType<V1ContainerStateTerminated>().Subject;
        terminated.ExitCode.Should().Be(137);
        terminated.Reason.Should().Be("OOMKilled");
    }

    // ─── Orphan cleanup ───────────────────────────────────────────────────────

    [Fact]
    public async Task WhenOrphanJobFound_ShouldDeleteJob_NoStatusPost()
    {
        // K8s Job exists but no work item ID matches any active item.
        // Give it an old CreationTimestamp so the retention window doesn't protect it.
        var orphanJob = MakeJob("caa-agent-orphan000000", workItemId: null, active: true,
            createdAt: DateTime.UtcNow.AddSeconds(-700)); // older than 600s retention window

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [orphanJob] });

        // GetActiveAsync returns nothing — no active work items
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [orphanJob] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(
            "caa-agent-orphan000000", _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Stale terminal work item ─────────────────────────────────────────────

    [Fact]
    public async Task WhenStaleTerminalWorkItem_ShouldDeleteJob_NoStatusPost()
    {
        var jobName = JobNameFor(ItemId);
        // Succeeded job that is old — stale retention. Give it an old startTime so the
        // retention window doesn't protect it from orphan cleanup.
        var staleJob = MakeJob(jobName, ItemId, succeeded: true,
            startTime: DateTime.UtcNow.AddSeconds(-700)); // older than 600s retention window

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [staleJob] });

        // No active work item matching the ID (it's in terminal state, not returned by GetActiveAsync)
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        // Reconcile detects no active work item for a terminal job — should just delete it
        await loop.CleanupOrphansAsync(new V1JobList { Items = [staleJob] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(jobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Terminal deduplication guard ─────────────────────────────────────────

    /// <summary>
    /// AC: two consecutive ReconcileOnceAsync calls with the same completed K8s Job result
    /// in exactly one PostStatusAsync call (the deduplication cache suppresses the second).
    /// </summary>
    [Fact]
    public async Task TwoConsecutiveReconcileCycles_SameCompletedJob_PostStatusCalledOnce()
    {
        // Arrange: same succeeded job is returned on both cycles (simulates 30s poll with job
        // still in the 600s K8s retention window)
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, succeeded: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();

        // Act: two consecutive reconciliation cycles — both receive the same job list directly.
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Assert: PostStatusAsync called exactly once across both cycles.
        // ReconcileOnceAsync now receives the V1JobList as a parameter (Issue #4020), so the job
        // is visible on both cycles by construction. Times.Once confirms the in-process
        // _reconciledTerminalIds cache suppresses the duplicate on the second cycle.
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC: same deduplication behaviour for Failed jobs — two cycles, one PostStatusAsync call.
    /// </summary>
    [Fact]
    public async Task TwoConsecutiveReconcileCycles_SameFailedJob_PostStatusCalledOnce()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();

        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Both calls receive the same job list directly (Issue #4020). Times.Once confirms the
        // in-process _reconciledTerminalIds cache suppresses the duplicate on the second cycle.
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "ExitCodeFailure"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC: on leadership re-acquisition (OnLeadershipAcquired clears the cache), PostStatusAsync
    /// is called once more for the same completed job still present in the K8s retention window.
    /// </summary>
    [Fact]
    public async Task OnLeadershipAcquired_ClearsCacheAllowsRepost()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, succeeded: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();

        // First leadership term — item reconciled once
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        _workItemClient.Verify(c => c.PostStatusAsync(ItemId, It.IsAny<WorkItemStatusUpdate>(),
            It.IsAny<CancellationToken>()), Times.Once);

        // A second cycle in the same term must not re-post
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        _workItemClient.Verify(c => c.PostStatusAsync(ItemId, It.IsAny<WorkItemStatusUpdate>(),
            It.IsAny<CancellationToken>()), Times.Once);

        // Simulate leadership re-acquisition — cache cleared
        loop.OnLeadershipAcquired();

        // New leadership term — same job still present, must post once more
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // ─── PVC release removed — reconciliation no longer manages PVC state ─────

    /// <summary>
    /// Reconciliation must NOT release any PVC — that responsibility was removed when
    /// PvcPool was deleted (issue #2200). This test verifies that job completion still
    /// posts the terminal status and does not throw due to the absent pool.
    /// </summary>
    [Fact]
    public async Task WhenJobSucceeds_ShouldPostStatus_NoPvcReleaseNeeded()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, succeeded: true, pvcName: "kiro-pvc-0");

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Status must still be posted
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Once);

        // No job deletion — reconciliation of a succeeded job must not proactively delete it.
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Helpers ─────────────────────────────────────────────────────────────

    private static V1Job MakeJob(
        string name,
        Guid? workItemId,
        bool succeeded = false,
        bool failed = false,
        bool active = false,
        string? pvcName = null,
        DateTime? createdAt = null,
        DateTime? startTime = null,
        DateTime? completionTime = null)
    {
        var labels = new Dictionary<string, string>
        {
            ["app.kubernetes.io/managed-by"] = "caa-orchestrator"
        };
        if (workItemId.HasValue)
            labels["caa/work-item-id"] = workItemId.Value.ToString();

        V1JobStatus status;
        if (succeeded)
            // TODO: Replace raw "Complete"/"True" literals with KubernetesJobConditions.JobPhaseComplete / KubernetesJobConditions.ConditionTrue
            // so a wrong constant value would be caught by tests using this helper.
            status = new V1JobStatus { Succeeded = 1, Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }], CompletionTime = completionTime, StartTime = startTime };
        else if (failed)
            // TODO: Replace raw "Failed"/"True" literals with KubernetesJobConditions.JobPhaseFailed / KubernetesJobConditions.ConditionTrue
            // so a wrong constant value would be caught by tests using this helper.
            status = new V1JobStatus { Failed = 1, Conditions = [new V1JobCondition { Type = "Failed", Status = "True" }], CompletionTime = completionTime, StartTime = startTime };
        else
            status = new V1JobStatus { Active = active ? 1 : 0, StartTime = startTime, CompletionTime = completionTime };

        var volumes = new List<V1Volume>();
        if (pvcName is not null)
        {
            volumes.Add(new V1Volume
            {
                Name = "kiro-cli-data",
                PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = pvcName }
            });
        }

        return new V1Job
        {
            Metadata = new V1ObjectMeta { Name = name, Labels = labels, CreationTimestamp = createdAt },
            Spec = new V1JobSpec
            {
                Template = new V1PodTemplateSpec
                {
                    Spec = new V1PodSpec { Volumes = volumes }
                }
            },
            Status = status
        };
    }

    // ─── Chat job protection ──────────────────────────────────────────────────

    [Fact]
    public async Task CleanupOrphans_WhenJobIsChatJob_ShouldNotDelete()
    {
        // Chat jobs have caa/chat-session-id but NO caa/work-item-id.
        // CleanupOrphansAsync must not delete them — they are managed by ChatJobDispatcher.
        var chatJob = MakeChatJob("caa-chat-6469b528", sessionId: Guid.NewGuid());

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [chatJob] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [chatJob] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CleanupOrphans_WhenMixedChatAndOrphanJobs_ShouldOnlyDeleteOrphan()
    {
        // One chat job (must survive) + one orphaned impl job (must be deleted).
        // Give the orphan an old CreationTimestamp so the retention window doesn't protect it.
        var chatJob = MakeChatJob("caa-chat-aabbccdd", sessionId: Guid.NewGuid());
        var orphanJob = MakeJob("caa-agent-orphan000000", workItemId: null, active: true,
            createdAt: DateTime.UtcNow.AddSeconds(-700)); // older than 600s retention window

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [chatJob, orphanJob] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [chatJob, orphanJob] }, CancellationToken.None);

        // Only the orphan impl job should be deleted
        _k8sClient.Verify(c => c.DeleteJobAsync(
            "caa-agent-orphan000000", _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            "caa-chat-aabbccdd", It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CleanupOrphans_WhenJobHasChatSelectorButNoChatSessionId_IsDeleted()
    {
        // The orphan guard is keyed on caa/chat-session-id alone. A Job carrying the chat-selector
        // label but not the session id is still an orphan candidate, not a protected chat Job.
        var job = MakeJob("caa-chat-nosession00", workItemId: null, active: true,
            createdAt: DateTime.UtcNow.AddSeconds(-700)); // older than the 600s retention window
        job.Metadata.Labels[AgentJobSnapshot.ChatSelectorLabel] = "dotnet10_opencode";

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [job] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        await CreateLoop().CleanupOrphansAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(
            "caa-chat-nosession00", _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    private static V1Job MakeChatJob(string name, Guid sessionId)
    {
        var labels = new Dictionary<string, string>
        {
            ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
            ["app.kubernetes.io/component"] = "agent-job",
            // The same label names ChatJobDispatcher writes: JobSpecBuilder adds the dot-encoded
            // agent-selector, then the dispatcher adds the underscore-encoded chat labels.
            [AgentJobSnapshot.AgentSelectorLabel] = "dotnet10.opencode",
            [AgentJobSnapshot.ChatSessionIdLabel] = sessionId.ToString(),
            [AgentJobSnapshot.ChatSelectorLabel] = "dotnet10_opencode"
            // intentionally NO caa/work-item-id — this is what distinguishes chat jobs
        };

        return new V1Job
        {
            Metadata = new V1ObjectMeta { Name = name, Labels = labels },
            Spec = new V1JobSpec
            {
                Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } }
            },
            Status = new V1JobStatus { Active = 1 }
        };
    }

    // ─── Orphan retention window: CreationTimestamp anchor (Issue #2950) ──────

    /// <summary>
    /// AC (#2950 regression test): a brand-new Job with no StartTime/CompletionTime and
    /// a CreationTimestamp within 600s must NOT be deleted, even when its WorkItem is not
    /// in the active set (Pending → Dispatched commit has not yet completed).
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_FreshJob_NoStartTime_WorkItemNotActive_IsNotDeleted()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-{id:N}"[..12];
        // Job created 5s ago — well within the 600s retention window. No StartTime yet.
        var freshJob = MakeJob(jobName, id, active: true,
            createdAt: DateTime.UtcNow.AddSeconds(-5));

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [freshJob] });

        // WorkItem is not in the active set yet (Pending → Dispatched commit still in flight)
        // TODO: tighten the first argument to It.Is<int>(n => n == 0) to pin the specific
        // GetActiveAsync(0, ...) calling convention used by CleanupOrphansAsync; using
        // It.IsAny<int>() would vacuously match if the cutoff argument ever changed.
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [freshJob] }, CancellationToken.None);

        // Must NOT be deleted — the CreationTimestamp protects it within the 600s window
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// AC: a Job with no StartTime/CompletionTime and a CreationTimestamp older than 600s
    /// must still be deleted (genuinely orphaned and never started).
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_NoStartTime_CreationTimestampOlderThan600s_IsDeleted()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-{id:N}"[..12];
        // Job created 700s ago with no StartTime — genuinely stuck/orphaned
        var stuckJob = MakeJob(jobName, id, active: false,
            createdAt: DateTime.UtcNow.AddSeconds(-700));

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [stuckJob] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [stuckJob] }, CancellationToken.None);

        // Must be deleted — older than the retention window and has no timestamps
        _k8sClient.Verify(c => c.DeleteJobAsync(
            jobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC: a Job with no timestamps at all (no CreationTimestamp, no StartTime, no CompletionTime)
    /// must be deleted immediately — no anchor available.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_NoTimestampsAtAll_IsDeleted()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-{id:N}"[..12];
        // Job with no timestamps at all (hand-built object)
        var noTimestampJob = MakeJob(jobName, id, active: false);
        // Ensure no CreationTimestamp is set (null by default in MakeJob)
        // TODO: the explicit null assignment below is redundant because MakeJob already defaults
        // createdAt to null; it can be removed once the intent is clear from the constructor call alone.
        noTimestampJob.Metadata!.CreationTimestamp = null;

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [noTimestampJob] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [noTimestampJob] }, CancellationToken.None);

        // Must be deleted — no anchor available
        _k8sClient.Verify(c => c.DeleteJobAsync(
            jobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC: a Job with a CompletionTime within 600s is protected (existing behaviour unchanged).
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_CompletionTimeWithin600s_IsNotDeleted()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-{id:N}"[..12];
        var recentlyCompletedJob = MakeJob(jobName, id, succeeded: true,
            completionTime: DateTime.UtcNow.AddSeconds(-100)); // only 100s ago
        // TODO: a real succeeded K8s Job always has a StartTime; pass a consistent startTime here
        // (e.g. DateTime.UtcNow.AddSeconds(-200)) so the test builds a valid job shape and does not
        // silently over-test the fallback evaluation order if it ever changes.

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [recentlyCompletedJob] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [recentlyCompletedJob] }, CancellationToken.None);

        // CompletionTime is recent — must not be deleted yet
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// AC: a Job with a CompletionTime older than 600s is deleted (existing behaviour unchanged).
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_CompletionTimeOlderThan600s_IsDeleted()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-{id:N}"[..12];
        var oldCompletedJob = MakeJob(jobName, id, succeeded: true,
            completionTime: DateTime.UtcNow.AddSeconds(-700)); // 700s ago, past the window
        // TODO: a real succeeded K8s Job always has a StartTime; pass a consistent startTime here
        // (e.g. DateTime.UtcNow.AddSeconds(-800)) so the test builds a valid job shape and does not
        // silently over-test the fallback evaluation order if it ever changes.

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [oldCompletedJob] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [oldCompletedJob] }, CancellationToken.None);

        // CompletionTime is old enough — must be deleted
        _k8sClient.Verify(c => c.DeleteJobAsync(
            jobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── Orphan cleanup: the pod of a finished run exits by itself ────────────

    private readonly FakeTimeProvider _time = new(DateTimeOffset.UtcNow);

    private ReconciliationLoop CreateLoopWithClock() =>
        new(_workItemClient.Object, _k8sClient.Object, _options, timeProvider: _time);

    /// <summary>A Job that started 3 hours ago and whose pod still runs. Its work item is not active by default.</summary>
    private static V1Job MakeJobWithRunningPod(Guid id) =>
        MakeJob($"caa-{id:N}"[..12], id, active: true, startTime: DateTime.UtcNow.AddHours(-3));

    private static Task SweepAsync(ReconciliationLoop loop, V1Job job) =>
        loop.CleanupOrphansAsync(new V1JobList { Items = [job] }, CancellationToken.None);

    private void VerifyJobDeletes(Times times) =>
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), _options.Namespace, It.IsAny<CancellationToken>()), times);

    /// <summary>
    /// The agent reports the end of its run before its pod exits. Deleting the Job in between frees the run's slot while
    /// the pod still occupies its node, so the next agent is placed next to another one.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_PodOfAFinishedRunIsStillExiting_JobIsKept()
    {
        var loop = CreateLoopWithClock();
        var job = MakeJobWithRunningPod(Guid.NewGuid());

        await SweepAsync(loop, job);
        _time.Advance(ReconciliationLoop.PodExitGrace - TimeSpan.FromSeconds(1));
        await SweepAsync(loop, job);

        VerifyJobDeletes(Times.Never());
    }

    /// <summary>
    /// A pod that does not exit must not hold its slot and its RWO credential PVC for good: both count as taken while
    /// the Job exists.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_PodStillRunsAfterTheExitGrace_JobIsDeleted()
    {
        var loop = CreateLoopWithClock();
        var job = MakeJobWithRunningPod(Guid.NewGuid());

        await SweepAsync(loop, job);
        _time.Advance(ReconciliationLoop.PodExitGrace);
        await SweepAsync(loop, job);

        VerifyJobDeletes(Times.Once());
    }

    [Fact]
    public async Task CleanupOrphans_PodExitsWithinTheGrace_FinishedJobIsKeptForItsLogs()
    {
        var loop = CreateLoopWithClock();
        var id = Guid.NewGuid();
        var running = MakeJobWithRunningPod(id);

        await SweepAsync(loop, running);
        _time.Advance(ReconciliationLoop.PodExitGrace);
        await SweepAsync(loop, MakeJob(running.Metadata.Name, id, succeeded: true,
            startTime: running.Status.StartTime, completionTime: DateTime.UtcNow));

        VerifyJobDeletes(Times.Never());
    }

    [Fact]
    public async Task CleanupOrphans_DeleteFailsAfterTheExitGrace_IsRetriedAtTheNextSweep()
    {
        _k8sClient.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Kubernetes API unavailable"));
        var loop = CreateLoopWithClock();
        var job = MakeJobWithRunningPod(Guid.NewGuid());

        await SweepAsync(loop, job);
        _time.Advance(ReconciliationLoop.PodExitGrace);
        await SweepAsync(loop, job);
        await SweepAsync(loop, job);

        VerifyJobDeletes(Times.Exactly(2));
    }

    /// <summary>
    /// A failed work item can become Running again when its Job starts a replacement pod. The time before that must not
    /// count when the item ends the second time.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_WorkItemWasActiveAgainInBetween_ExitGraceStartsAnew()
    {
        var loop = CreateLoopWithClock();
        var id = Guid.NewGuid();
        var job = MakeJobWithRunningPod(id);
        var active = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = _time.GetUtcNow(),
            AgentSelector = "dotnet",
            IssueIdentifier = "owner/repo#1"
        };
        _workItemClient.SetupSequence(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([])
            .ReturnsAsync([active])
            .ReturnsAsync([]);

        await SweepAsync(loop, job);
        _time.Advance(ReconciliationLoop.PodExitGrace);
        await SweepAsync(loop, job);
        await SweepAsync(loop, job);

        VerifyJobDeletes(Times.Never());
    }

    [Fact]
    public async Task CleanupOrphans_LeadershipAcquiredInBetween_ExitGraceStartsAnew()
    {
        var loop = CreateLoopWithClock();
        var job = MakeJobWithRunningPod(Guid.NewGuid());

        await SweepAsync(loop, job);
        _time.Advance(ReconciliationLoop.PodExitGrace);
        loop.OnLeadershipAcquired();
        await SweepAsync(loop, job);

        VerifyJobDeletes(Times.Never());
    }

    /// <summary>
    /// AC: a fresh model-fetch Job (no caa/work-item-id label) with a recent CreationTimestamp
    /// is NOT deleted (protected by the CreationTimestamp retention window, not by chat-job guard).
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_FreshModelFetchJob_NoWorkItemId_IsNotDeleted()
    {
        // Model-fetch jobs carry managed-by=caa-orchestrator but no caa/work-item-id.
        // They are not chat jobs either (no caa/chat-session-id).
        // A fresh one must be protected by the CreationTimestamp retention window.
        var modelFetchJob = MakeJob("caa-model-fetch-abc", workItemId: null, active: true,
            createdAt: DateTime.UtcNow.AddSeconds(-5)); // fresh

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [modelFetchJob] });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [modelFetchJob] }, CancellationToken.None);

        // Fresh model-fetch job — must not be deleted
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// AC: two consecutive sweeps — a fresh Job is protected on the first sweep (active set empty),
    /// and still not deleted on the second sweep after the WorkItem appears as Dispatched.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_TwoCycles_FreshJobProtectedThenDispatchedActive_IsNeverDeleted()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-{id:N}"[..12];
        // Job created 5s ago — within the 600s window
        var freshJob = MakeJob(jobName, id, active: true,
            createdAt: DateTime.UtcNow.AddSeconds(-5));

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [freshJob] });

        // Cycle 1: active set is empty (WorkItem still Pending)
        _workItemClient.SetupSequence(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([])   // first sweep — Pending, not yet active
            .ReturnsAsync(      // second sweep — WorkItem now Dispatched
            [
                new ActiveWorkItemDto
                {
                    Id = id,
                    Status = WorkItemStatus.Dispatched,
                    DispatchedAt = DateTimeOffset.UtcNow,
                    AgentSelector = "dotnet",
                    IssueIdentifier = "owner/repo#1"
                }
            ]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [freshJob] }, CancellationToken.None); // sweep 1 — protected by CreationTimestamp
        await loop.CleanupOrphansAsync(new V1JobList { Items = [freshJob] }, CancellationToken.None); // sweep 2 — protected by active set
        // TODO: the second sweep is also protected by the 600s CreationTimestamp window (job is only
        // ~5s old), so this test does not isolate the active-set protection path. To truly exercise
        // sweep-2-via-active-set, a variant is needed where the job's CreationTimestamp is old enough
        // to lose retention protection but the WorkItem is returned as Dispatched in the active set.

        // Job must never be deleted across either sweep
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Orphan retention window: timestamp fallback chain (Issue #4253) ──────

    private static DateTime? SecondsAgo(int? seconds) =>
        seconds is null ? null : DateTime.UtcNow.AddSeconds(-seconds.Value);

    /// <summary>
    /// Issue #4253: the retention anchor is <c>Status.CompletionTime ?? Status.StartTime ??
    /// Metadata.CreationTimestamp</c>; a job with no anchor at all, or one whose anchor is older than
    /// the 600s window, is deleted, and one whose anchor is younger is kept. Rows use "seconds ago"
    /// because <c>InlineData</c> cannot hold clock-relative values; 5/100 are inside the window and
    /// 700 is outside (never exactly 600, which would race the production clock read).
    /// </summary>
    [Theory]
    // No anchor at all → nothing to protect the job → deleted immediately
    [InlineData(false, null, null, null, true)]
    // CompletionTime anchor
    [InlineData(false, 700, null, null, true)]
    [InlineData(false, 100, null, null, false)]
    // StartTime fallback (no CompletionTime)
    [InlineData(false, null, 700, null, true)]
    [InlineData(false, null, 5, null, false)]
    // CreationTimestamp fallback (no CompletionTime, no StartTime)
    [InlineData(false, null, null, 700, true)]
    [InlineData(false, null, null, 5, false)]
    // Precedence: CompletionTime beats StartTime beats CreationTimestamp
    [InlineData(false, 700, 5, 5, true)]
    [InlineData(false, 5, 700, 700, false)]
    [InlineData(false, null, 700, 5, true)]
    [InlineData(false, null, 5, 700, false)]
    // Status missing entirely (e.g. a hand-built object): only the CreationTimestamp can anchor
    [InlineData(true, null, null, null, true)]
    [InlineData(true, null, null, 5, false)]
    [InlineData(true, null, null, 700, true)]
    public async Task CleanupOrphans_OrphanRetentionWindow_UsesCompletionThenStartThenCreationTimestamp(
        bool statusIsNull,
        int? completionSecondsAgo,
        int? startSecondsAgo,
        int? createdSecondsAgo,
        bool expectDeleted)
    {
        // job.Status = null below discards the Status timestamps, so such a row must not carry any
        Assert.True(!statusIsNull || (completionSecondsAgo is null && startSecondsAgo is null),
            "A row with a null Status cannot specify Status.CompletionTime or Status.StartTime");

        var id = Guid.NewGuid();
        var jobName = $"caa-{id:N}"[..12];
        var job = MakeJob(jobName, id, active: false,
            createdAt: SecondsAgo(createdSecondsAgo),
            startTime: SecondsAgo(startSecondsAgo),
            completionTime: SecondsAgo(completionSecondsAgo));
        if (statusIsNull)
            job.Status = null;

        // The constructor's default GetActiveAsync → [] makes the job an orphan; only the
        // retention window decides whether it is deleted.
        await CreateLoop().CleanupOrphansAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(
            jobName, _options.Namespace, It.IsAny<CancellationToken>()),
            expectDeleted ? Times.Once() : Times.Never());
    }

    // ─── Orphan sweep: jobs with missing metadata, labels or name (Issue #4253) ──

    private const string OrphanJobShapeLabelsNull = "LabelsNull";
    private const string OrphanJobShapeMetadataNull = "MetadataNull";
    private const string OrphanJobShapeNameNull = "NameNull";
    private const string OrphanJobShapeNameEmpty = "NameEmpty";

    private static V1Job MakeOrphanJobWithMissingData(string shape)
    {
        var tooOld = DateTime.UtcNow.AddSeconds(-700); // outside the 600s retention window
        return shape switch
        {
            OrphanJobShapeLabelsNull => new V1Job
            {
                Metadata = new V1ObjectMeta { Name = "caa-orphan-no-labels", Labels = null, CreationTimestamp = tooOld },
                Status = new V1JobStatus()
            },
            OrphanJobShapeMetadataNull => new V1Job { Metadata = null, Status = new V1JobStatus() },
            OrphanJobShapeNameNull => new V1Job
            {
                Metadata = new V1ObjectMeta { Name = null, Labels = null, CreationTimestamp = tooOld },
                Status = new V1JobStatus()
            },
            OrphanJobShapeNameEmpty => new V1Job
            {
                Metadata = new V1ObjectMeta { Name = "", Labels = null, CreationTimestamp = tooOld },
                Status = new V1JobStatus()
            },
            _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown orphan job shape")
        };
    }

    /// <summary>
    /// Issue #4253: the chat-job guard is only a skip when the job really carries
    /// <c>caa/chat-session-id</c>. A job without labels is not a chat job and is cleaned up like any
    /// other orphan once past the retention window. A job without metadata, or without a name,
    /// cannot be deleted by name at all and must be skipped without throwing.
    /// </summary>
    [Theory]
    [InlineData(OrphanJobShapeLabelsNull, true)]
    [InlineData(OrphanJobShapeMetadataNull, false)]
    [InlineData(OrphanJobShapeNameNull, false)]
    [InlineData(OrphanJobShapeNameEmpty, false)]
    public async Task CleanupOrphans_JobWithMissingMetadataLabelsOrName_IsDeletedOnlyWhenItHasAName(
        string jobShape, bool expectDeleted)
    {
        var job = MakeOrphanJobWithMissingData(jobShape);

        await CreateLoop().CleanupOrphansAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        if (expectDeleted)
        {
            _k8sClient.Verify(c => c.DeleteJobAsync(
                "caa-orphan-no-labels", _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);
        }
        else
        {
            _k8sClient.Verify(c => c.DeleteJobAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }
    }

    // ─── Direct calls to private members (Issue #4253) ────────────────────────
    //
    // The tests below call private members through reflection (precedent: ReconciliationServiceTests).
    // They exist because the issue asks for the private methods' return values to be asserted and
    // because IsWithinOrphanRetentionWindow's `job.Metadata == null` branch is unreachable through
    // CleanupOrphansAsync (its caller skips jobs without a name first). The behavioural tests above
    // and below remain the contract; these only add the direct assertions.

    private static MethodInfo GetPrivateMethod(string name, BindingFlags instanceOrStatic)
    {
        var method = typeof(ReconciliationLoop).GetMethod(name, BindingFlags.NonPublic | instanceOrStatic);
        method.Should().NotBeNull($"ReconciliationLoop.{name} was renamed or removed; update this direct-call test");
        return method!;
    }

    [Theory]
    [InlineData(false)] // Status present but every timestamp is null
    [InlineData(true)]  // Status missing as well
    public void IsWithinOrphanRetentionWindow_WhenMetadataIsNull_ReturnsFalse_DirectCall(bool statusIsNull)
    {
        var job = new V1Job { Metadata = null, Status = statusIsNull ? null : new V1JobStatus() };
        var method = GetPrivateMethod("IsWithinOrphanRetentionWindow", BindingFlags.Instance);

        var result = (bool)method.Invoke(CreateLoop(), [job, "orphan-job"])!;

        result.Should().BeFalse("a job with no timestamp anchor at all is not inside the retention window");
    }

    [Fact]
    public void IsWithinOrphanRetentionWindow_WhenStatusIsNullAndCreatedRecently_ReturnsTrue_DirectCall()
    {
        // Positive control for the reflection plumbing above: the same entry point answers true
        // when the CreationTimestamp (the only anchor left without a Status) is fresh.
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta { Name = "orphan-job", CreationTimestamp = DateTime.UtcNow.AddSeconds(-5) },
            Status = null
        };
        var method = GetPrivateMethod("IsWithinOrphanRetentionWindow", BindingFlags.Instance);

        var result = (bool)method.Invoke(CreateLoop(), [job, "orphan-job"])!;

        result.Should().BeTrue();
    }

    /// <summary>
    /// AC: the dispatched-timeout path posts FailureReason = "Timeout" (not "DispatchTimeout"),
    /// matching the sibling timeout path and how it is persisted in WorkItemTransitionService.
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_PostsFailureReason_Timeout_NotDispatchTimeout()
    {
        var id = Guid.NewGuid();
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // No K8s Job exists
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        // Must use "Timeout" (nameof(FailureReason.Timeout)), NOT "DispatchTimeout"
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u =>
                u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Must NOT use "DispatchTimeout" — it is not a defined FailureReason member
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(),
            It.Is<WorkItemStatusUpdate>(u => u.FailureReason == "DispatchTimeout"),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Dispatched timeout lower-boundary guard ──────────────────────────────

    [Fact]
    public async Task WhenDispatchedItemBelowConnectTimeout_ShouldNotCallPostStatusAsync()
    {
        // Guards against an off-by-one that fires for any Dispatched item regardless of age.

        // GetActiveAsync with chatPodConnectTimeoutSeconds returns empty (the item hasn't exceeded the threshold)
        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]); // API-side threshold not exceeded — item not returned

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── K8sJobName == null label-selector resolution (Issue #2474) ───────────

    /// <summary>
    /// AC: when K8sJobName is null, EnforceTimeoutsAsync must query by label selector and
    /// delete the job using the resolved name, NOT the ForWorkItem fallback name.
    /// </summary>
    [Fact]
    public async Task EnforceTimeout_WhenK8sJobNameIsNull_ResolvesJobViaLabelSelector_AndDeletes()
    {
        var id = Guid.NewGuid();
        // API-path job name format: "caa-{first8hex}" (ForBrain)
        var resolvedJobName = $"caa-{id:N}"[..12];
        const int itemTimeoutSeconds = 1800;

        var runningItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = null // legacy — field not persisted at dispatch time
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([runningItem]);

        // Label-selector lookup returns the actual API-path job
        // TODO: tighten the label-selector predicate from Contains("caa/work-item-id") to
        // s == $"caa/work-item-id={id}" so the mock/verify only matches the exact selector
        // including the correct work-item Guid. The loose Contains predicate would silently match
        // a wrong-Guid selector, hiding a copy-paste regression.
        _k8sClient.Setup(c => c.ListJobsAsync(
                _options.Namespace,
                It.Is<string>(s => s.Contains("caa/work-item-id")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [MakeJob(resolvedJobName, id, active: true)] });

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Must delete using the label-resolved name, not ForWorkItem format
        _k8sClient.Verify(c => c.DeleteJobAsync(
            resolvedJobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);

        // Must NOT delete using the ForWorkItem fallback name (caa-agent-{first11hex})
        var oldFormatName = $"caa-agent-{id:N}"[..21];
        _k8sClient.Verify(c => c.DeleteJobAsync(
            oldFormatName, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Status must still be posted as Failed/Timeout
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Label-selector ListJobsAsync must have been called (proves the label-lookup path was taken)
        // TODO: tighten to s == $"caa/work-item-id={id}" (see Setup comment above)
        _k8sClient.Verify(c => c.ListJobsAsync(
            _options.Namespace,
            It.Is<string>(s => s.Contains("caa/work-item-id")),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// When K8sJobName is null but the label-selector query returns no job (already cleaned up),
    /// EnforceTimeoutsAsync must post the Failed status but skip deletion entirely.
    /// </summary>
    [Fact]
    public async Task EnforceTimeout_WhenK8sJobNameIsNull_AndNoJobFoundViaLabel_SkipsDeletion()
    {
        var id = Guid.NewGuid();
        const int itemTimeoutSeconds = 1800;

        var runningItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = null
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([runningItem]);

        // Label-selector query returns nothing — job was already cleaned up
        _k8sClient.Setup(c => c.ListJobsAsync(
                _options.Namespace,
                It.Is<string>(s => s.Contains("caa/work-item-id")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Status must be posted
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Must NOT call DeleteJobAsync at all — no job was found, nothing to delete
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// When K8sJobName is set (non-null), EnforceTimeoutsAsync must use it directly and
    /// must NOT issue a label-selector ListJobsAsync call.
    /// </summary>
    [Fact]
    public async Task EnforceTimeout_WhenK8sJobNameIsSet_DoesNotCallLabelSelector()
    {
        var id = Guid.NewGuid();
        const string storedJobName = "caa-a1b2c3d4"; // stored at dispatch time
        const int itemTimeoutSeconds = 1800;

        var runningItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = storedJobName // non-null — fast path
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([runningItem]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Must delete using the stored name
        _k8sClient.Verify(c => c.DeleteJobAsync(
            storedJobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);

        // Must NOT call ListJobsAsync with a caa/work-item-id label selector
        _k8sClient.Verify(c => c.ListJobsAsync(
            It.IsAny<string>(),
            It.Is<string>(s => s.Contains("caa/work-item-id")),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// When K8sJobName is null and the live job list contains a job with the matching
    /// caa/work-item-id label, EnforceDispatchedTimeoutAsync must NOT time out the item —
    /// the job is live under a different name than ForWorkItem would compute.
    /// Regression for the bug where ForWorkItem name wasn't in liveJobNames → false DispatchTimeout.
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenK8sJobNameIsNull_AndJobExistsViaLabel_DoesNotTimeOut()
    {
        var id = Guid.NewGuid();
        // API-path job name: "caa-{first8hex}" — will NOT appear in liveJobNames under ForWorkItem format
        var apiJobName = $"caa-{id:N}"[..12];

        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = null // legacy row
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // Live job list contains the actual API-path job with the correct caa/work-item-id label
        // TODO: tighten the ListJobsAsync mock to assert the correct namespace and label-selector
        // arguments. The production code issues the broad "app.kubernetes.io/managed-by=caa-orchestrator"
        // selector here (not a per-item selector). Using It.IsAny for both args means a regression
        // that changes the selector or namespace would still satisfy this mock, hiding the breakage.
        // Preferred: It.Is<string>(s => s == _options.Namespace) and
        //            It.Is<string>(s => s == "app.kubernetes.io/managed-by=caa-orchestrator").
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [MakeJob(apiJobName, id, active: true)] });

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [MakeJob(apiJobName, id, active: true)] }, CancellationToken.None);

        // Must NOT post Failed — the job was found via label, item is NOT orphaned
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// When K8sJobName is null and the live job list is empty (no job with the matching label),
    /// EnforceDispatchedTimeoutAsync must mark the item Failed/DispatchTimeout.
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenK8sJobNameIsNull_AndNoJobInLiveList_TimesOutItem()
    {
        var id = Guid.NewGuid();

        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = null
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // No live jobs at all
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        // Item is genuinely orphaned — must be marked Failed/Timeout
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── Label lookup for legacy items: live jobs that must NOT be matched (Issue #4253) ──

    private const string LiveJobShapeMetadataNull = "MetadataNull";
    private const string LiveJobShapeLabelsNull = "LabelsNull";
    private const string LiveJobShapeKeyAbsent = "KeyAbsent";
    private const string LiveJobShapeIdMismatch = "IdMismatch";

    /// <summary>
    /// A live job that exists in the cluster but cannot be tied to a work item through the
    /// <c>caa/work-item-id</c> label because the label data is missing or points elsewhere.
    /// </summary>
    private static V1Job MakeLiveJobWithoutMatchingLabel(string shape) => shape switch
    {
        LiveJobShapeMetadataNull => new V1Job { Metadata = null, Status = new V1JobStatus { Active = 1 } },
        LiveJobShapeLabelsNull => new V1Job
        {
            Metadata = new V1ObjectMeta { Name = "caa-live-no-labels", Labels = null },
            Status = new V1JobStatus { Active = 1 }
        },
        LiveJobShapeKeyAbsent => new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = "caa-live-no-key",
                Labels = new Dictionary<string, string> { ["app.kubernetes.io/managed-by"] = "caa-orchestrator" }
            },
            Status = new V1JobStatus { Active = 1 }
        },
        LiveJobShapeIdMismatch => new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = "caa-live-other-item",
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = Guid.NewGuid().ToString()
                }
            },
            Status = new V1JobStatus { Active = 1 }
        },
        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "Unknown live job shape")
    };

    /// <summary>
    /// Issue #4253: with <c>K8sJobName == null</c> the item is only "live" when some job carries
    /// <c>caa/work-item-id</c> equal to the item's id. A job without metadata, without labels,
    /// without that label key, or labelled for a different work item must not count, so the
    /// Dispatched item is timed out.
    /// </summary>
    [Theory]
    [InlineData(LiveJobShapeMetadataNull)]
    [InlineData(LiveJobShapeLabelsNull)]
    [InlineData(LiveJobShapeKeyAbsent)]
    [InlineData(LiveJobShapeIdMismatch)]
    public async Task EnforceDispatchedTimeout_WhenK8sJobNameIsNull_AndLiveJobDoesNotMatchByLabel_TimesOutItem(string liveJobShape)
    {
        var id = Guid.NewGuid();
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = null // legacy row — forces the caa/work-item-id label lookup
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(
            new V1JobList { Items = [MakeLiveJobWithoutMatchingLabel(liveJobShape)] }, CancellationToken.None);

        // The only live job is not this item's job — it is genuinely orphaned
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    // ─── Characterisation tests: grace-window boundary and null-CreatedAt (Issue #2774) ──

    /// <summary>
    /// Characterisation test (Issue #2774 prerequisite, Gap 1):
    /// A null-DispatchedAt item with CreatedAt aged exactly equal to
    /// NullDispatchedAtGraceWindowSeconds must NOT be skipped — the strict less-than
    /// condition (<c>&lt;</c>, not <c>&lt;=</c>) means equality proceeds to enforcement.
    /// The item is old enough to clear the canary guard (graceWindowSeconds=3600 &gt;&gt; 60s).
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_NullDispatchedAt_CreatedAtExactlyAtGraceBoundary_ProceedsToEnforcement()
    {
        // graceWindowSeconds == NullDispatchedAtGraceWindowSeconds (default 3600s).
        // Using the options value directly so the test stays self-consistent if the default changes.
        var graceWindowSeconds = _options.NullDispatchedAtGraceWindowSeconds;
        var item = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            // Exactly at the boundary — createdAgeSeconds == graceWindowSeconds, not strictly less.
            // TODO [WARNING]: DateTimeOffset.UtcNow is sampled here at construction time. By the time
            // ResolveExecutionAge re-samples UtcNow, wall-clock drift ensures createdAgeSeconds is
            // strictly GREATER than graceWindowSeconds, so this test never exercises the exact
            // boundary it documents. It only verifies the already-covered "beyond grace window" path
            // and would pass vacuously if the < were changed to <=. To reliably pin the exact
            // boundary, inject a clock abstraction (Func<DateTimeOffset> or IClock) so both
            // samples return the same instant.
            // (TestQualityReviewer [WARNING])
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-graceWindowSeconds),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = "caa-boundary-test",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);
        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Anti-vacuity guard: confirm the query ran and the item was seen by the loop.
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

        // createdAgeSeconds == graceWindowSeconds → condition (age < grace) is false → NOT skipped.
        // The item proceeds to enforcement (PostStatusAsync must be called).
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);
        // TODO [WARNING]: This test does not assert that no canary violation counter was emitted.
        // If a future refactor inadvertently routes the grace-fallback path through the canary check
        // before returning Enforceable, a spurious canary increment would go undetected. Add a
        //   canaryCollector.GetMeasurementSnapshot().Should().BeEmpty()
        // assertion here (mirroring the approach in ReconciliationLoopMetricTests) to lock down
        // this invariant.
        // (TestQualityReviewer [WARNING])
    }

    /// <summary>
    /// Characterisation test (Issue #2774 prerequisite, Gap 2):
    /// A work item with both DispatchedAt and CreatedAt null is permanently deferred —
    /// the null-CreatedAt fallback sets createdAgeSeconds = 0.0, which is always less
    /// than any positive grace window, so the item is never enforced.
    /// </summary>
    // TODO [WARNING]: This test characterises a KNOWN BUG — null CreatedAt causes permanent
    // deferral with no log or metric, making the item invisible to operators. The inline
    // TODO [WARNING] in ResolveExecutionAge describes the fix (emit a Log.Warning and consider
    // proceeding to enforcement). If that bug is fixed, this test will fail and must be updated
    // to assert the corrected behaviour. Do NOT treat a pass here as validation of correct
    // behaviour — it validates the current broken behaviour.
    // (TestQualityReviewer [WARNING])
    [Fact]
    public async Task EnforceTimeouts_NullDispatchedAt_NullCreatedAt_IsAlwaysSkipped()
    {
        var item = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = null, // null CreatedAt → age falls back to 0.0 → always within grace window
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Anti-vacuity guard: confirm the query ran and the loop processed the item.
        // Without this, a mock that returns empty from GetActiveAsync would cause
        // Times.Never to pass vacuously, making the test a false green.
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

        // Item must be permanently deferred — 0.0 < graceWindowSeconds → WithinGrace → no enforcement.
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Reconciliation span emissions (issue #2977) ───────────────────────────

    /// <summary>
    /// AC: When a K8s Job fails, Reconcile.JobFailed span is emitted exactly once with
    /// the work_item_id and failure_reason tags.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenJobFailed_EmitsReconcileJobFailedSpan()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        _capturedActivities.Clear();
        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        var span = _capturedActivities.FirstOrDefault(a => a.OperationName == "Reconcile.JobFailed");
        span.Should().NotBeNull("Reconcile.JobFailed must be emitted when a K8s Job fails");
        span!.GetTagItem("work_item_id").Should().Be(ItemId);
        span.GetTagItem("failure_reason").Should().Be("ExitCodeFailure",
            "a claimed (Running) work item whose Job ran out of pods is an ExitCodeFailure");
    }

    /// <summary>
    /// AC: When a K8s Job SUCCEEDS, Reconcile.JobFailed span is NOT emitted.
    /// The span is placed in case JobPhaseFailed: branch only — not in HandleJobCompletedAsync
    /// which is called for both succeeded and failed jobs.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenJobSucceeds_DoesNotEmitReconcileJobFailedSpan()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, succeeded: true);

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _capturedActivities.Clear();
        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _capturedActivities
            .Where(a => a.OperationName == "Reconcile.JobFailed")
            .Should().BeEmpty("Reconcile.JobFailed must NOT fire on succeeded jobs — only on failed jobs");
    }

    /// <summary>
    /// AC: When EnforceTimeoutsAsync times out a Running WorkItem, Reconcile.Timeout span
    /// is emitted with work_item_id, agent_selector, and timeout_seconds tags.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenItemTimedOut_EmitsReconcileTimeoutSpan()
    {
        const int timeoutSeconds = 1800;
        var timedOutItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(timeoutSeconds + 1)),
            AgentSelector = "kiro,dotnet",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = timeoutSeconds,
            K8sJobName = JobNameFor(ItemId)
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([timedOutItem]);
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.Is<string>(s => s.Contains("work-item-id")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] }); // no live job found

        _capturedActivities.Clear();
        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        var span = _capturedActivities.FirstOrDefault(a => a.OperationName == "Reconcile.Timeout");
        span.Should().NotBeNull("Reconcile.Timeout must be emitted when a Running WorkItem is timed out");
        span!.GetTagItem("work_item_id").Should().Be(ItemId);
        span.GetTagItem("agent_selector").Should().Be("kiro,dotnet");
        span.GetTagItem("timeout_seconds").Should().Be(timeoutSeconds);
    }

    /// <summary>
    /// AC: When EnforceTimeoutsAsync finds no timed-out items (idle cycle), no Reconcile.Timeout
    /// span is emitted.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenNoItemsTimedOut_DoesNotEmitReconcileTimeoutSpan()
    {
        const int timeoutSeconds = 1800;
        var notYetTimedOut = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-60),  // only 60s, well below 1800s timeout
            AgentSelector = "kiro,dotnet",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = timeoutSeconds,
            K8sJobName = JobNameFor(ItemId)
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([notYetTimedOut]);

        _capturedActivities.Clear();
        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        _capturedActivities
            .Where(a => a.OperationName == "Reconcile.Timeout")
            .Should().BeEmpty("items within their timeout must not emit Reconcile.Timeout spans");
    }

    /// <summary>
    /// AC: When EnforceDispatchedTimeoutAsync finds a Dispatched item with no live K8s Job,
    /// Reconcile.DispatchedTimeout span is emitted with work_item_id tag.
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenDispatchedItemHasNoJob_EmitsReconcileDispatchedTimeoutSpan()
    {
        const int connectTimeoutSeconds = 120;
        var stuckItem = new ActiveWorkItemDto
        {
            Id = ItemId,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(connectTimeoutSeconds + 1)),
            AgentSelector = "kiro,dotnet",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = 3600,
            K8sJobName = $"caa-{ItemId:N}"[..15]
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == connectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([stuckItem]);
        // No live jobs in the cluster → item is orphaned
        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.Is<string>(s => s.Contains("managed-by")), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _capturedActivities.Clear();
        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        var span = _capturedActivities.FirstOrDefault(a => a.OperationName == "Reconcile.DispatchedTimeout");
        span.Should().NotBeNull("Reconcile.DispatchedTimeout must be emitted when a Dispatched item has no live K8s Job");
        span!.GetTagItem("work_item_id").Should().Be(ItemId);
        // TODO: [WARNING] agent_selector tag is set in production code (ReconciliationLoop.cs) but not
        // asserted here. The item is constructed with AgentSelector = "kiro,dotnet" — add:
        //   span.GetTagItem("agent_selector").Should().Be("kiro,dotnet");
        // A regression that drops the agent_selector tag would not be caught without this assertion.
    }

    /// <summary>
    /// AC: When CleanupOrphansAsync finds and deletes an orphaned K8s Job, Reconcile.OrphanCleanup
    /// span is emitted with job_name and orphan_reason tags.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_WhenOrphanDeleted_EmitsReconcileOrphanCleanupSpan()
    {
        var orphanJobName = "caa-orphan-job";
        var orphanJob = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = orphanJobName,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator"
                },
                // Old completion time (> 600s ago) → past retention window → will be deleted
                CreationTimestamp = DateTime.UtcNow.AddSeconds(-700)
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { CompletionTime = DateTime.UtcNow.AddSeconds(-700) }
        };

        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [orphanJob] });
        // No active work items → the job is an orphan
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _k8sClient.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _capturedActivities.Clear();
        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [orphanJob] }, CancellationToken.None);

        var span = _capturedActivities.FirstOrDefault(a => a.OperationName == "Reconcile.OrphanCleanup");
        span.Should().NotBeNull("Reconcile.OrphanCleanup must be emitted when an orphaned job is deleted");
        span!.GetTagItem("job_name").Should().Be(orphanJobName);
        // TODO: This assertion is too weak — any non-null string passes. The job has no caa/work-item-id
        // label, so production code sets orphanReason = "no caa/work-item-id label". Strengthen to:
        //   span.GetTagItem("orphan_reason").Should().Be("no caa/work-item-id label");
        span.GetTagItem("orphan_reason").Should().NotBeNull("orphan_reason tag must be set");
    }

    /// <summary>
    /// AC: When CleanupOrphansAsync finds no orphans (idle cycle), no Reconcile.OrphanCleanup
    /// span is emitted.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_WhenNoOrphans_DoesNotEmitReconcileOrphanCleanupSpan()
    {
        // No jobs in cluster → no orphans to clean
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        _capturedActivities.Clear();
        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [] }, CancellationToken.None);

        _capturedActivities
            .Where(a => a.OperationName == "Reconcile.OrphanCleanup")
            .Should().BeEmpty("idle cycles with no orphans must not emit Reconcile.OrphanCleanup spans");
    }

    /// <summary>
    /// Characterization test (issue #3307): the Reconcile.OrphanCleanup span must remain active
    /// (i.e. not yet disposed) while SafeDeleteJobAsync executes. Fails with the block-scoped
    /// using(...){} form (span is disposed before the await), passes after the using var fix.
    /// </summary>
    [Fact]
    public async Task CleanupOrphans_OrphanCleanupSpan_IsActiveWhileDeleteJobExecutes()
    {
        // Arrange: an orphan job past the 600s retention window so it will be deleted.
        var orphanJobName = "caa-orphan-span-test";
        var orphanJob = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = orphanJobName,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator"
                },
                CreationTimestamp = DateTime.UtcNow.AddSeconds(-700)
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { CompletionTime = DateTime.UtcNow.AddSeconds(-700) }
        };

        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [orphanJob] });
        _workItemClient.Setup(c => c.GetActiveAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        bool spanWasActiveAtDeletion = false;
        _k8sClient
            .Setup(c => c.DeleteJobAsync(orphanJobName, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback(() =>
            {
                spanWasActiveAtDeletion = Activity.Current?.OperationName == "Reconcile.OrphanCleanup";
            })
            .Returns(Task.CompletedTask);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [orphanJob] }, CancellationToken.None);

        // TODO [WARNING]: This assertion relies on the class-level ActivityListener being active and
        // PipelineTelemetry.SourceName matching correctly. If StartActivity returns null (e.g. because
        // the source name was renamed or the listener was not yet registered), Activity.Current will not
        // be set and spanWasActiveAtDeletion stays false — a false negative indistinguishable from a real
        // regression. Consider also asserting that at least one "Reconcile.OrphanCleanup" span was captured
        // in _capturedActivities to confirm the listener was active and the span was emitted.
        spanWasActiveAtDeletion.Should().BeTrue(
            "Reconcile.OrphanCleanup span must remain open while SafeDeleteJobAsync executes");
    }

    /// <summary>
    /// Characterization test (issue #3307): the Reconcile.JobFailed span must remain active
    /// (i.e. not yet disposed) while HandleJobCompletedAsync executes. Fails with the
    /// block-scoped using(...){} form (span is disposed before the await), passes after the
    /// using var fix.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_JobFailedSpan_IsActiveWhileHandleJobCompletedExecutes()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);

        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [job] });
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        bool spanWasActiveAtCompletion = false;
        _workItemClient
            .Setup(c => c.PostStatusAsync(ItemId, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .Callback<Guid, WorkItemStatusUpdate, CancellationToken>((_, _, _) =>
            {
                spanWasActiveAtCompletion = Activity.Current?.OperationName == "Reconcile.JobFailed";
            })
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // TODO [WARNING]: If the PostStatusAsync mock setup were accidentally omitted or mis-matched,
        // spanWasActiveAtCompletion would remain false and the test would fail with a misleading message
        // about span lifetime rather than "PostStatusAsync was never called". Adding a Verify assertion
        // disambiguates failure causes and makes the test self-documenting:
        //   _workItemClient.Verify(c => c.PostStatusAsync(ItemId, It.IsAny<WorkItemStatusUpdate>(),
        //       It.IsAny<CancellationToken>()), Times.Once);
        spanWasActiveAtCompletion.Should().BeTrue(
            "Reconcile.JobFailed span must remain open while HandleJobCompletedAsync executes");
    }

    // ─── PodLogTail (Issue #3588) ─────────────────────────────────────────────

    /// <summary>
    /// Issue #3588: ExitCodeFailure path reads pod log tail and posts it with the status update.
    /// </summary>
    [Fact]
    public async Task JobFailed_ExitCodeFailure_PostsPodLogTail()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);
        var podName = "caa-agent-testpod";


        // Pod with a failed agent container (exit code 137 = OOMKilled)
        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList
            {
                Items =
                [
                    new V1Pod
                    {
                        Metadata = new V1ObjectMeta { Name = podName },
                        Status = new V1PodStatus
                        {
                            ContainerStatuses =
                            [
                                new V1ContainerStatus
                                {
                                    Name = JobSpecBuilder.AgentContainerName,
                                    State = new V1ContainerState
                                    {
                                        Terminated = new V1ContainerStateTerminated { ExitCode = 137, Reason = "OOMKilled", FinishedAt = DateTime.UtcNow }
                                    }
                                }
                            ]
                        }
                    }
                ]
            });

        _k8sClient.Setup(c => c.ReadPodLogTailAsync(podName, "test-ns", JobSpecBuilder.AgentContainerName, 100, It.IsAny<CancellationToken>()))
            .ReturnsAsync("line1\nline2\n");

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u =>
                u.Status == "Failed" &&
                u.FailureReason == "ExitCodeFailure" &&
                u.PodLogTail != null &&
                u.PodLogTail.Count == 2 &&
                u.PodLogTail[0] == "line1" &&
                u.PodLogTail[1] == "line2"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Issue #3588: If ReadPodLogTailAsync throws, the status is still posted, but without a pod log.
    /// </summary>
    [Fact]
    public async Task JobFailed_PodLogReadThrows_PostsWithoutPodLogTail()
    {
        var jobName = JobNameFor(ItemId);
        var job = MakeJob(jobName, ItemId, failed: true);
        var podName = "caa-agent-testpod";


        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList
            {
                Items =
                [
                    new V1Pod
                    {
                        Metadata = new V1ObjectMeta { Name = podName },
                        Status = new V1PodStatus
                        {
                            ContainerStatuses =
                            [
                                new V1ContainerStatus
                                {
                                    Name = JobSpecBuilder.AgentContainerName,
                                    State = new V1ContainerState
                                    {
                                        Terminated = new V1ContainerStateTerminated { ExitCode = 1, Reason = "Error", FinishedAt = DateTime.UtcNow }
                                    }
                                }
                            ]
                        }
                    }
                ]
            });

        _k8sClient.Setup(c => c.ReadPodLogTailAsync(podName, "test-ns", JobSpecBuilder.AgentContainerName, 100, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("k8s unavailable"));

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // PostStatusAsync must still be called without PodLogTail
        _workItemClient.Verify(c => c.PostStatusAsync(
            ItemId,
            It.Is<WorkItemStatusUpdate>(u =>
                u.Status == "Failed" &&
                u.FailureReason == "ExitCodeFailure" &&
                u.PodLogTail == null),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Issue #3588: DeadlineExceeded path does NOT read pod logs (pods may be gone).
    /// </summary>
    [Fact]
    public async Task JobFailed_DeadlineExceeded_DoesNotReadPodLog()
    {
        var job = MakeJob(JobNameFor(ItemId), ItemId, failed: true);
        job.Status!.Conditions![0].Reason = "DeadlineExceeded";
        job.Status!.Conditions![0].Message = "Job was active longer than specified deadline";

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _workItemClient.Setup(c => c.GetStatusAsync(ItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // ReadPodLogTailAsync must never be called for Timeout path
        _k8sClient.Verify(c => c.ReadPodLogTailAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

}

// ─── Error / exception paths ──────────────────────────────────────────────────

[Collection("Metrics")]
public sealed class ReconciliationLoopErrorTests
{
    private readonly Mock<IPipelineApiWorkItemClient> _workItemClient = new();
    private readonly Mock<IKubernetesJobClient> _k8sClient = new();
    private readonly DispatchServiceOptions _options = new()
    {
        Namespace = "test-ns",
        ChatPodConnectTimeoutSeconds = 120
    };

    private ReconciliationLoop CreateLoop(Serilog.ILogger? logger = null) =>
        new(_workItemClient.Object, _k8sClient.Object, _options, logger: logger);

    // ─── ReconcileOnceAsync ────────────────────────────────────────────────

    [Fact]
    public async Task ReconcileOnce_WhenListJobsThrows_DoesNotPropagate()
    {
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("k8s unavailable"));

        var loop = CreateLoop();

        // Should not throw — exception is caught and reconciliation is skipped
        await loop.ReconcileOnceAsync(new V1JobList { Items = [] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileOnce_WhenPostStatusThrows_ReconcileDoesNotPropagate()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true, pvcName: "kiro-pvc-err");


        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("DB error"));

        // Reconciliation must not propagate the exception from PostStatusAsync
        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        // The DB error is swallowed — verify the status call was attempted (once, for the succeeded job)
        // but no further status calls were made (the item is not cached, so the next cycle will retry).
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Regression: when PostStatusAsync throws a transient error, the WorkItem ID must NOT be
    /// added to the deduplication cache so that the next reconciliation cycle retries the post.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusThrows_ItemNotCached_NextCycleRetries()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        // First call throws a transient error; second call succeeds
        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("Transient DB error"))
            .ReturnsAsync(true);

        var loop = CreateLoop();

        // First cycle — PostStatusAsync throws
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Second cycle — item was NOT cached on failure, so the post must be retried
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ReconcileOnce_JobWithUnparsableWorkItemId_IsSkipped()
    {
        // Job has caa/work-item-id but value is not a valid GUID — should be skipped
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = "caa-agent-badguid00000",
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = "not-a-guid"
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { Succeeded = 1 }
        };


        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileOnce_JobWithNoWorkItemIdLabel_IsSkipped()
    {
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = "caa-agent-nolabel0000",
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator"
                    // no caa/work-item-id
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { Succeeded = 1 }
        };


        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── GetJobPhase: only conditions are final ───────────────────────────

    [Fact]
    public async Task ReconcileOnce_JobSucceededCounter_WithoutCondition_NoAction()
    {
        // Job.Status.Succeeded = 1 but no Complete condition yet — not final, nothing to post
        var id = Guid.NewGuid();
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = $"caa-agent-{id:N}"[..21],
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { Succeeded = 1, Conditions = [] } // empty conditions list
        };

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Regression: between a failed pod and its replacement the Job shows Failed = 1 and Active = 0
    /// for the whole backoff delay, with no Failed condition. That is a Job still retrying, not a
    /// failed one; treating it as failed marked the work item Failed and deleted the Job before the
    /// retry pod started.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_JobInRetryBackoff_FailedCounterWithoutCondition_NoAction()
    {
        var id = Guid.NewGuid();
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = $"caa-agent-{id:N}"[..21],
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { Failed = 1, Active = 0, Conditions = [] }
        };

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ReconcileOnce_FailedJob_ErrorMessageFromCondition()
    {
        // When conditions include a Failed condition with a Message, that message is passed through
        var id = Guid.NewGuid();
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = $"caa-agent-{id:N}"[..21],
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus
            {
                Failed = 1,
                Conditions =
                [
                    new V1JobCondition
                    {
                        // TODO: Replace raw "Failed"/"True" literals with KubernetesJobConditions.JobPhaseFailed / KubernetesJobConditions.ConditionTrue
                        // so a wrong constant value would be caught by this test.
                        Type = "Failed",
                        Status = "True",
                        Message = "BackoffLimitExceeded"
                    }
                ]
            }
        };

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.ErrorMessage == "BackoffLimitExceeded"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ReconcileOnce_ActiveJob_NoAction()
    {
        var id = Guid.NewGuid();
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = $"caa-agent-{id:N}"[..21],
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { Active = 1 } // still running
        };


        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── EnforceTimeoutsAsync error paths ────────────────────────────────

    [Fact]
    public async Task EnforceTimeouts_WhenGetActiveThrows_DoesNotPropagate()
    {
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("DB unavailable"));

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // No status posted — exception caught
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnforceTimeouts_WhenPostStatusThrows_ContinuesToNextItem()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        const int itemTimeoutSeconds = 1800; // global default (30 min)

        var item1 = new ActiveWorkItemDto
        {
            Id = id1,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds
        };
        var item2 = new ActiveWorkItemDto
        {
            Id = id2,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet",
            IssueIdentifier = "owner/repo#2",
            TimeoutSeconds = itemTimeoutSeconds
        };

        // EnforceTimeoutsAsync queries with TimeoutCanaryMinAgeSeconds (60s) as pre-filter
        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item1, item2]);

        // First call throws, second should still be attempted
        _workItemClient.SetupSequence(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("DB transient"))
            .ReturnsAsync(true);

        _k8sClient.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Both items were attempted (first threw, second succeeded)
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task EnforceTimeouts_DispatchedItem_IsSkipped()
    {
        // Only Running items should be timed out by EnforceTimeoutsAsync
        var id = Guid.NewGuid();
        const int itemTimeoutSeconds = 1800;
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched, // not Running
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── EnforceDispatchedTimeoutAsync error paths ────────────────────────

    [Fact]
    public async Task EnforceDispatchedTimeout_WhenGetActiveThrows_DoesNotPropagate()
    {
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("DB unavailable"));

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Issue #4020: the ListJobsAsync call was removed from <c>EnforceDispatchedTimeoutAsync</c>
    /// and moved to <c>ReconciliationService.OnPollCycleAsync</c> via <c>FetchManagedJobsAsync</c>.
    /// When a Dispatched item's job IS present in the caller-provided snapshot, the item must NOT
    /// be timed out — even if it has exceeded the connect timeout. The job existence check now uses
    /// the pre-fetched list passed as a parameter rather than an independent K8s API call.
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenJobExistsInPreFetchedList_DoesNotTimeOut()
    {
        // The pre-fetched V1JobList contains a live job for the Dispatched item.
        // Invariant: when the job is present in the provided snapshot, the item must NOT be timed out
        // regardless of how old it is.
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];

        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            K8sJobName = jobName,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet",
            IssueIdentifier = "owner/repo#1"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        var loop = CreateLoop();
        // The job exists in the pre-fetched list → item must NOT be marked Failed
        await loop.EnforceDispatchedTimeoutAsync(
            new V1JobList { Items = [new V1Job { Metadata = new V1ObjectMeta { Name = jobName } }] },
            CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnforceDispatchedTimeout_WhenJobExists_NoStatusPosted()
    {
        var id = Guid.NewGuid();
        var expectedJobName = $"caa-agent-{id:N}"[..21];

        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = expectedJobName // stored — exercises the non-legacy fast path
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // K8s Job exists for this work item (job name matches the stored K8sJobName)
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList
            {
                Items =
                [
                    new V1Job { Metadata = new V1ObjectMeta { Name = expectedJobName } }
                ]
            });

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList
        {
            Items = [new V1Job { Metadata = new V1ObjectMeta { Name = expectedJobName } }]
        }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Regression test: consolidation/brain runs are dispatched by the API's DispatchLifecycleService
    /// which uses a different job name format ("caa-{first8hex}") from DispatchLoop ("caa-agent-{first11hex}").
    /// The reconciliation must use the stored K8sJobName from the DTO, not recompute it —
    /// otherwise it kills live pods after 120s even though they are running fine.
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenK8sJobNameSetAndJobExists_UsesStoredNameNotComputed()
    {
        var id = Guid.NewGuid();
        // API-format name (DispatchLifecycleService): "caa-{first8hex}"
        var apiGeneratedJobName = $"caa-{id:N}"[..12]; // "caa-" + 8 hex chars
        // Job controller format (DispatchLoop.GenerateJobName): "caa-agent-{first11hex}"
        var controllerGeneratedJobName = $"caa-agent-{id:N}"[..21];

        // K8sJobName is set to the API-format name (as stored in the DB by DispatchLifecycleService)
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet,dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = apiGeneratedJobName
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // Only the API-format job exists in K8s (controller-format name is absent)
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList
            {
                Items = [new V1Job { Metadata = new V1ObjectMeta { Name = apiGeneratedJobName } }]
            });

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList
        {
            Items = [new V1Job { Metadata = new V1ObjectMeta { Name = apiGeneratedJobName } }]
        }, CancellationToken.None);

        // Must NOT post Failed — the job exists under its stored name
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnforceDispatchedTimeout_WhenK8sJobNameSetButJobMissing_StillMarksFailed()
    {
        var id = Guid.NewGuid();
        var apiGeneratedJobName = $"caa-{id:N}"[..12];

        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet,dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = apiGeneratedJobName
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // No jobs exist at all
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        // Job is genuinely missing — should still mark Failed
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnforceDispatchedTimeout_NoDispatchedItems_NoJobListQuery()
    {
        // After Issue #4020, ListJobsAsync is no longer called by EnforceDispatchedTimeoutAsync —
        // the job list is fetched once by ReconciliationService.FetchManagedJobsAsync and passed in.
        // The invariant this test guards is: when all active items are Running (not Dispatched),
        // the method returns early and never calls PostStatusAsync (no spurious timeout transitions).
        var id = Guid.NewGuid();
        var runningItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running, // not Dispatched
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet",
            IssueIdentifier = "owner/repo#1"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([runningItem]);

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);

        // Running items must never be timed out by EnforceDispatchedTimeoutAsync
        // (that is EnforceTimeoutsAsync's domain). The original Times.Never on ListJobsAsync
        // was vacuously true after Issue #4020 — this assertion validates the observable behaviour.
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── CleanupOrphansAsync error paths ──────────────────────────────────

    [Fact]
    public async Task CleanupOrphans_WhenListJobsThrows_DoesNotPropagate()
    {
        // After Issue #4020, ListJobsAsync is no longer called by CleanupOrphansAsync —
        // the job list is fetched once by ReconciliationService.FetchManagedJobsAsync and passed in.
        // This test now verifies the base-case resilience: CleanupOrphansAsync with an empty
        // job list completes without throwing and calls DeleteJobAsync zero times.
        // The resilience of the K8s-fetch path (FetchManagedJobsAsync throws) is covered by
        // ReconciliationServiceTests.OnPollCycle_WhenFetchManagedJobsThrows_EnforceTimeoutsStillRuns.
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CleanupOrphans_WhenGetActiveThrows_DoesNotPropagate()
    {
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("DB unavailable"));

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CleanupOrphans_WhenDeleteJobThrows_DoesNotPropagate()
    {
        // Give the orphan an old CreationTimestamp so the retention window doesn't protect it.
        var orphanJob = MakeJob("caa-agent-orphan000000", workItemId: null, active: true,
            createdAt: DateTime.UtcNow.AddSeconds(-700));

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [orphanJob] });
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);
        _k8sClient.Setup(c => c.DeleteJobAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Exception("k8s error"));

        var loop = CreateLoop();

        // Should not throw — delete exception is swallowed
        var act = async () => await loop.CleanupOrphansAsync(new V1JobList { Items = [orphanJob] }, CancellationToken.None);
        await act.Should().NotThrowAsync("delete exceptions must be swallowed per the resilience contract");
    }

    [Fact]
    public async Task CleanupOrphans_JobWithActiveWorkItem_IsNotDeleted()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, active: true);


        // Work item is still active
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ActiveWorkItemDto
                {
                    Id = id,
                    Status = WorkItemStatus.Running,
                    DispatchedAt = DateTimeOffset.UtcNow,
                    AgentSelector = "dotnet",
                    IssueIdentifier = "owner/repo#1"
                }
            ]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _k8sClient.Verify(c => c.DeleteJobAsync(
            jobName, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── CancellationToken respected ─────────────────────────────────────

    [Fact]
    public async Task ReconcileOnce_CancellationToken_StopsProcessing()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var job1 = MakeJob($"caa-agent-{id1:N}"[..21], id1, succeeded: true);
        var job2 = MakeJob($"caa-agent-{id2:N}"[..21], id2, succeeded: true);

        using var cts = new CancellationTokenSource();

        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [job1, job2] });

        // Cancel after first PostStatusAsync
        _workItemClient.Setup(c => c.PostStatusAsync(id1, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true)
            .Callback(() => cts.Cancel());

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job1, job2] }, cts.Token);

        // Only first item processed before cancellation
        _workItemClient.Verify(c => c.PostStatusAsync(id1, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Once);
        _workItemClient.Verify(c => c.PostStatusAsync(id2, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Helpers ──────────────────────────────────────────────────────────

    private static V1Job MakeJob(
        string name,
        Guid? workItemId,
        bool succeeded = false,
        bool failed = false,
        bool active = false,
        string? pvcName = null,
        DateTime? createdAt = null,
        DateTime? startTime = null,
        DateTime? completionTime = null)
    {
        var labels = new Dictionary<string, string>
        {
            ["app.kubernetes.io/managed-by"] = "caa-orchestrator"
        };
        if (workItemId.HasValue)
            labels["caa/work-item-id"] = workItemId.Value.ToString();

        V1JobStatus status;
        if (succeeded)
            status = new V1JobStatus { Succeeded = 1, Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }], CompletionTime = completionTime, StartTime = startTime };
        else if (failed)
            status = new V1JobStatus { Failed = 1, Conditions = [new V1JobCondition { Type = "Failed", Status = "True" }], CompletionTime = completionTime, StartTime = startTime };
        else
            status = new V1JobStatus { Active = active ? 1 : 0, StartTime = startTime, CompletionTime = completionTime };

        var volumes = new List<V1Volume>();
        if (pvcName is not null)
        {
            volumes.Add(new V1Volume
            {
                Name = "kiro-cli-data",
                PersistentVolumeClaim = new V1PersistentVolumeClaimVolumeSource { ClaimName = pvcName }
            });
        }

        return new V1Job
        {
            Metadata = new V1ObjectMeta { Name = name, Labels = labels, CreationTimestamp = createdAt },
            Spec = new V1JobSpec
            {
                Template = new V1PodTemplateSpec
                {
                    Spec = new V1PodSpec { Volumes = volumes }
                }
            },
            Status = status
        };
    }

    // ─── Null-fallback path tests (K8sJobName = null) ─────────────────────────

    /// <summary>
    /// Regression guard (Issue #2474): when K8sJobName is null (legacy WorkItem dispatched before
    /// the field was persisted), EnforceTimeoutsAsync must resolve the actual K8s Job name via
    /// label selector and delete it — NOT fall back to JobNameFactory.ForWorkItem.
    /// </summary>
    [Fact]
    public async Task EnforceAgentTimeout_WhenK8sJobNameIsNull_ResolvesViaLabelSelector_NotForWorkItemFallback()
    {
        var id = Guid.NewGuid();
        // API-path job name (ForBrain format): "caa-{first8hex}"
        var resolvedJobName = $"caa-{id:N}"[..12];

        var runningItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1801)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = 1800,
            K8sJobName = null // legacy — field not persisted at dispatch time
        };

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([runningItem]);
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Label-selector query returns the actual API-path job
        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(),
                It.Is<string>(s => s.Contains("caa/work-item-id")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList
            {
                Items =
                [
                    new V1Job
                    {
                        Metadata = new V1ObjectMeta
                        {
                            Name = resolvedJobName,
                            Labels = new Dictionary<string, string>
                            {
                                ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                                ["caa/work-item-id"] = id.ToString()
                            }
                        },
                        Status = new V1JobStatus { Active = 1 }
                    }
                ]
            });

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Must delete using the label-resolved API-path name
        _k8sClient.Verify(c => c.DeleteJobAsync(
            resolvedJobName, _options.Namespace, It.IsAny<CancellationToken>()), Times.Once);

        // Must NOT use the old ForWorkItem format (caa-agent-{first11hex}) — that was the bug
        var oldFormatName = $"caa-agent-{id:N}"[..21];
        _k8sClient.Verify(c => c.DeleteJobAsync(
            oldFormatName, It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Regression guard (Issue #2474): when K8sJobName is null (legacy WorkItem), the
    /// EnforceDispatchedTimeoutAsync must resolve job existence via the caa/work-item-id label
    /// from the already-fetched live job list, NOT via the ForWorkItem name fallback.
    /// When the live list contains the job under its actual API-path label, the item must NOT
    /// be timed out (the old bug falsely marked it Failed because ForWorkItem name ∉ liveJobNames).
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenK8sJobNameIsNull_ResolvesViaLabel_NotForWorkItemFallback()
    {
        var id = Guid.NewGuid();
        // API-path job name: "caa-{first8hex}" — does NOT match ForWorkItem format
        var apiJobName = $"caa-{id:N}"[..12];

        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = null // legacy — field not persisted at dispatch time
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // Live job list contains the API-path job with the correct caa/work-item-id label.
        // The ForWorkItem name ("caa-agent-{first11hex}") is NOT in this list — this was the
        // condition that triggered the false DispatchTimeout bug before the fix.
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList
            {
                Items =
                [
                    new V1Job
                    {
                        Metadata = new V1ObjectMeta
                        {
                            Name = apiJobName,
                            Labels = new Dictionary<string, string>
                            {
                                ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                                ["caa/work-item-id"] = id.ToString()
                            }
                        },
                        Status = new V1JobStatus { Active = 1 }
                    }
                ]
            });

        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList
        {
            Items =
                [
                    new V1Job
                    {
                        Metadata = new V1ObjectMeta
                        {
                            Name = apiJobName,
                            Labels = new Dictionary<string, string>
                            {
                                ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                                ["caa/work-item-id"] = id.ToString()
                            }
                        },
                        Status = new V1JobStatus { Active = 1 }
                    }
                ]
        }, CancellationToken.None);

        // Job was found via label — item must NOT be marked Failed (was the bug: it WAS marked Failed)
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── Items = null guard (Issue #2643) ─────────────────────────────────────

    /// <summary>
    /// Regression guard (Issue #2643): when ListJobsAsync returns V1JobList { Items = null }
    /// (valid K8s API behaviour on an empty cluster), EnforceDispatchedTimeoutAsync must not
    /// throw a NullReferenceException. Before the fix the NRE was caught by the outer try/catch
    /// and the entire sweep was silently skipped.
    ///
    /// Uses K8sJobName = null so the label-lookup branch (Site 2) is also exercised in addition
    /// to the liveJobNames.Select call (Site 1). PostStatusAsync must fire because the item has
    /// no matching K8s Job (null Items → empty set → isLive = false → DispatchTimeout).
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeoutAsync_WhenItemsIsNull_DoesNotThrow()
    {
        var id = Guid.NewGuid();
        var dispatchedItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Dispatched,
            K8sJobName = null, // ensures the label-lookup branch (Site 2) is reached
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(_options.ChatPodConnectTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == _options.ChatPodConnectTimeoutSeconds),
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([dispatchedItem]);

        // K8s returns a valid response but with Items = null (the bug trigger)
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = null });

        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = null }, CancellationToken.None);

        // null Items treated as empty → no live job found → item is orphaned → must be marked Failed
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Regression guard (Issue #2643): when the label-selector ListJobsAsync returns
    /// V1JobList { Items = null } (valid K8s API behaviour), EnforceTimeoutsAsync must not
    /// throw a NullReferenceException. Before the fix the NRE at labelJobs.Items.FirstOrDefault()
    /// (Site 3) was caught by the per-item try/catch and logged as an error, but the item was
    /// never marked Failed. After the fix the method posts Timeout status and skips deletion.
    /// </summary>
    [Fact]
    public async Task EnforceTimeoutsAsync_WhenLabelJobsItemsIsNull_DoesNotThrow()
    {
        var id = Guid.NewGuid();
        const int itemTimeoutSeconds = 1800;

        var runningItem = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            K8sJobName = null, // routes to label-selector path (Site 3)
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 1)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds
        };

        // TODO: 60 is the value of the private constant TimeoutCanaryMinAgeSeconds in ReconciliationLoop.
        // If that constant ever changes, this matcher will silently not match and GetActiveAsync will
        // return an empty list, making the test vacuously pass (PostStatusAsync never called but
        // Times.Once would then fail — so the test is not silently green, but the failure would appear
        // unrelated to the constant change). Consider exposing the constant via a public property or
        // InternalsVisibleTo so the test can reference it directly rather than hardcoding 60.
        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([runningItem]);

        // Label-selector call returns a valid response but with Items = null (the bug trigger)
        // TODO: This mock only intercepts calls whose label-selector contains "caa/work-item-id".
        // The ReconciliationLoopErrorTests constructor does NOT set a catch-all ListJobsAsync default,
        // so any unmatched ListJobsAsync call (e.g. the "app.kubernetes.io/managed-by=caa-orchestrator"
        // selector used by EnforceDispatchedTimeoutAsync) will return null from Moq for the V1JobList
        // reference itself — not null Items, but a null list object — which could cause an NRE on a
        // different code path. EnforceTimeoutsAsync does not currently call that selector, so this is
        // safe today. If EnforceTimeoutsAsync is ever refactored to add a bulk pre-fetch, add a
        // catch-all default here (ReturnsAsync(new V1JobList { Items = [] })) to cover that path.
        _k8sClient.Setup(c => c.ListJobsAsync(
                _options.Namespace,
                It.Is<string>(s => s.Contains("caa/work-item-id")),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = null });

        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // null Items treated as empty → no job resolved → status posted, deletion skipped
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // No job name resolved from null Items → DeleteJobAsync must not be called
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Regression guard (Issue #2643): when ListJobsAsync returns V1JobList { Items = null },
    /// ReconcileOnceAsync must not throw a NullReferenceException. Before the fix the NRE on the
    /// foreach at jobs.Items (Site 4) would propagate out of the try block and return early,
    /// skipping all job processing. After the fix the foreach iterates an empty set cleanly.
    /// </summary>
    [Fact]
    public async Task ReconcileOnceAsync_WhenItemsIsNull_DoesNotThrow()
    {
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = null });

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = null }, CancellationToken.None);

        // null Items treated as empty → no jobs to process → no status updates
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Regression guard (Issue #2643): when ListJobsAsync returns V1JobList { Items = null },
    /// CleanupOrphansAsync must not throw a NullReferenceException. Before the fix the NRE on the
    /// foreach at jobs.Items (Site 5) would propagate out of the try block and return early,
    /// skipping all orphan cleanup. After the fix the foreach iterates an empty set cleanly.
    /// </summary>
    [Fact]
    public async Task CleanupOrphansAsync_WhenItemsIsNull_DoesNotThrow()
    {
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = null });

        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var loop = CreateLoop();
        await loop.CleanupOrphansAsync(new V1JobList { Items = null }, CancellationToken.None);

        // null Items treated as empty → no orphans to delete
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ─── 400-rejection caching (Issue #2673) ──────────────────────────────

    /// <summary>
    /// AC: when PostStatusAsync returns 400 (rejected transition) and the WorkItem is in a
    /// terminal state, the WorkItem ID is added to _reconciledTerminalIds so the next
    /// reconciliation cycle does not retry the POST.
    /// Verifies acceptance criterion: "The retry loop no longer fires for the same WorkItem ID
    /// on subsequent reconciliation cycles."
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400_ItemIsCached_NextCycleDoesNotRetry()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);

        // Causal proof: both ReconcileOnceAsync calls receive the same V1JobList containing [job]
        // directly (Issue #4020). The job is visible on both cycles by construction, so the only
        // reason PostStatusAsync is not called a second time is that the ID was cached in
        // _reconciledTerminalIds by the 400 handler — not because the job disappeared from the list.

        // PostStatusAsync: first call throws a 400 (simulates WorkItem still in Pending state).
        // A second call is configured to throw InvalidOperationException so that if the 400-caching
        // fix is accidentally removed and the second cycle retries, the test fails loudly rather
        // than passing vacuously.
        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("WorkItem not in a transitionable state", null, System.Net.HttpStatusCode.BadRequest))
            .ThrowsAsync(new InvalidOperationException("PostStatusAsync called a second time — the 400-caching fix must have been removed"));

        // Explicit terminal status setup — Succeeded → cache branch fires → ID cached on first cycle.
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Succeeded);

        var loop = CreateLoop();

        // First cycle — receives 400, GetStatusAsync returns Succeeded → must cache the ID
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Second cycle — same job is still visible (both calls receive the same V1JobList directly),
        // but the ID is in _reconciledTerminalIds so PostStatusAsync must NOT be called again.
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // PostStatusAsync must have been called exactly once: the 400 response caused the ID
        // to be cached (terminal status confirmed), suppressing the retry on the second cycle
        // even though the job was still present in the K8s list.
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC: when PostStatusAsync returns 400, the log entry is at Warning level — not Error.
    /// Uses injected Mock&lt;Serilog.ILogger&gt; to capture log calls.
    /// Verifies acceptance criterion: "The log entry for a 400 rejection is at Warning level
    /// (not Error)."
    ///
    /// Uses the terminal-caching path (GetStatusAsync returns null) so that exactly one Warning
    /// is emitted in the 400-catch block using the two-parameter template
    /// Warning&lt;Guid, WorkItemStatus?&gt;(string, Guid, WorkItemStatus?).
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400_LogsWarningNotError()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("WorkItem not in a transitionable state", null, System.Net.HttpStatusCode.BadRequest));

        // Explicit null setup — null → terminal/not-found branch → one Warning with (Guid, WorkItemStatus?)
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemStatus?)null);

        // Inject a mock logger so we can verify log level calls
        var mockLogger = new Mock<Serilog.ILogger>();
        // ForContext<T>() is called in the constructor — set it up to return the mock itself
        // so all log calls go to the same mock instance and can be verified.
        mockLogger.Setup(l => l.ForContext<ReconciliationLoop>()).Returns(mockLogger.Object);

        var loop = CreateLoop(mockLogger.Object);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // The 400-catch emits Warning<Guid, WorkItemStatus?> — the two-parameter overload used
        // by the "terminal or not found" branch. Verify the correct WorkItem ID is present.
        mockLogger.Verify(
            l => l.Warning(It.IsAny<string>(), It.Is<Guid>(g => g == id), It.IsAny<WorkItemStatus?>()),
            Times.Once,
            "A 400-rejected completion must log at Warning level, not Error");

        // Must NOT emit any Error for the 400 case
        mockLogger.Verify(
            l => l.Error(It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>()),
            Times.Never,
            "A 400-rejected completion must NOT log at Error level");
    }

    /// <summary>
    /// AC: the 400-caching behaviour applies to Failed K8s jobs as well as Succeeded jobs —
    /// both phases call the same HandleJobCompletedAsync method.
    ///
    /// For a failed job, HandleJobAsync calls ClassifyJobFailureReasonAsync BEFORE
    /// HandleJobCompletedAsync — so GetStatusAsync is called twice when a 400 occurs:
    ///   Call #1: ClassifyJobFailureReasonAsync (determines InfrastructureFailure vs AgentError)
    ///   Call #2: HandleJobCompletedAsync 400-catch (determines whether to cache)
    /// SetupSequence is used to give each call an explicit return value and prevent
    /// silent breakage if mock defaults change.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400_ForFailedJob_ItemIsCached()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, failed: true);


        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("WorkItem not in a transitionable state", null, System.Net.HttpStatusCode.BadRequest));

        // Two GetStatusAsync calls happen for a failed job that receives a 400:
        //   Call #1 (ClassifyJobFailureReasonAsync): returns Running → AgentError classification.
        //   Call #2 (HandleJobCompletedAsync 400-catch): returns null (item cleaned up) → cache.
        _workItemClient.SetupSequence(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running)          // call #1: classification → AgentError
            .ReturnsAsync((WorkItemStatus?)null);          // call #2: 400-catch → terminal/null → cache

        var loop = CreateLoop();

        // First cycle receives 400 — must cache (null status → terminal branch)
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        // Second cycle — ID must be cached, no retry
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Confirm both GetStatusAsync calls were made (classification + 400-catch)
        _workItemClient.Verify(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // ─── 400-rejection: issue #3041 — conditional caching based on WorkItem state ──

    /// <summary>
    /// AC1 (issue #3041): A WorkItem in Pending state that receives a 400 is NOT cached.
    /// The next reconciliation cycle retries the completion.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndWorkItemIsPending_ItemNotCached_NextCycleRetries()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        // First call throws 400; second call succeeds (dispatch path committed by second cycle)
        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest))
            .ReturnsAsync(true);

        // WorkItem is still Pending — the 400 was a pre-Running race; must NOT cache
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Pending);

        var loop = CreateLoop();

        // First cycle — 400 received, Pending status confirmed, ID must NOT be cached
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        // Second cycle — ID was not cached, retry fires and succeeds
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // PostStatusAsync called twice: once for the rejected 400, once for the successful retry
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Exactly(2));

        // GetStatusAsync called once — only during the 400-catch (no classification for succeeded jobs)
        _workItemClient.Verify(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC1 (issue #3041): A WorkItem in Dispatched state that receives a 400 is NOT cached.
    /// The next reconciliation cycle retries the completion.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndWorkItemIsDispatched_ItemNotCached_NextCycleRetries()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest))
            .ReturnsAsync(true);

        // WorkItem is Dispatched — pre-Running, must NOT cache
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Dispatched);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Exactly(2));

        // TODO: [WARNING] Add GetStatusAsync call-count verification (Times.Once) to confirm the
        // Dispatched non-caching path actually went through GetStatusAsync. Without this, a regression
        // that removes the GetStatusAsync call in the 400-catch would still pass this test because
        // PostStatusAsync would be retried on the second cycle anyway (no caching = retry fires).
        // Mirrors the Times.Once assertion present in the structurally identical Pending test.
    }

    /// <summary>
    /// Defensive case (issue #3041): A WorkItem in Running state that receives a 400 is NOT
    /// cached. Running→Succeeded is valid so a 400 here is unexpected state; retrying is safer.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndWorkItemIsRunning_ItemNotCached_NextCycleRetries()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest))
            .ReturnsAsync(true);

        // WorkItem is Running — non-terminal, must NOT cache
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Exactly(2));

        // TODO: [WARNING] Add GetStatusAsync call-count verification (Times.Once) to confirm the
        // Running non-caching path actually went through GetStatusAsync. Without this, a regression
        // that removes the GetStatusAsync call in the 400-catch would still pass because PostStatusAsync
        // would be retried on the second cycle regardless (no caching = retry fires).
    }

    /// <summary>
    /// AC3 (issue #3041): A WorkItem already in a terminal state that receives a 400 IS cached
    /// to prevent redundant processing.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndWorkItemIsTerminal_ItemIsCached_NextCycleDoesNotRetry()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest))
            .ThrowsAsync(new InvalidOperationException("PostStatusAsync called a second time — must have been cached"));

        // WorkItem is already terminal (Succeeded) — cache to suppress retry
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Succeeded);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // PostStatusAsync called exactly once — ID was cached after terminal-status confirmed
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// AC3 (issue #3041): null GetStatusAsync result (WorkItem not found) IS treated as terminal
    /// and the WorkItem ID is cached to prevent redundant retries.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndGetStatusReturnsNull_ItemIsCached()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest))
            .ThrowsAsync(new InvalidOperationException("PostStatusAsync called a second time — must have been cached"));

        // null → item not found / cleaned up → treat as terminal → cache
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemStatus?)null);

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// Conservative case (issue #3041): when GetStatusAsync throws after a 400,
    /// the WorkItem ID is NOT cached and the next cycle retries (both the status query and POST).
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndGetStatusThrows_ItemNotCached_NextCycleRetries()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        // First call to PostStatusAsync throws 400; second call succeeds
        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest))
            .ReturnsAsync(true);

        // GetStatusAsync throws (transient error) — conservative: do NOT cache
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("network error"));

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // PostStatusAsync called twice: first cycle (400 → GetStatus throws → not cached),
        // second cycle (retry succeeds)
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Exactly(2));

        // TODO: [WARNING] Add GetStatusAsync call-count verification (Times.Once) to confirm the
        // throws-path actually invoked GetStatusAsync. Without this, if the GetStatusAsync call is
        // accidentally removed from the 400-catch block, no exception is thrown, the 400 block would
        // still not cache (different code path), and PostStatusAsync would still be called twice —
        // the test would pass vacuously without exercising the intended throw.
    }

    /// <summary>
    /// AC4 (issue #3041): Warning is logged with the correct WorkItem ID in the non-caching branch
    /// (pre-Running state). The Warning must identify the WorkItem ID — not just any Guid.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndPending_LogsWarningWithWorkItemId()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest));

        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Pending);

        var mockLogger = new Mock<Serilog.ILogger>();
        mockLogger.Setup(l => l.ForContext<ReconciliationLoop>()).Returns(mockLogger.Object);

        var loop = CreateLoop(mockLogger.Object);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Warning<Guid, WorkItemStatus?> is emitted for the non-caching branch with the specific ID
        mockLogger.Verify(
            l => l.Warning(
                It.IsAny<string>(),
                It.Is<Guid>(g => g == id),
                It.IsAny<WorkItemStatus?>()),
            Times.Once,
            "Must log Warning with the correct WorkItem ID in the non-caching (pre-Running) branch");

        mockLogger.Verify(
            l => l.Error(It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>()),
            Times.Never,
            "Must NOT log Error for a 400 rejection");
    }

    /// <summary>
    /// AC4 (issue #3041): Warning is logged with the correct WorkItem ID in the caching branch
    /// (terminal state). The Warning must identify the WorkItem ID — not just any Guid.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturns400AndTerminal_LogsWarningWithWorkItemId()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest));

        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Failed);

        var mockLogger = new Mock<Serilog.ILogger>();
        mockLogger.Setup(l => l.ForContext<ReconciliationLoop>()).Returns(mockLogger.Object);

        var loop = CreateLoop(mockLogger.Object);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Warning<Guid, WorkItemStatus?> is emitted for the caching branch with the specific ID
        mockLogger.Verify(
            l => l.Warning(
                It.IsAny<string>(),
                It.Is<Guid>(g => g == id),
                It.IsAny<WorkItemStatus?>()),
            Times.Once,
            "Must log Warning with the correct WorkItem ID in the caching (terminal) branch");

        mockLogger.Verify(
            l => l.Error(It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Guid>()),
            Times.Never,
            "Must NOT log Error for a 400 rejection");
    }

    /// <summary>
    /// Two-call interaction guard (issue #3041): for a failed job that receives a 400, both
    /// ClassifyJobFailureReasonAsync (call #1) and HandleJobCompletedAsync's 400-catch (call #2)
    /// call GetStatusAsync. Verifies GetStatusAsync is called exactly twice and each call's
    /// return value is consumed correctly.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenFailedJobPostStatusReturns400AndWorkItemIsTerminal_TwoGetStatusCallsMade()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, failed: true);


        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest))
            .ThrowsAsync(new InvalidOperationException("PostStatusAsync called a second time — must have been cached"));

        // Two GetStatusAsync calls:
        //   Call #1 (ClassifyJobFailureReasonAsync): Running → AgentError classification
        //   Call #2 (HandleJobCompletedAsync 400-catch): Succeeded → terminal → cache
        _workItemClient.SetupSequence(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WorkItemStatus.Running)       // #1 classification → AgentError
            .ReturnsAsync(WorkItemStatus.Succeeded);    // #2 400-catch → terminal → cache

        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);   // 400 → two GetStatus calls → cached
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);   // second cycle → ID cached → skip

        // PostStatusAsync once: 400 on first cycle; second cycle is skipped because ID is cached
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Exactly two GetStatusAsync calls: classification + 400-catch
        _workItemClient.Verify(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    /// <summary>
    /// Regression guard: a transient 5xx HttpRequestException must NOT be treated like a 400 —
    /// the WorkItem ID must not be cached and the next cycle must retry.
    /// Verifies acceptance criterion: "Transient HTTP errors (5xx) continue to be retried as before."
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusThrows5xx_ItemNotCached_NextCycleStillRetries()
    {
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = MakeJob(jobName, id, succeeded: true);


        // First call throws a 500 (transient); second call succeeds
        _workItemClient.SetupSequence(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Internal server error", null, System.Net.HttpStatusCode.InternalServerError))
            .ReturnsAsync(true);

        var loop = CreateLoop();

        // First cycle — 5xx is not cached, item must be retried next cycle
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        // Second cycle — ID was NOT cached after the 5xx, so the POST is retried and succeeds
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // PostStatusAsync called twice: once for the 5xx (not cached), once for the success
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Succeeded"),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    // ─── OperationCanceledException propagation (Issue #3236) ─────────────────

    // TODO: [WARNING] The seven OCE-propagation tests below each verify only that OCE *propagates*.
    // They do not verify the complementary behaviour: that a non-OCE exception (e.g. InvalidOperationException)
    // at the same catch site is still *caught* and causes the method to return normally. Without that
    // counterpart, a regression that removes the `when` filter entirely would still pass all seven tests
    // (the bare catch would re-swallow everything, so OCE would still not propagate — wait, actually the
    // test would fail, but through a different mechanism). More precisely: if the filter is accidentally
    // removed, non-OCE exceptions would propagate unexpectedly and break the "skip this cycle" contract.
    // Consider adding one complementary test per method asserting that a plain InvalidOperationException
    // from e.g. ListJobsAsync causes ReconcileOnceAsync to return normally without throwing.
    // (Review finding: DotNetSpecialist [WARNING] and TestQualityReviewer [WARNING])

    /// <summary>
    /// <summary>
    /// Issue #3236 / Issue #4020: <see cref="ReconciliationLoop.FetchManagedJobsAsync"/> is now the
    /// single point where the managed-by label selector calls <c>ListJobsAsync</c>.
    /// An OperationCanceledException from that call must propagate to the caller
    /// (ReconciliationService.OnPollCycleAsync) so the leadership cycle can be aborted cleanly.
    /// </summary>
    [Fact]
    public async Task FetchManagedJobsAsync_WhenListJobsThrowsOce_PropagatesOperationCanceledException()
    {
        _k8sClient.Setup(c => c.ListJobsAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var loop = CreateLoop();

        // OCE must propagate — must NOT be swallowed and silently skipped
        var act = async () => await loop.FetchManagedJobsAsync(CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// Issue #3236: When GetActiveAsync throws OperationCanceledException, EnforceTimeoutsAsync
    /// must propagate it rather than swallowing it with the bare catch block.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenGetActiveThrowsOce_PropagatesOperationCanceledException()
    {
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var loop = CreateLoop();

        var act = async () => await loop.EnforceTimeoutsAsync(CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// Issue #3236: When GetActiveAsync throws OperationCanceledException,
    /// EnforceDispatchedTimeoutAsync must propagate it (first catch, line 272).
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenGetActiveThrowsOce_PropagatesOperationCanceledException()
    {
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var loop = CreateLoop();

        var act = async () => await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// Issue #3236 / Issue #4020: <see cref="ReconciliationLoop.FetchManagedJobsAsync"/> is now the
    /// single point where the managed-by selector calls <c>ListJobsAsync</c> — previously it was also
    /// called inside <c>EnforceDispatchedTimeoutAsync</c>. A non-OCE exception from <c>GetActiveAsync</c>
    /// is swallowed; verify that <c>EnforceDispatchedTimeoutAsync</c> remains resilient when
    /// <c>GetActiveAsync</c> throws a transient non-OCE exception.
    /// </summary>
    [Fact]
    public async Task EnforceDispatchedTimeout_WhenGetActiveThrows_DoesNotPropagateNonOce()
    {
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("DB unavailable"));

        var loop = CreateLoop();

        // Non-OCE from GetActiveAsync must be swallowed — the method must not propagate it
        var act = async () => await loop.EnforceDispatchedTimeoutAsync(new V1JobList { Items = [] }, CancellationToken.None);
        await act.Should().NotThrowAsync(
            "non-OCE exceptions from GetActiveAsync must be swallowed so a DB blip does not abort the leadership cycle");

        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>
    /// Issue #3236: When GetStatusAsync throws OperationCanceledException inside
    /// ClassifyJobFailureReasonAsync, the OCE must propagate through HandleJobAsync
    /// and out of ReconcileOnceAsync rather than being swallowed and returning AgentError.
    /// Must use a FAILED job to enter the JobPhaseFailed branch where GetStatusAsync is called.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenClassifyJobFailureReasonThrowsOce_PropagatesOperationCanceledException()
    {
        var id = Guid.NewGuid();
        var job = MakeJob($"caa-agent-{id:N}"[..21], id, failed: true);


        // OCE thrown from GetStatusAsync inside ClassifyJobFailureReasonAsync
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        // TODO: [WARNING] The GetStatusAsync mock above is shared with HandleJobCompletedAsync.
        // If a regression re-introduces OCE-swallowing in ClassifyJobFailureReasonAsync (i.e. the
        // `when` filter is removed), the OCE would be consumed there, and HandleJobCompletedAsync
        // would proceed to call PostStatusAsync (not mocked), throwing a MockException rather than
        // the expected OperationCanceledException. The test would still fail, but with a confusing
        // MockException diagnostic rather than a clear assertion message. Consider also mocking
        // PostStatusAsync to throw OperationCanceledException to make regression failure messages
        // unambiguous and pinpoint the correct site. (Review finding: TestQualityReviewer [WARNING])

        var loop = CreateLoop();

        var act = async () => await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>
    /// Issue #3236: When GetStatusAsync throws OperationCanceledException inside the
    /// HandleJobCompletedAsync 400-path inner catch, the OCE must propagate out of
    /// ReconcileOnceAsync rather than returning false.
    /// Must use a SUCCEEDED job so that ClassifyJobFailureReasonAsync is NOT called first
    /// (a failed job would call GetStatusAsync for classification before HandleJobCompletedAsync
    /// is reached, consuming the OCE throw at the wrong site).
    /// </summary>
    [Fact]
    public async Task HandleJobCompleted_When400AndGetStatusThrowsOce_PropagatesOperationCanceledException()
    {
        var id = Guid.NewGuid();
        // Use a SUCCEEDED job — ClassifyJobFailureReasonAsync is only called for failed jobs.
        // Using a succeeded job routes directly into HandleJobCompletedAsync without any
        // prior GetStatusAsync call, so the OCE throw is consumed by the correct inner catch.
        var job = MakeJob($"caa-agent-{id:N}"[..21], id, succeeded: true);


        // PostStatusAsync throws 400 to enter the outer HttpRequestException when-filter catch
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("rejected", null, System.Net.HttpStatusCode.BadRequest));

        // GetStatusAsync inside the 400-catch throws OCE — must propagate
        _workItemClient.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var loop = CreateLoop();

        var act = async () => await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // TODO: [WARNING] This test verifies that OCE propagates from PostStatusAsync's terminal catch
    // but lacks a complementary test asserting that a non-OCE exception (e.g. InvalidOperationException)
    // thrown by PostStatusAsync is still *caught* and causes ReconcileOnceAsync to return normally
    // without throwing. Without that counterpart, a regression that removes the `when (ex is not
    // OperationCanceledException)` filter and instead re-raises all exceptions would still pass this test.
    // Add: HandleJobCompleted_WhenPostStatusThrowsNonOce_CompletesNormally asserting ReconcileOnceAsync
    // does NOT throw when PostStatusAsync throws InvalidOperationException.
    // (Review finding: TestQualityReviewer [WARNING])

    /// <summary>
    /// Issue #3281: When PostStatusAsync throws OperationCanceledException inside
    /// HandleJobCompletedAsync's main try block, the OCE must propagate out of
    /// ReconcileOnceAsync rather than being caught by the terminal catch, logged as an
    /// Error, and returning false.
    /// Must use a SUCCEEDED job to avoid entering ClassifyJobFailureReasonAsync (which also
    /// calls GetStatusAsync) — using a failed job would risk consuming the OCE at the wrong site.
    /// CancellationToken.None is passed to ReconcileOnceAsync because the OCE is injected via
    /// the PostStatusAsync mock directly; the filter fix is type-based, not token-state-based.
    /// </summary>
    [Fact]
    public async Task HandleJobCompleted_WhenPostStatusThrowsOce_PropagatesOperationCanceledException()
    {
        var id = Guid.NewGuid();
        var job = MakeJob($"caa-agent-{id:N}"[..21], id, succeeded: true);


        // PostStatusAsync throws OCE — must propagate, NOT be caught by the terminal catch
        _workItemClient.Setup(c => c.PostStatusAsync(It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());

        var loop = CreateLoop();

        var act = async () => await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);
        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── ResolveJobNameAsync: label-query throws → exception caught, deletion skipped ─

    /// <summary>
    /// When <c>ListJobsAsync</c> throws while resolving a K8s Job name via label selector
    /// (legacy WorkItem with null <c>K8sJobName</c>), the exception must be caught (lines 570-574)
    /// and the job name resolved as null — deletion is skipped.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenLegacyItemK8sLabelQueryThrows_ExceptionIsSwallowed_DeletionSkipped()
    {
        const int itemTimeoutSeconds = 1800;
        var itemId = Guid.NewGuid();

        var timeoutItem = new ActiveWorkItemDto
        {
            Id = itemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 5)),
            AgentSelector = "kiro,dotnet",
            IssueIdentifier = "owner/repo#77",
            K8sJobName = null,       // triggers label-based resolution path
            TimeoutSeconds = itemTimeoutSeconds
        };

        // Return the timed-out item from GetActiveAsync
        _workItemClient.Setup(c => c.GetActiveAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([timeoutItem]);

        // PostStatusAsync succeeds — timeout enforcement can proceed
        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // The label query throws — this exercises the catch block at lines 570-574
        _k8sClient.Setup(c => c.ListJobsAsync(
                _options.Namespace,
                $"caa/work-item-id={itemId}",
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("K8s label query failed"));

        var loop = CreateLoop();

        // Act — must NOT throw; ResolveJobNameAsync's catch block swallows the exception
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // PostStatusAsync was called (timeout enforcement proceeded to completion)
        _workItemClient.Verify(c => c.PostStatusAsync(
            itemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"),
            It.IsAny<CancellationToken>()), Times.Once,
            "Timeout enforcement must succeed: PostStatusAsync called even when label-query ListJobsAsync throws");

        // Deletion must NOT have been called (job name was null after the catch)
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never,
            "No K8s Job deletion when ResolveJobNameAsync catches a label-query exception and returns null");
    }

    // ─── FailTimedOutItemAsync: cancellation propagates; error is logged ──────

    /// <summary>
    /// Issue #3881: When the cancellation token is cancelled while <c>FailTimedOutItemAsync</c>
    /// attempts to delete the K8s Job, the <see cref="OperationCanceledException"/> must
    /// propagate out of <see cref="ReconciliationLoop.EnforceTimeoutsAsync"/> rather than
    /// being caught and logged at Error.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenDeleteJobCancelled_PropagatesOceAndNoErrorLogged()
    {
        const int itemTimeoutSeconds = 1800;
        var itemId = Guid.NewGuid();
        var jobName = $"caa-agent-{itemId:N}"[..21];

        var timedOutItem = new ActiveWorkItemDto
        {
            Id = itemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 5)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = jobName
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([timedOutItem]);

        _workItemClient.Setup(c => c.PostStatusAsync(
                itemId, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var cts = new CancellationTokenSource();

        // DeleteJobAsync cancels the token and throws the resulting OCE
        _k8sClient
            .Setup(c => c.DeleteJobAsync(jobName, _options.Namespace, It.IsAny<CancellationToken>()))
            .Returns(async (string _, string _, CancellationToken _) =>
            {
                await cts.CancelAsync();
                throw new OperationCanceledException(cts.Token);
            });

        var mockLogger = new Mock<Serilog.ILogger>();
        mockLogger.Setup(l => l.ForContext<ReconciliationLoop>()).Returns(mockLogger.Object);

        var loop = CreateLoop(mockLogger.Object);

        // OCE must propagate — not be swallowed as an Error
        var act = async () => await loop.EnforceTimeoutsAsync(cts.Token);
        await act.Should().ThrowAsync<OperationCanceledException>(
            "OCE with a cancelled token must propagate out of FailTimedOutItemAsync");

        // No Error must be logged for the 'Failed to process timeout' path
        // Serilog resolves Error(ex, "...{Id}", guid) to Error<Guid>
        mockLogger.Verify(
            l => l.Error(It.IsAny<Exception>(), It.Is<string>(s => s.Contains("Failed to process timeout")),
                It.IsAny<Guid>()),
            Times.Never,
            "FailTimedOutItemAsync must not log Error when cancellation triggers the OCE");
    }

    /// <summary>
    /// Paired positive test: a non-cancellation failure in <c>FailTimedOutItemAsync</c>'s
    /// Job delete must still be logged at Error.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenDeleteJobFailsNonCancellation_ErrorIsLogged()
    {
        const int itemTimeoutSeconds = 1800;
        var itemId = Guid.NewGuid();
        var jobName = $"caa-agent-{itemId:N}"[..21];

        var timedOutItem = new ActiveWorkItemDto
        {
            Id = itemId,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-(itemTimeoutSeconds + 5)),
            AgentSelector = "dotnet10,opencode",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = jobName
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([timedOutItem]);

        _workItemClient.Setup(c => c.PostStatusAsync(
                itemId, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // KubernetesJobDeleteHelper swallows non-404 errors with Warning; the outer catch in
        // FailTimedOutItemAsync only fires if PostStatusAsync or ResolveJobNameAsync throw.
        // Arrange PostStatusAsync to throw a non-cancellation exception so FailTimedOutItemAsync's
        // catch fires with a non-OCE exception — verifying the Error log path.
        _workItemClient.Setup(c => c.PostStatusAsync(
                itemId, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("DB transient failure"));

        var mockLogger = new Mock<Serilog.ILogger>();
        mockLogger.Setup(l => l.ForContext<ReconciliationLoop>()).Returns(mockLogger.Object);

        var loop = CreateLoop(mockLogger.Object);

        // Must NOT throw — exception is swallowed by FailTimedOutItemAsync's catch
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Error must be logged for the non-cancellation failure
        // Serilog resolves Error(ex, "...{Id}", guid) to Error<Guid>
        mockLogger.Verify(
            l => l.Error(It.IsAny<Exception>(), It.Is<string>(s => s.Contains("Failed to process timeout")),
                It.IsAny<Guid>()),
            Times.Once,
            "FailTimedOutItemAsync must log Error for non-cancellation failures");
    }

}

// ─── Metric / telemetry tests ─────────────────────────────────────────────────
// These tests use MeterListener directly (IDisposable).
// The static WorkDistributionTelemetry.Meter and PipelineTelemetry.Meter are process-wide.
// ReconciliationLoop tests now use TestMeterFactory for isolated instrument capture.
// A MeterListener on the static meters checks that the loop emits no run-level metrics,
// which the API records.
// Serialized with ReconciliationLoopTests via [Collection("Metrics")] to prevent parallel
// test runs from bleeding pipeline.jobs.failed emissions into this class's _pipelineCounters bag.
[Collection("Metrics")]
public sealed class ReconciliationLoopMetricTests : IDisposable
{
    private readonly Mock<IPipelineApiWorkItemClient> _workItemClient = new();
    private readonly Mock<IKubernetesJobClient> _k8sClient = new();
    private readonly DispatchServiceOptions _options;

    private readonly TestMeterFactory _workDistFactory = new();
    private readonly TestMeterFactory _pipelineFactory = new();

    private readonly MeterListener _listener = new();

    // WorkDistribution meter recordings on the static meter: (InstrumentName, DoubleValue, LongValue, AgentSelector)
    private readonly ConcurrentBag<(string InstrumentName, double DoubleValue, long LongValue, string? AgentSelector)> _recordings = [];

    // Pipeline meter recordings on the static meter
    private readonly ConcurrentBag<(string InstrumentName, long Value, List<KeyValuePair<string, object?>> Tags)> _pipelineCounters = [];
    private readonly ConcurrentBag<(string InstrumentName, double Value, List<KeyValuePair<string, object?>> Tags)> _pipelineHistograms = [];

    public ReconciliationLoopMetricTests()
    {
        _options = new DispatchServiceOptions
        {
            Namespace = "test-ns",
            ChatPodConnectTimeoutSeconds = 120
        };

        // Default: no active K8s jobs
        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [] });

        // Default: no active work items
        _workItemClient.Setup(c => c.GetActiveAsync(It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        // Enable the static meters
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == WorkDistributionTelemetry.MeterName ||
                instrument.Meter.Name == PipelineTelemetry.SourceName)
                listener.EnableMeasurementEvents(instrument);
        };

        // Capture Histogram<double> recordings
        _listener.SetMeasurementEventCallback<double>((instrument, measurement, tags, _) =>
        {
            if (instrument.Meter.Name == WorkDistributionTelemetry.MeterName)
            {
                string? selector = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "agent_selector") { selector = tag.Value?.ToString(); break; }
                }
                _recordings.Add((instrument.Name, measurement, 0L, selector));
            }
            else if (instrument.Meter.Name == PipelineTelemetry.SourceName)
            {
                var tagList = new List<KeyValuePair<string, object?>>();
                foreach (var tag in tags) tagList.Add(tag);
                _pipelineHistograms.Add((instrument.Name, measurement, tagList));
            }
        });

        // Capture Counter<long> recordings
        _listener.SetMeasurementEventCallback<long>((instrument, measurement, tags, _) =>
        {
            if (instrument.Meter.Name == WorkDistributionTelemetry.MeterName)
            {
                string? selector = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "agent_selector") { selector = tag.Value?.ToString(); break; }
                }
                _recordings.Add((instrument.Name, 0d, measurement, selector));
            }
            else if (instrument.Meter.Name == PipelineTelemetry.SourceName)
            {
                var tagList = new List<KeyValuePair<string, object?>>();
                foreach (var tag in tags) tagList.Add(tag);
                _pipelineCounters.Add((instrument.Name, measurement, tagList));
            }
        });

        _listener.Start();
    }

    public void Dispose()
    {
        _listener.Dispose();
        _workDistFactory.Dispose();
        _pipelineFactory.Dispose();
        GC.SuppressFinalize(this);
    }

    private ReconciliationLoop CreateLoop() =>
        new(_workItemClient.Object, _k8sClient.Object, _options,
            pipelineMeterFactory: _pipelineFactory,
            workDistMeterFactory: _workDistFactory);

    // ─── AC: retrying Job with an OOM-killed pod → agent_pod_failures counter ──

    [Fact]
    public async Task ReconcileOnce_RetryingJobWithOomKilledPod_IncrementsAgentPodFailures()
    {
        // Arrange: a Job between pods — Failed > 0, Active > 0, no terminal condition.
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = jobName,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus { Failed = 1, Active = 1 }
        };
        var pod = new V1Pod
        {
            Metadata = new V1ObjectMeta { Name = "pod-1" },
            Status = new V1PodStatus
            {
                ContainerStatuses =
                [
                    new V1ContainerStatus
                    {
                        Name = JobSpecBuilder.AgentContainerName,
                        State = new V1ContainerState
                        {
                            Terminated = new V1ContainerStateTerminated
                            {
                                ExitCode = 137,
                                Reason = "OOMKilled",
                                FinishedAt = DateTime.UtcNow
                            }
                        }
                    }
                ]
            }
        };

        _k8sClient.Setup(c => c.ListPodsAsync("test-ns", $"batch.kubernetes.io/job-name={jobName}", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1PodList { Items = [pod] });

        using var collector = new MetricCollector<long>(
            _workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.agent_pod_failures");

        // Act
        await CreateLoop().ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Assert
        collector.GetMeasurementSnapshot().Should().ContainSingle(
            m => m.Value == 1L && m.Tags.Contains(new KeyValuePair<string, object?>("reason", "OOMKilled")));
    }

    // ─── AC: DispatchedAt = UtcNow - 30s → enforcement skipped, canary incremented ──

    [Fact]
    public async Task EnforceTimeouts_WhenExecutionAgeLessThan60s_SkipsEnforcementAndIncrementsCanaryCounter()
    {
        // Arrange
        var item = new ActiveWorkItemDto
        {
            Id = Guid.NewGuid(),
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-30),
            AgentSelector = "test",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = 1800 // global default
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        using var canaryCollector = new MetricCollector<long>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_canary_violations");
        using var ageCollector = new MetricCollector<double>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_execution_age_seconds");

        // Act
        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Assert — enforcement must be skipped
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
        _k8sClient.Verify(c => c.DeleteJobAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        // Assert — canary counter incremented with correct tag
        canaryCollector.GetMeasurementSnapshot().Should().Contain(
            m => m.Value == 1L && m.Tags.Contains(new KeyValuePair<string, object?>("agent_selector", "test")),
            "timeout_canary_violations must be incremented by 1 with agent_selector=test");

        // Assert — execution age histogram recorded (≈ 30s)
        ageCollector.GetMeasurementSnapshot().Should().Contain(
            m => m.Value >= 25.0 && m.Value < 60.0 && m.Tags.Contains(new KeyValuePair<string, object?>("agent_selector", "test")),
            "timeout_execution_age_seconds must record ≈ 30s for a 30s-old work item");
    }

    // ─── AC: DispatchedAt = UtcNow - 7200s → enforcement proceeds, canary not incremented ──

    [Fact]
    public async Task EnforceTimeouts_WhenExecutionAgeAtOrAbove60s_ProceedsNormally_NoCanaryIncrement()
    {
        // Arrange
        var id = Guid.NewGuid();
        const int itemTimeoutSeconds = 1800; // global default (30 min)
        var item = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-7200),
            AgentSelector = "test",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);
        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var canaryCollector = new MetricCollector<long>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_canary_violations");
        using var ageCollector = new MetricCollector<double>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_execution_age_seconds");

        // Act
        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Assert — enforcement must proceed
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Assert — canary counter NOT incremented
        canaryCollector.GetMeasurementSnapshot().Should().BeEmpty(
            "timeout_canary_violations must not be incremented when execution age >= 60s");

        // Assert — execution age histogram recorded (≈ 7200s)
        ageCollector.GetMeasurementSnapshot().Should().Contain(
            m => m.Value >= 3600.0 && m.Tags.Contains(new KeyValuePair<string, object?>("agent_selector", "test")),
            "timeout_execution_age_seconds must record ≈ 7200s");
    }

    // ─── AC: DispatchedAt = null, within grace window → skipped, no metrics recorded ──

    /// <summary>
    /// A null-DispatchedAt item within the grace window is skipped via an explicit
    /// <c>continue</c> BEFORE <c>_timeoutExecutionAge.Record</c> and the canary guard.
    /// Neither the age histogram nor the canary counter must fire for expected grace-window
    /// deferrals — the canary metric signals INV-001 (wrong timestamp anchor bugs), not
    /// intentional deferrals. Recording here would pollute the signal and mask real bugs.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenDispatchedAtIsNull_WithinGraceWindow_RecordsNoMetrics()
    {
        // Arrange
        var id = Guid.NewGuid();
        var item = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-60), // within default 3600s grace window
            AgentSelector = "test",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        using var canaryCollector = new MetricCollector<long>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_canary_violations");
        using var ageCollector = new MetricCollector<double>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_execution_age_seconds");

        // Act
        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Assert — enforcement must NOT proceed (item is skipped by grace-window check, not timed out)
        _workItemClient.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);

        // Assert — canary counter must NOT be incremented for expected grace-window deferrals.
        // The continue fires before the canary guard, so _timeoutCanaryViolations is not touched.
        canaryCollector.GetMeasurementSnapshot().Should().BeEmpty(
            "timeout_canary_violations must not be incremented for within-grace-window null-DispatchedAt items — " +
            "the canary metric signals INV-001 (wrong timestamp anchor bugs), not intentional deferrals");

        // Assert — execution age histogram must NOT be recorded (continue fires before Record call).
        ageCollector.GetMeasurementSnapshot().Should().BeEmpty(
            "timeout_execution_age_seconds must not record anything for within-grace-window items — " +
            "the continue fires before _timeoutExecutionAge.Record()");
    }

    // ─── AC: DispatchedAt = null, beyond grace window → records CreatedAt age, no canary ──

    /// <summary>
    /// A null-DispatchedAt item beyond the grace window is escalated: CreatedAt becomes the
    /// timeout anchor, <c>_timeoutExecutionAge</c> records the created age (not 0), and the
    /// canary counter must NOT be incremented because the age is well above 60s.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_NullDispatchedAt_BeyondGraceWindow_RecordsCreatedAtAgeAndNoCanaryViolation()
    {
        // Arrange
        const int graceWindowSeconds = 3600; // matches DispatchServiceOptions default
        var id = Guid.NewGuid();
        var item = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-(graceWindowSeconds + 1)),
            AgentSelector = "test",
            IssueIdentifier = "owner/repo#1",
            K8sJobName = "caa-test-beyond-grace",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);
        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var canaryCollector = new MetricCollector<long>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_canary_violations");
        using var ageCollector = new MetricCollector<double>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_execution_age_seconds");

        // Act
        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Assert — enforcement must proceed (item is force-failed)
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Assert — canary counter NOT incremented (createdAgeSeconds >> 60s, so canary guard does not fire)
        canaryCollector.GetMeasurementSnapshot().Should().BeEmpty(
            "timeout_canary_violations must not be incremented when null-DispatchedAt item is beyond grace window — " +
            "createdAgeSeconds > graceWindowSeconds >= 60s means the canary guard does not fire");

        // Assert — execution age histogram records the created age (≈ graceWindowSeconds + 1s, not 0)
        // TODO [WARNING]: lower-bound check (>= graceWindowSeconds) is correct but there is no upper-
        // bound check. A broken implementation that records an arbitrarily large value would still pass
        // this assertion. Add an upper bound such as m.Value < graceWindowSeconds + 60 to turn this into
        // a meaningful regression guard. (TestQualityReviewer review [WARNING])
        ageCollector.GetMeasurementSnapshot().Should().ContainSingle(
            m => m.Value >= graceWindowSeconds
                 && m.Tags.Contains(new KeyValuePair<string, object?>("agent_selector", "test")),
            $"timeout_execution_age_seconds must record the created age (≥ {graceWindowSeconds}s), not 0");
    }

    [Fact]
    public async Task ReconcileOnceAsync_SucceededJob_EmitsNoRunMetrics()
    {
        // Issue #2967: ReconcileOnceAsync no longer emits pipeline.jobs.completed;
        // it only triggers the API via PostStatusAsync, which records the run metrics.
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var startTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var completionTime = startTime.AddSeconds(300);
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = jobName,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus
            {
                Succeeded = 1,
                StartTime = startTime,
                CompletionTime = completionTime,
                Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }]
            }
        };

        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [job] });

        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Issue #2967: pipeline.jobs.* must NOT be emitted from the JobController path.
        var completedCountBefore = _pipelineCounters.Count(r => r.InstrumentName == "pipeline.jobs.completed");
        var durationCountBefore = _pipelineHistograms.Count(r => r.InstrumentName == "pipeline.jobs.duration");

        // Act
        var loop = new ReconciliationLoop(_workItemClient.Object, _k8sClient.Object, _options);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Assert: pipeline.jobs.* must NOT be incremented (issue #2967)
        var completedCountAfter = _pipelineCounters.Count(r => r.InstrumentName == "pipeline.jobs.completed");
        var durationCountAfter = _pipelineHistograms.Count(r => r.InstrumentName == "pipeline.jobs.duration");
        (completedCountAfter - completedCountBefore).Should().Be(0,
            "ReconcileOnceAsync must NOT emit pipeline.jobs.completed (issue #2967 — metrics are in API)");
        (durationCountAfter - durationCountBefore).Should().Be(0,
            "ReconcileOnceAsync must NOT emit pipeline.jobs.duration (issue #2967 — metrics are in API)");
    }

    [Fact]
    public async Task ReconcileOnceAsync_FailedJob_DoesNotEmitPipelineJobsFailed()
    {
        // Issue #2967: pipeline.jobs.failed must not be emitted from the JobController path.
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = jobName,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus
            {
                Failed = 1,
                Conditions = [new V1JobCondition { Type = "Failed", Status = "True", Message = "BackoffLimitExceeded" }]
            }
        };

        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [job] });

        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var failedCountBefore = _pipelineCounters.Count(r => r.InstrumentName == "pipeline.jobs.failed");

        // Act
        var loop = new ReconciliationLoop(_workItemClient.Object, _k8sClient.Object, _options);
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        var failedCountAfter = _pipelineCounters.Count(r => r.InstrumentName == "pipeline.jobs.failed");
        (failedCountAfter - failedCountBefore).Should().Be(0,
            "ReconcileOnceAsync must NOT emit pipeline.jobs.failed from the JobController (issue #2967)");
    }

    // ─── Characterisation tests: canary-threshold overlap and null-CreatedAt metrics (Issue #2774) ──

    /// <summary>
    /// Characterisation test (Issue #2774 prerequisite, Gap 3):
    /// At TimeoutSeconds == 60 (the canary minimum), the canary guard
    /// (executionAgeSeconds &lt; 60) and the enforcement guard (executionAgeSeconds &lt; 60)
    /// share the same threshold. An item dispatched exactly 60s ago clears the canary guard
    /// (60 is not &lt; 60) and is immediately enforced. No canary counter must be incremented.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_WhenTimeoutIs60s_AndAgeIs60s_EnforcesWithoutCanary()
    {
        var id = Guid.NewGuid();
        const int itemTimeoutSeconds = 60; // == TimeoutCanaryMinAgeSeconds
        var item = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = DateTimeOffset.UtcNow.AddSeconds(-itemTimeoutSeconds), // age == 60s
            AgentSelector = "test",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = itemTimeoutSeconds,
            K8sJobName = "caa-canary-boundary"
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);
        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        using var canaryCollector = new MetricCollector<long>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_canary_violations");
        using var ageCollector = new MetricCollector<double>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_execution_age_seconds");

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Anti-vacuity: confirm the query ran.
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

        // Enforcement must proceed — age (60s) is not strictly less than timeout (60s).
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed" && u.FailureReason == "Timeout"),
            It.IsAny<CancellationToken>()), Times.Once);

        // Canary counter must NOT be incremented — age (60s) is not strictly less than 60.
        canaryCollector.GetMeasurementSnapshot().Should().BeEmpty(
            "timeout_canary_violations must not be incremented when execution age == TimeoutCanaryMinAgeSeconds (60s)");

        // Execution age histogram must have been recorded (≈ 60s).
        ageCollector.GetMeasurementSnapshot().Should().Contain(
            m => m.Value >= 55.0 && m.Value <= 65.0 && m.Tags.Contains(new KeyValuePair<string, object?>("agent_selector", "test")),
            "timeout_execution_age_seconds must record ≈ 60s for an item dispatched 60s ago");
    }

    /// <summary>
    /// Characterisation test (Issue #2774 prerequisite, Gap 4):
    /// A work item with both DispatchedAt and CreatedAt null must record no metrics —
    /// the grace-window return fires before _timeoutExecutionAge.Record and before the
    /// canary counter, so neither instrument must be touched.
    /// </summary>
    [Fact]
    public async Task EnforceTimeouts_NullDispatchedAt_NullCreatedAt_RecordsNoMetrics()
    {
        var id = Guid.NewGuid();
        var item = new ActiveWorkItemDto
        {
            Id = id,
            Status = WorkItemStatus.Running,
            DispatchedAt = null,
            CreatedAt = null, // null CreatedAt → age = 0.0 → always within grace window
            AgentSelector = "test",
            IssueIdentifier = "owner/repo#1",
            TimeoutSeconds = (int)PipelineConstants.DefaultAgentTimeout.TotalSeconds
        };

        _workItemClient.Setup(c => c.GetActiveAsync(
                It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);

        using var canaryCollector = new MetricCollector<long>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_canary_violations");
        using var ageCollector = new MetricCollector<double>(_workDistFactory, WorkDistributionTelemetry.MeterName, "workdistribution.timeout_execution_age_seconds");

        var loop = CreateLoop();
        await loop.EnforceTimeoutsAsync(CancellationToken.None);

        // Anti-vacuity guard: confirm the query ran and the loop processed the item.
        _workItemClient.Verify(c => c.GetActiveAsync(
            It.Is<int>(n => n == 60), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);

        // No metrics must be recorded — the WithinGrace return fires before Record or Add.
        canaryCollector.GetMeasurementSnapshot().Should().BeEmpty(
            "timeout_canary_violations must not be incremented when null-DispatchedAt + null-CreatedAt item is within grace window");
        ageCollector.GetMeasurementSnapshot().Should().BeEmpty(
            "timeout_execution_age_seconds must not be recorded when null-DispatchedAt + null-CreatedAt item is within grace window");
    }

    /// <summary>
    /// AC3 for issue #2802: when a K8s Failed Job is reconciled for an already-terminal work item
    /// (i.e. PostStatusAsync returns false / HTTP 204 No Content — idempotent no-op),
    /// HandleJobCompletedAsync must NOT emit any terminal metrics.
    ///
    /// This prevents double-counting the work item's terminal outcome: the Cancelled metric was
    /// already emitted when the item was first cancelled; the late Failed K8s callback must not
    /// add a second Failed metric entry.
    ///
    /// TODO: The symmetric case — K8s Succeeded job whose work item was already terminal (e.g.
    /// already Cancelled due to a race) — is not covered here. The if (transitioned) guard in
    /// HandleJobCompletedAsync applies equally to the Succeeded path; a regression that
    /// re-emits a Succeeded terminal metric for a no-op would not be caught by this test.
    /// Consider adding a ReconcileOnce_WhenPostStatusReturnsNoOp_ForAlreadyTerminalItem_SucceededJob
    /// variant to cover that path. See review finding (TestQualityReviewer) for issue #2802.
    /// </summary>
    [Fact]
    public async Task ReconcileOnce_WhenPostStatusReturnsNoOp_ForAlreadyTerminalItem_DoesNotEmitTerminalMetric()
    {
        // Arrange: a Failed K8s Job whose work item is already Cancelled (no-op path).
        var id = Guid.NewGuid();
        var jobName = $"caa-agent-{id:N}"[..21];
        var job = new V1Job
        {
            Metadata = new V1ObjectMeta
            {
                Name = jobName,
                Labels = new Dictionary<string, string>
                {
                    ["app.kubernetes.io/managed-by"] = "caa-orchestrator",
                    ["caa/work-item-id"] = id.ToString()
                }
            },
            Spec = new V1JobSpec { Template = new V1PodTemplateSpec { Spec = new V1PodSpec { Volumes = [] } } },
            Status = new V1JobStatus
            {
                Failed = 1,
                Conditions = [new V1JobCondition { Type = "Failed", Status = "True", Message = "BackoffLimitExceeded" }]
            }
        };

        _k8sClient.Setup(c => c.ListJobsAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new V1JobList { Items = [job] });

        // PostStatusAsync returns false: HTTP 204 No Content — the work item was already terminal
        // (e.g. Cancelled), so the API returns the idempotent no-op signal (issue #2802).
        _workItemClient.Setup(c => c.PostStatusAsync(
                It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        // Baseline: capture counts before the act so we isolate this test's emissions from
        // parallel tests that share the static meters.
        var outcomesCountBefore = _pipelineCounters.Count(r => r.InstrumentName == "pipeline.run.outcomes");

        // Act
        var loop = CreateLoop();
        await loop.ReconcileOnceAsync(new V1JobList { Items = [job] }, CancellationToken.None);

        // Assert 1: anti-vacuity — PostStatusAsync was called once (the no-op path was reached)
        _workItemClient.Verify(c => c.PostStatusAsync(
            id,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Failed"),
            It.IsAny<CancellationToken>()), Times.Once,
            "PostStatusAsync must still be called — the no-op must not skip the HTTP call");

        // Assert 2: no terminal metric emitted (the primary assertion for issue #2802) — the API
        // records run outcomes, and only for real transitions.
        var outcomesCountAfter = _pipelineCounters.Count(r => r.InstrumentName == "pipeline.run.outcomes");
        (outcomesCountAfter - outcomesCountBefore).Should().Be(0,
            "pipeline.run.outcomes must NOT be incremented by the JobController");
    }
}
