using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Orchestration;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using Moq;
using Serilog;
using Xunit;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>
/// <see cref="AgentHub.RequestCreateIssue"/> and <see cref="AgentHub.RequestCreateIssueForProvider"/> serve only the
/// decomposition step that creates an approved plan's sub-issues. Every other run is refused, and so is a job whose
/// run cannot be identified.
/// </summary>
public sealed class AgentHubIssueCreationGateTests
{
    private readonly Mock<IAgentHubFacade> _facade = new();
    private readonly Mock<IIssueProvider> _provider = new();

    public AgentHubIssueCreationGateTests()
    {
        var config = new ProviderConfig { Id = "ip-1", DisplayName = "ip-1", ProviderType = "GitHub", Kind = ProviderKind.Issue };
        _provider.Setup(p => p.DisposeAsync()).Returns(ValueTask.CompletedTask);
        _provider.Setup(p => p.CreateIssueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CreatedIssueResult { Identifier = "99", Url = "https://tracker/99" });
        _facade.Setup(f => f.GetProviderConfigByIdAsync("ip-1", ProviderKind.Issue, It.IsAny<CancellationToken>())).ReturnsAsync(config);
        _facade.Setup(f => f.LoadProviderConfigsAsync(ProviderKind.Issue, It.IsAny<CancellationToken>())).ReturnsAsync([config]);
        _facade.Setup(f => f.CreateIssueProvider(config)).Returns(_provider.Object);
        _facade.Setup(f => f.GetWorkItemIssueMetadataAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(("12", "ip-1"));
    }

    private AgentHub CreateHub()
    {
        var hub = new AgentHub(new AgentHubDependencies(
            Facade: _facade.Object,
            ChatNotifier: Mock.Of<IChatNotifier>(),
            ChangeNotifier: Mock.Of<IChangeNotifier>(),
            ConsolidationOps: Mock.Of<IHubConsolidationOperations>(),
            IssueOps: Mock.Of<IHubIssueOperations>(),
            LifecycleService: Mock.Of<IAgentJobLifecycleService>(),
            TokenRefreshService: Mock.Of<IAgentTokenRefreshService>(),
            Logger: Mock.Of<ILogger>(),
            OrphanRecoveryService: Mock.Of<IAgentOrphanRecoveryService>(),
            UiContext: HubTestHelpers.CreateNoOpHubContext()));
        var ctx = new Mock<HubCallerContext>();
        ctx.Setup(c => c.ConnectionId).Returns("conn-1");
        hub.Context = ctx.Object;
        hub.Groups = new Mock<IGroupManager>().Object;
        return hub;
    }

    private void SetupRun(PipelineRunType runType) =>
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns(new PipelineRun
        {
            RunId = "job-1",
            IssueIdentifier = "12",
            IssueTitle = "Epic",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            RunType = runType,
        });

    private void SetupNoRunAndRecord(WorkItemTaskType? taskType)
    {
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(taskType is { } t
                ? new WorkItemRunRecord { TaskType = t, IssueIdentifier = "12", IssueProviderConfigId = "ip-1" }
                : null);
    }

    private void VerifyNothingCreated()
    {
        _provider.Verify(p => p.CreateIssueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()), Times.Never);
        _facade.Verify(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>()), Times.Never);
    }

    [Theory]
    [InlineData(PipelineRunType.Implementation)]
    [InlineData(PipelineRunType.Review)]
    [InlineData(PipelineRunType.Consolidation)]
    [InlineData(PipelineRunType.DecompositionAnalysis)]
    public async Task RequestCreateIssue_WhenRunIsNotDecomposition_ShouldRefuseAndCreateNothing(PipelineRunType runType)
    {
        SetupRun(runType);

        var act = () => CreateHub().RequestCreateIssue(new JobId("job-1"), "t", "b", [AgentLabels.Next]);

        await act.Should().ThrowAsync<HubException>().WithMessage("*only a decomposition run may create issues*");
        VerifyNothingCreated();
    }

    [Theory]
    [InlineData(PipelineRunType.Implementation)]
    [InlineData(PipelineRunType.Review)]
    public async Task RequestCreateIssueForProvider_WhenRunIsNotDecomposition_ShouldRefuseAndCreateNothing(PipelineRunType runType)
    {
        SetupRun(runType);

        var act = () => CreateHub().RequestCreateIssueForProvider(new JobId("job-1"), "ip-1", "t", "b", [AgentLabels.Next]);

        await act.Should().ThrowAsync<HubException>().WithMessage("*only a decomposition run may create issues*");
        VerifyNothingCreated();
    }

    [Fact]
    public async Task RequestCreateIssue_WhenRunIsDecomposition_ShouldCreateTheIssue()
    {
        SetupRun(PipelineRunType.Decomposition);

        var created = await CreateHub().RequestCreateIssue(new JobId("job-1"), "t", "b", [AgentLabels.Next]);

        created.Identifier.Should().Be("99");
    }

    [Fact]
    public async Task RequestCreateIssueForProvider_WhenRunIsDecomposition_ShouldCreateTheIssue()
    {
        SetupRun(PipelineRunType.Decomposition);

        var created = await CreateHub().RequestCreateIssueForProvider(new JobId("job-1"), "ip-1", "t", "b", [AgentLabels.Next]);

        created.Identifier.Should().Be("99");
    }

    [Fact]
    public async Task RequestCreateIssue_WithoutInMemoryRun_ForADecompositionWorkItem_ShouldCreateTheIssue()
    {
        SetupNoRunAndRecord(WorkItemTaskType.Decomposition);

        var created = await CreateHub().RequestCreateIssue(new JobId("job-1"), "t", "b", [AgentLabels.Next]);

        created.Identifier.Should().Be("99");
    }

    [Theory]
    [InlineData(WorkItemTaskType.Implementation)]
    [InlineData(WorkItemTaskType.Review)]
    [InlineData(WorkItemTaskType.Consolidation)]
    public async Task RequestCreateIssue_WithoutInMemoryRun_ForAnotherWorkItem_ShouldRefuse(WorkItemTaskType taskType)
    {
        SetupNoRunAndRecord(taskType);

        var act = () => CreateHub().RequestCreateIssue(new JobId("job-1"), "t", "b", [AgentLabels.Next]);

        await act.Should().ThrowAsync<HubException>().WithMessage("*only a decomposition run may create issues*");
        VerifyNothingCreated();
    }

    [Fact]
    public async Task RequestCreateIssue_WhenTheRunIsUnknown_ShouldFailClosed()
    {
        SetupNoRunAndRecord(null);

        var act = () => CreateHub().RequestCreateIssue(new JobId("job-1"), "t", "b", [AgentLabels.Next]);

        await act.Should().ThrowAsync<HubException>().WithMessage("*No active run or work item*");
        VerifyNothingCreated();
    }

    [Fact]
    public async Task RequestCreateIssue_WhenTheWorkItemCannotBeRead_ShouldRefuseWithATransientError()
    {
        _facade.Setup(f => f.GetRun(It.IsAny<JobId>())).Returns((PipelineRun?)null);
        _facade.Setup(f => f.GetWorkItemRunRecordAsync(It.IsAny<JobId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database down"));

        var act = () => CreateHub().RequestCreateIssue(new JobId("job-1"), "t", "b", [AgentLabels.Next]);

        await act.Should().ThrowAsync<HubException>().WithMessage("Failed to *");
        VerifyNothingCreated();
    }
}
