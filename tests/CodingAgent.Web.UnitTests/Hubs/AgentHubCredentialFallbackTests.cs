using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using Moq;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>The hub hands a CredentialFallback report to the in-run fallback handler, without needing the run here.</summary>
public sealed class AgentHubCredentialFallbackTests
{
    private static readonly Guid WorkItem = Guid.Parse("4f1a0000-0000-0000-0000-000000004736");
    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<IInRunFallbackHandler> _handler = new();

    private static readonly CredentialFallbackReport Report = new(
        AgentProviderFailure.Create(AgentProviderFailure.QuotaExhausted, DateTimeOffset.UtcNow, "usage limit") with
        {
            Model = "sonnet",
        },
        "codegen",
        DateTimeOffset.UtcNow);

    private AgentHub Hub(IInRunFallbackHandler? handler)
    {
        var hub = new AgentHub(new AgentHubDependencies(
            _facade.Object,
            Mock.Of<IChatNotifier>(),
            Mock.Of<IChangeNotifier>(),
            Mock.Of<IHubConsolidationOperations>(),
            Mock.Of<IHubIssueOperations>(),
            Mock.Of<IAgentJobLifecycleService>(),
            Mock.Of<IAgentTokenRefreshService>(),
            Mock.Of<Serilog.ILogger>(),
            Mock.Of<IAgentOrphanRecoveryService>(),
            HubTestHelpers.CreateNoOpHubContext(),
            InRunFallbacks: handler));
        hub.Context = Mock.Of<HubCallerContext>(c => c.ConnectionId == "conn-fb");
        return hub;
    }

    private void ConnectionOwnsAnAgent(string connectionId = "conn-fb") =>
        _facade.Setup(f => f.GetByConnectionId(connectionId)).Returns(new AgentEntry
        {
            AgentId = new AgentId("agent-job-1"),
            ConnectionId = connectionId,
            Hostname = "agent-job-1",
            Labels = [],
            RegisteredAt = DateTimeOffset.UtcNow,
        });

    private Task ReportSwitch(AgentHub hub) =>
        hub.ReportPipelineRunEvent(WorkItem.ToString(), new PipelineRunEventReport
        {
            Kind = PipelineRunEventKind.CredentialFallback,
            Fallback = Report,
        });

    [Fact]
    public async Task CredentialFallback_HandsTheReportToTheHandler_WithTheConnectionsAgentAsReporter_Spec061DD12()
    {
        ConnectionOwnsAnAgent();

        await ReportSwitch(Hub(_handler.Object));

        _handler.Verify(h => h.SwitchAsync(WorkItem, "agent-job-1", Report, It.IsAny<CancellationToken>()), Times.Once);
        _facade.Verify(f => f.GetRun(It.IsAny<JobId>()), Times.Never);
    }

    [Fact]
    public async Task CredentialFallback_WithoutAHandlerOrAReport_DoesNothing()
    {
        ConnectionOwnsAnAgent();

        await ReportSwitch(Hub(handler: null));
        await Hub(_handler.Object).ReportPipelineRunEvent(WorkItem.ToString(), new PipelineRunEventReport
        {
            Kind = PipelineRunEventKind.CredentialFallback,
        });

        _handler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CredentialFallback_FromAConnectionWithoutAnAgent_DoesNotCallTheHandler_Spec061S3()
    {
        _facade.Setup(f => f.GetByConnectionId("conn-fb")).Returns((AgentEntry?)null);

        await ReportSwitch(Hub(_handler.Object));

        _handler.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CredentialFallback_WhenTheHandlerFails_DoesNotThrowToTheAgent()
    {
        ConnectionOwnsAnAgent();
        _handler.Setup(h => h.SwitchAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CredentialFallbackReport>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down"));

        var act = () => ReportSwitch(Hub(_handler.Object));

        await act.Should().NotThrowAsync();
        _handler.Verify(h => h.SwitchAsync(WorkItem, "agent-job-1", Report, It.IsAny<CancellationToken>()), Times.Once);
    }
}
