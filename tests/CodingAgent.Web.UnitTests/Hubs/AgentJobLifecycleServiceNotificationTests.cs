using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.Hosting;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// Spec 059 DD2: a work item failed for good after repeated agent rejection publishes one run.failed.
/// </summary>
[Collection("Metrics")]
public sealed class AgentJobLifecycleServiceNotificationTests
{
    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<IRunLifecycleManager> _lifecycle = new();
    private readonly Mock<ILabelService> _labelService = new();
    private readonly Mock<IHubIssueOperations> _issueOps = new();
    private readonly Mock<IChangeNotifier> _changeNotifier = new();
    private readonly Mock<IHostApplicationLifetime> _appLifetime = new();
    private readonly Mock<IFeedbackCommentOutbox> _outbox = new();
    private readonly Mock<ILogger> _logger = new();
    private readonly FakeNotificationPublisher _publisher = new();
    private readonly AgentJobLifecycleService _sut;

    public AgentJobLifecycleServiceNotificationTests()
    {
        _sut = CreateService(_publisher);
    }

    private AgentJobLifecycleService CreateService(INotificationPublisher? notifications)
    {
        _appLifetime.Setup(l => l.ApplicationStopping).Returns(CancellationToken.None);
        return new AgentJobLifecycleService(
            new AgentJobLifecycleServiceDependencies(
                _facade.Object,
                _lifecycle.Object,
                _labelService.Object,
                _issueOps.Object,
                _changeNotifier.Object,
                _appLifetime.Object,
                _outbox.Object,
                _logger.Object,
                Notifications: notifications));
    }

    private static AgentEntry MakeAgent(string agentId = "agent-1") =>
        new()
        {
            AgentId = new AgentId(agentId),
            ConnectionId = $"conn-{agentId}",
            Hostname = "test-host",
            Labels = [],
            RegisteredAt = DateTimeOffset.UtcNow,
            Status = AgentStatus.Idle
        };

    private static PipelineRun MakeRun(string jobId = "job-1", string issueId = "GH-42") =>
        PipelineRun.CreateImplementation(new PipelineRunCreationParams
        {
            RunId = jobId,
            IssueIdentifier = issueId,
            IssueTitle = "Test issue",
            IssueProviderConfigId = "github",
            RepoProviderConfigId = "github-repo",
            AgentId = "agent-1",
            AgentProviderConfigId = "kiro",
            InitiatedBy = "test",
            StartedAt = DateTimeOffset.UtcNow
        });

    private void ArrangeExhaustedRejection(JobId jobId, PipelineRun run)
    {
        _facade.Setup(f => f.GetRun(jobId)).Returns(run);
        _facade.Setup(f => f.GetWorkItemRetryCountAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(3);
        _facade.Setup(f => f.TransitionWorkItemAsync(jobId, WorkItemStatus.Failed,
            It.IsAny<CancellationToken>(), It.IsAny<string>(), FailureReason.InfrastructureFailure))
            .ReturnsAsync(true);
        _labelService
            .Setup(l => l.SwapLabelAsync(
                It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), It.IsAny<string>(),
                It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task HandleJobRejected_RetriesExhausted_PublishesOneRunFailed()
    {
        var agent = MakeAgent();
        var jobId = new JobId("job-1");
        var run = MakeRun("job-1");
        ArrangeExhaustedRejection(jobId, run);

        await _sut.HandleJobRejectedAsync(jobId, agent, "crash", CancellationToken.None);

        var notification = _publisher.Events.Should().ContainSingle().Subject;
        notification.Kind.Should().Be(NotificationEventKinds.RunFailed);
        notification.RunId.Should().Be("job-1");
        notification.Values["failure"].Should().Contain("Job rejected by agent after 3 attempts: crash");
    }

    [Fact]
    public async Task HandleJobRejected_RetryCountBelowMax_PublishesNothing()
    {
        var agent = MakeAgent();
        var jobId = new JobId("job-1");
        var run = MakeRun("job-1");
        _facade.Setup(f => f.GetRun(jobId)).Returns(run);
        _facade.Setup(f => f.GetWorkItemRetryCountAsync(jobId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(1);
        _facade.Setup(f => f.RequeueWorkItemAsync(jobId, It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        await _sut.HandleJobRejectedAsync(jobId, agent, "crash", CancellationToken.None);

        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task HandleJobRejected_ConsolidationRunRetriesExhausted_PublishesNothing()
    {
        var agent = MakeAgent();
        var jobId = new JobId("job-1");
        var run = new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "consolidation",
            IssueTitle = "Brain consolidation",
            IssueProviderConfigId = ConsolidationConstants.ProviderConfigId,
            RepoProviderConfigId = "repo-cfg-1"
        };
        ArrangeExhaustedRejection(jobId, run);

        await _sut.HandleJobRejectedAsync(jobId, agent, "crash", CancellationToken.None);

        _publisher.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task HandleJobRejected_WhenPublisherThrows_DoesNotThrow()
    {
        var throwing = new Mock<INotificationPublisher>();
        throwing.Setup(p => p.Publish(It.IsAny<NotificationEvent>()))
            .Throws(new InvalidOperationException("boom"));
        var service = CreateService(throwing.Object);
        var agent = MakeAgent();
        var jobId = new JobId("job-1");
        ArrangeExhaustedRejection(jobId, MakeRun("job-1"));

        var act = () => service.HandleJobRejectedAsync(jobId, agent, "crash", CancellationToken.None);

        await act.Should().NotThrowAsync();
        throwing.Verify(p => p.Publish(It.IsAny<NotificationEvent>()), Times.Once);
        _labelService.Verify(l => l.SwapLabelAsync(
            It.IsAny<ProviderConfigId>(), It.IsAny<IssueIdentifier>(), AgentLabels.Error,
            It.IsAny<LabelTargetKind>(), It.IsAny<CancellationToken>()), Times.Once);
    }
}
