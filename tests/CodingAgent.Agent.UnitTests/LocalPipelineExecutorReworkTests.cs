using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>The agent runs a Rework job through the rework step pipeline (issue #4906).</summary>
public sealed class LocalPipelineExecutorReworkTests : IDisposable
{
    private readonly string _workspace = Path.Combine(Path.GetTempPath(), $"rework-job-{Guid.NewGuid():N}");

    public void Dispose()
    {
        if (Directory.Exists(_workspace))
            Directory.Delete(_workspace, recursive: true);
    }

    [Fact]
    public async Task ReworkJob_IsRefusedByThePreparationStep_ForAForkPullRequest()
    {
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(r => r.GetOpenPullRequestAsync(61, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PullRequestSummary
            {
                Number = 61,
                Identifier = "61",
                Title = "Add caching",
                Description = "",
                Labels = [],
                BranchName = "fix/cache",
                TargetBranch = "main",
                Url = "https://github.com/org/repo/pull/61",
                IsDraft = false,
                IsFromFork = true
            });
        var agent = new Mock<IAgentProvider>();
        agent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(repo.Object);
        factory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(agent.Object);

        var configuration = new PipelineConfiguration { WorkspaceBaseDirectory = _workspace };
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            Mock.Of<IKiroCliOrchestrator>(), Mock.Of<IHttpClientFactory>(), configuration,
            Mock.Of<IQualityGateValidator>(), Mock.Of<Serilog.ILogger>(), AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: factory.Object));
        var job = new JobAssignmentMessage
        {
            JobId = "job-rework",
            IssueIdentifier = "61",
            RunType = PipelineRunType.Rework,
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "61", Title = "Add caching", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineConfiguration = configuration,
            ProviderConfigs =
            [
                new ProviderConfig { Id = "repo-1", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitHub, DisplayName = "repo" },
                new ProviderConfig { Id = "agent-1", Kind = ProviderKind.Agent, ProviderType = ProviderTypes.KiroCli, DisplayName = "agent" }
            ],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user",
            LinkedPullRequest = new LinkedPullRequest
            {
                Number = 61,
                BranchName = "fix/cache",
                Url = "https://github.com/org/repo/pull/61",
                IsDraft = false
            }
        };
        await using var connection = new RecordingHubConnection();
        await using var batcher = new OutputBatcher();

        var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        result.FinalStep.Should().Be(PipelineStep.Failed);
        result.FailureReason.Should().Be(
            "This pull request comes from a fork. The pipeline cannot push to it, so it cannot make changes here.");
        repo.Verify(r => r.SubmitPullRequestReviewAsync(
            61, It.IsAny<string>(), PullRequestReviewType.Comment, It.IsAny<CancellationToken>()), Times.Once);
        repo.Verify(r => r.CheckoutRemoteBranchAsync(
            It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
