using AwesomeAssertions;
using CodingAgent.Api.Client;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace CodingAgent.Orchestration.UnitTests.Dispatch;

/// <summary>
/// Tests for KubernetesWorkDistributor.
/// Covers: DistributeAsync (success/failure), CancelJobAsync (success/BadRequest/exception/invalid GUID),
/// GetJobStatusAsync (all WorkItemStatus values, null, invalid GUID),
/// IsIssueDistributedAsync, GetActiveIssueIdentifiersAsync, ReconcileStuckItemsAsync.
/// </summary>
public sealed class KubernetesWorkDistributorTests
{
    private readonly Mock<IPipelineApiWorkItemClient> _client = new();
    private readonly KubernetesWorkDistributor _sut;

    public KubernetesWorkDistributorTests()
    {
        _sut = new KubernetesWorkDistributor(_client.Object, NullLogger<KubernetesWorkDistributor>.Instance);
    }

    private static JobDistributionRequest MakeRequest(
        WorkItemTaskType taskType = WorkItemTaskType.Implementation,
        string agentSelector = "kiro") => new()
        {
            IssueIdentifier = new IssueIdentifier("GH-1"),
            IssueProviderConfigId = "github",
            RepoProviderConfigId = "github-repo",
            InitiatedBy = "test",
            TaskType = taskType,
            AgentSelector = agentSelector,
            TimeoutSeconds = 3600
        };

    // ── Constructor guards ────────────────────────────────────────────────

    [Fact]
    public void Constructor_NullClient_Throws()
    {
        var act = () => new KubernetesWorkDistributor(null!, NullLogger<KubernetesWorkDistributor>.Instance);
        act.Should().Throw<ArgumentNullException>();
    }

    // ── DistributeAsync ───────────────────────────────────────────────────

    [Fact]
    public async Task DistributeAsync_OnSuccess_ReturnsSuccessResult()
    {
        var workItemId = Guid.NewGuid();
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(workItemId);

        var result = await _sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.Success.Should().BeTrue();
        result.WorkItemId.Should().Be(workItemId.ToString());
        // Pending enqueue path: Queued=true (item is Pending in the visible UI queue, not yet Dispatched)
        result.Queued.Should().BeTrue("enqueue path returns Queued=true so DistributeAndFinalizeAsync defers the label swap");
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task DistributeAsync_OnSuccess_CallsCreateAsync_NotDispatchAsync()
    {
        // Non-Consolidation task types must call CreateAsync (Pending path).
        var workItemId = Guid.NewGuid();
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(workItemId);

        await _sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        _client.Verify(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()), Times.Once,
            "DistributeAsync must call CreateAsync to create a Pending WorkItem visible in the UI queue");
    }

    [Fact]
    public async Task DistributeAsync_WhenClientThrows_ReturnsFailureResult()
    {
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("API unavailable"));

        var result = await _sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.WorkItemId.Should().BeNull();
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task DistributeAsync_When409Conflict_ReturnsSuccessQueued_IdempotentAlreadyQueued()
    {
        // 409 from CreateAsync means a live WorkItem already exists for this issue.
        // Treated as idempotent success (Queued=true) to avoid a label-revert loop.
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("conflict", null, System.Net.HttpStatusCode.Conflict));

