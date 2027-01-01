using System.Security.Claims;
using AwesomeAssertions;
using CodingAgent.AgentGateway;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using Moq;

namespace CodingAgent.Web.UnitTests.Hubs;

/// <summary>What <see cref="UiHub.SubscribeToRun"/> reads of an active run and sends to the caller.</summary>
public sealed class UiHubSubscribeToRunTests
{
    [Fact]
    public async Task SubscribeToRun_OnAnActiveRun_SendsTheCallerItsSnapshot()
    {
        var runId = Guid.NewGuid().ToString();
        var run = new PipelineRun
        {
            RunId = runId,
            IssueIdentifier = "org/repo#42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "issue-cfg-1",
            RepoProviderConfigId = "repo-cfg-1",
            BranchName = "feature/snapshot",
        };
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true },
            Tests = new GateResult { GateName = "Tests", Passed = true },
        };
        // Strict: an active run is read through these three calls and no other.
        var facade = new Mock<IAgentHubFacade>(MockBehavior.Strict);
        facade.Setup(f => f.GetOutputBacklogAsync(It.Is<JobId>(j => j.Value == runId))).ReturnsAsync([]);
        facade.Setup(f => f.GetRun(It.Is<JobId>(j => j.Value == runId))).Returns(run);
        facade.Setup(f => f.GetQualityGateHistoryAsync(It.Is<JobId>(j => j.Value == runId))).ReturnsAsync([report]);

        var authorizer = new Mock<IUiHubAuthorizer>();
        authorizer.Setup(a => a.CanWatchRunAsync(It.IsAny<ClaimsPrincipal>(), Guid.Parse(runId), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var sent = new List<object?[]>();
        var caller = new Mock<ISingleClientProxy>();
        caller.Setup(c => c.SendCoreAsync(HubMethodNames.OnRunStateSnapshot, It.IsAny<object?[]>(), It.IsAny<CancellationToken>()))
            .Callback<string, object?[], CancellationToken>((_, args, _) => sent.Add(args))
            .Returns(Task.CompletedTask);
        var clients = new Mock<IHubCallerClients>();
        clients.Setup(c => c.Caller).Returns(caller.Object);
        var context = new Mock<HubCallerContext>();
        context.Setup(c => c.ConnectionId).Returns("conn-ui-1");
        context.Setup(c => c.User).Returns(new ClaimsPrincipal());

        using var hub = new UiHub(authorizer.Object, facade.Object, Mock.Of<Serilog.ILogger>())
        {
            Clients = clients.Object,
            Context = context.Object,
            Groups = Mock.Of<IGroupManager>(),
        };

        await hub.SubscribeToRun(runId);

        var args = sent.Should().ContainSingle().Subject;
        args[0].Should().Be(runId);
        var snapshot = args[1].Should().BeOfType<RunStateSnapshot>().Subject;
        snapshot.BranchName.Should().Be("feature/snapshot");
        snapshot.QualityGateHistory.Should().Equal(report);
    }
}