        var result = await _sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.Success.Should().BeTrue("409 is treated as already-queued, not a failure");
        result.Queued.Should().BeTrue();
        result.ErrorMessage.Should().BeNull();
    }

    [Fact]
    public async Task DistributeAsync_When503ServiceUnavailable_ReturnsFailureResult()
    {
        // 503 from CreateAsync indicates a transient API error (the server is unavailable).
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("server error", null, System.Net.HttpStatusCode.ServiceUnavailable));

        var result = await _sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("server error", "error message must propagate the underlying failure text");
    }

    // ── Enqueue logs are emitted when the level is enabled ────────────────
    // The three LogInformation calls are wrapped in `if (_logger.IsEnabled(LogLevel.Information))`.
    // NullLogger returns false for IsEnabled, so these tests pass an enabled logger to execute and
    // assert the guarded bodies.

    private static Mock<ILogger<KubernetesWorkDistributor>> EnabledLogger()
    {
        var logger = new Mock<ILogger<KubernetesWorkDistributor>>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        return logger;
    }

    private static void VerifyInformationLogged(Mock<ILogger<KubernetesWorkDistributor>> logger) =>
        logger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.AtLeastOnce,
            "the enqueue log must be emitted when Information is enabled");

    [Fact]
    public async Task DistributeAsync_OnSuccess_WithEnabledLogger_LogsEnqueued()
    {
        var workItemId = Guid.NewGuid();
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(workItemId);
        var logger = EnabledLogger();
        var sut = new KubernetesWorkDistributor(_client.Object, logger.Object);

        var result = await sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.Success.Should().BeTrue();
        VerifyInformationLogged(logger);
    }

    [Fact]
    public async Task DistributeAsync_When409Conflict_WithEnabledLogger_LogsAlreadyQueued()
    {
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("conflict", null, System.Net.HttpStatusCode.Conflict));
        var logger = EnabledLogger();
        var sut = new KubernetesWorkDistributor(_client.Object, logger.Object);

        var result = await sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.AlreadyExists.Should().BeTrue();
        VerifyInformationLogged(logger);
    }

    [Fact]
    public async Task DistributeAsync_When503ServiceUnavailable_WithEnabledLogger_LogsStatusCode()
    {
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("server error", null, System.Net.HttpStatusCode.ServiceUnavailable));
        var logger = EnabledLogger();
        var sut = new KubernetesWorkDistributor(_client.Object, logger.Object);

        var result = await sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        VerifyInformationLogged(logger);
    }

    [Fact]
    public async Task DistributeAsync_Consolidation_CallsCreateAsync_ReturnsQueuedTrue()
    {
        // Consolidation uses the unified Pending enqueue path (#2566), same as all other task types.
        var workItemId = Guid.NewGuid();
        var request = MakeRequest(taskType: WorkItemTaskType.Consolidation);
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(workItemId);

        var result = await _sut.DistributeAsync(request, CancellationToken.None);

        result.Success.Should().BeTrue();
        result.Queued.Should().BeTrue("consolidation uses Pending enqueue path, not synchronous dispatch");
        _client.Verify(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    /// <summary>
    /// 409 from CreateAsync for consolidation = already-queued idempotent success, same as other task types.
    /// </summary>
    [Fact]
    public async Task DistributeAsync_Consolidation_When409_ReturnsIdempotentSuccess()
    {
        var request = MakeRequest(taskType: WorkItemTaskType.Consolidation);
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Conflict", null,
                System.Net.HttpStatusCode.Conflict));

        var result = await _sut.DistributeAsync(request, CancellationToken.None);

        result.Success.Should().BeTrue("409 is treated as already-queued, not a failure");
        result.Queued.Should().BeTrue();
        result.ErrorMessage.Should().BeNull();
    }

    /// <summary>
    /// 503 from CreateAsync for consolidation = transient failure.
    /// </summary>
    [Fact]
    public async Task DistributeAsync_Consolidation_When503_ReturnsTransientFailure()
    {
        var request = MakeRequest(taskType: WorkItemTaskType.Consolidation);
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Service Unavailable", null,
                System.Net.HttpStatusCode.ServiceUnavailable));

        var result = await _sut.DistributeAsync(request, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.IsPermanentFailure.Should().BeFalse(
            "503 is a transient failure — the run should remain Queued and retry");
        result.ErrorMessage.Should().NotBeNullOrEmpty("the failure text must reach the caller, not be swallowed");
    }

    /// <summary>
    /// <c>POST /api/work-items</c> refused the run (422, spec 053 DD2): no agent route resolves, or the routed
    /// consolidation has no job template. No retry changes that: permanent failure with the API's reason.
    /// </summary>
    [Fact]
    public async Task DistributeAsync_Consolidation_WhenRefused_ReturnsPermanentFailureWithTheReason()
    {
        var request = MakeRequest(taskType: WorkItemTaskType.Consolidation);
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkItemRefusedException("Job template dotnet,kiro of agent profile 'Kiro' does not exist in the Helm values"));

        var result = await _sut.DistributeAsync(request, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.IsPermanentFailure.Should().BeTrue("a refused work item cannot be fixed by retrying");
        result.Queued.Should().BeFalse("nothing was enqueued");
        result.AlreadyExists.Should().BeFalse();
        result.WorkItemId.Should().BeNull();
        result.ErrorMessage.Should().Be("Job template dotnet,kiro of agent profile 'Kiro' does not exist in the Helm values");
    }

    /// <summary>The mapping is by the refusal, not by task type: every task type is routed when it is created.</summary>
    [Fact]
    public async Task DistributeAsync_Implementation_WhenRefused_ReturnsPermanentFailure()
    {
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new WorkItemRefusedException(AgentRouteRefusalReason.NoRouteText));

        var result = await _sut.DistributeAsync(MakeRequest(), CancellationToken.None);

        result.Success.Should().BeFalse();
        result.IsPermanentFailure.Should().BeTrue();
        result.ErrorMessage.Should().Be(AgentRouteRefusalReason.NoRouteText);
    }

    /// <summary>
    /// Unexpected exception from CreateAsync for consolidation = transient failure.
    /// </summary>
    [Fact]
    public async Task DistributeAsync_Consolidation_WhenUnexpectedException_ReturnsTransientFailure()
    {
        var request = MakeRequest(taskType: WorkItemTaskType.Consolidation);
        _client.Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("unexpected error"));

        var result = await _sut.DistributeAsync(request, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("unexpected error");
    }

    [Fact]
    public async Task DistributeAsync_NullRequest_Throws()
    {
        var act = () => _sut.DistributeAsync(null!, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task DistributeAsync_CallsApiClientCreateAsync()
    {
        // Non-Consolidation task types call CreateAsync (Pending enqueue path).
        var request = CreateRequest("owner/repo#1", "provider-1");
        _client
            .Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Guid.NewGuid());

        await _sut.DistributeAsync(request, CancellationToken.None);

        _client.Verify(
            c => c.CreateAsync(
                It.Is<JobDistributionRequest>(r => r.IssueIdentifier == request.IssueIdentifier),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DistributeAsync_ImplementationRequest_CallsCreateAsync_NotDispatchAsync_InApiTests()
    {
        // Non-Consolidation requests must use CreateAsync (Pending enqueue path).
        var workItemId = Guid.NewGuid();
        var request = MakeRequest();

        _client
            .Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(workItemId);

        await _sut.DistributeAsync(request, CancellationToken.None);

        // Verify CreateAsync was called (Pending enqueue path)
        _client.Verify(
            c => c.CreateAsync(
                It.Is<JobDistributionRequest>(r =>
                    r.IssueIdentifier == request.IssueIdentifier &&
                    r.IssueProviderConfigId == request.IssueProviderConfigId),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task DistributeAsync_WhenApiThrows_ReturnsFailureResult()
    {
        _client
            .Setup(c => c.CreateAsync(It.IsAny<JobDistributionRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Pipeline API unreachable"));

        var request = CreateRequest("owner/repo#3", "provider-3");
        var result = await _sut.DistributeAsync(request, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Pipeline API unreachable");
    }

    // ── CancelJobAsync ────────────────────────────────────────────────────

    [Fact]
    public async Task CancelJobAsync_OnSuccess_ReturnsTrue()
    {
        var id = Guid.NewGuid();
        _client.Setup(c => c.PostStatusAsync(id, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _sut.CancelJobAsync(new JobId(id.ToString()), CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task CancelJobAsync_On400_ReturnsFalse()
    {
        var id = Guid.NewGuid();
        _client.Setup(c => c.PostStatusAsync(id, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Bad Request", null, System.Net.HttpStatusCode.BadRequest));

        var result = await _sut.CancelJobAsync(new JobId(id.ToString()), CancellationToken.None);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task CancelJobAsync_OnOtherException_ReturnsFalse()
    {
        var id = Guid.NewGuid();
        _client.Setup(c => c.PostStatusAsync(id, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("Server Error", null, System.Net.HttpStatusCode.InternalServerError));

        var result = await _sut.CancelJobAsync(new JobId(id.ToString()), CancellationToken.None);

        result.Should().BeFalse();
    }

    [Fact]
    public async Task CancelJobAsync_ValidGuid_CallsPostStatusCancelled()
    {
        var workItemId = Guid.NewGuid();
        _client
            .Setup(c => c.PostStatusAsync(workItemId, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _sut.CancelJobAsync(workItemId.ToString(), CancellationToken.None);

        result.Should().BeTrue();
        _client.Verify(c => c.PostStatusAsync(
            workItemId,
            It.Is<WorkItemStatusUpdate>(u => u.Status == "Cancelled"),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CancelJobAsync_InvalidGuid_ReturnsFalse()
    {
        var result = await _sut.CancelJobAsync("not-a-guid", CancellationToken.None);
        result.Should().BeFalse();
        _client.Verify(c => c.PostStatusAsync(
            It.IsAny<Guid>(), It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CancelJobAsync_GenericException_ReturnsFalse()
    {
        var workItemId = Guid.NewGuid();
        _client
            .Setup(c => c.PostStatusAsync(workItemId, It.IsAny<WorkItemStatusUpdate>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new TimeoutException("Request timed out"));

        var result = await _sut.CancelJobAsync(workItemId.ToString(), CancellationToken.None);

        result.Should().BeFalse("generic exceptions must also be swallowed and return false");
    }

    // ── GetJobStatusAsync ─────────────────────────────────────────────────

    [Theory]
    [InlineData(WorkItemStatus.Pending, JobDistributionStatus.Pending)]
    [InlineData(WorkItemStatus.Dispatched, JobDistributionStatus.Dispatched)]
    [InlineData(WorkItemStatus.Running, JobDistributionStatus.Running)]
    [InlineData(WorkItemStatus.Succeeded, JobDistributionStatus.Succeeded)]
    [InlineData(WorkItemStatus.Failed, JobDistributionStatus.Failed)]
    [InlineData(WorkItemStatus.Cancelled, JobDistributionStatus.Cancelled)]
    public async Task GetJobStatusAsync_MapsAllStatuses(WorkItemStatus workItemStatus, JobDistributionStatus expected)
    {
        var id = Guid.NewGuid();
        _client.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(workItemStatus);

        var result = await _sut.GetJobStatusAsync(new JobId(id.ToString()), CancellationToken.None);

        result.Should().Be(expected);
    }

    [Fact]
    public async Task GetJobStatusAsync_WhenNull_ReturnsUnknown()
    {
        var id = Guid.NewGuid();
        _client.Setup(c => c.GetStatusAsync(id, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemStatus?)null);

        var result = await _sut.GetJobStatusAsync(new JobId(id.ToString()), CancellationToken.None);

        result.Should().Be(JobDistributionStatus.Unknown);
    }

    [Fact]
    public async Task GetJobStatusAsync_InvalidGuid_ReturnsUnknown()
    {
        var status = await _sut.GetJobStatusAsync("invalid", CancellationToken.None);
        status.Should().Be(JobDistributionStatus.Unknown);
        _client.Verify(c => c.GetStatusAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task GetJobStatusAsync_UnknownEnumValue_ReturnsUnknown()
    {
        // Simulate an API returning an enum value not in our switch (future-proofing)
        var workItemId = Guid.NewGuid();
        _client
            .Setup(c => c.GetStatusAsync(workItemId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WorkItemStatus)999);

        var result = await _sut.GetJobStatusAsync(workItemId.ToString(), CancellationToken.None);

        result.Should().Be(JobDistributionStatus.Unknown);
    }

    // ── IsIssueDistributedAsync ───────────────────────────────────────────

    [Fact]
    public async Task IsIssueDistributedAsync_ReturnsClientResult()
    {
        _client.Setup(c => c.IsIssueDistributedAsync(new IssueIdentifier("GH-1"), new ProviderConfigId("github"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var result = await _sut.IsIssueDistributedAsync(
            new IssueIdentifier("GH-1"), new ProviderConfigId("github"), CancellationToken.None);

        result.Should().BeTrue();
    }

    [Fact]
    public async Task IsIssueDistributedAsync_WhenFalse_ReturnsFalse()
    {
        _client.Setup(c => c.IsIssueDistributedAsync(It.IsAny<IssueIdentifier>(), It.IsAny<ProviderConfigId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var result = await _sut.IsIssueDistributedAsync(
            new IssueIdentifier("GH-99"), new ProviderConfigId("github"), CancellationToken.None);

        result.Should().BeFalse();
    }

    // ── GetActiveIssueIdentifiersAsync ────────────────────────────────────

    [Fact]
    public async Task GetActiveIssueIdentifiersAsync_WhenEmpty_ReturnsEmptyHashSet()
    {
        _client.Setup(c => c.GetActiveIdentifiersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<(string, string)>() as IReadOnlyList<(string, string)>);

        var result = await _sut.GetActiveIssueIdentifiersAsync(CancellationToken.None);

        result.Should().BeEmpty();
    }

    [Fact]
    public async Task GetActiveIssueIdentifiersAsync_ReturnsApiPairs()
    {
        _client
            .Setup(c => c.GetActiveIdentifiersAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync([("active-1", "p1"), ("active-2", "p2")]);

        var result = await _sut.GetActiveIssueIdentifiersAsync(CancellationToken.None);

        result.Should().HaveCount(2);
        result.Should().Contain(("active-1", "p1"));
        result.Should().Contain(("active-2", "p2"));
    }

    // ── ReconcileStuckItemsAsync ──────────────────────────────────────────

    [Fact]
    public async Task ReconcileStuckItems_NoItems_ReturnsZero()
    {
        // KubernetesWorkDistributor keeps the IWorkDistributor default, which reports nothing to reconcile.
        IWorkDistributor sut = _sut;

        var count = await sut.ReconcileStuckItemsAsync(CancellationToken.None);

        count.Should().Be(0);
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static JobDistributionRequest CreateRequest(
        string issueId,
        string providerId,
        WorkItemTaskType taskType = WorkItemTaskType.Implementation) => new()
        {
            IssueIdentifier = issueId,
            IssueProviderConfigId = providerId,
            RepoProviderConfigId = "repo-provider-1",
            InitiatedBy = "pipeline-loop",
            TaskType = taskType,
            AgentSelector = "kiro,linux",
            TimeoutSeconds = 1800,
            ProjectId = new Guid("11110000-0000-0000-0000-000000000001"),
            RunType = PipelineRunType.Implementation
        };
}
