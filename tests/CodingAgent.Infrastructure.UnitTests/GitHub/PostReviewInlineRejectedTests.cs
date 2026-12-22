using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

#pragma warning disable CS8602 // Dereference of a possibly null reference — WireMock log entries always have RequestMessage populated

namespace CodingAgent.Infrastructure.UnitTests;

/// <summary>
/// Runs the real <see cref="PostReviewFindingsStep"/> against the real <see cref="GitHubRepositoryProvider"/>
/// for a review whose inline comments GitHub rejects.
/// </summary>
[Collection("GitHubTelemetry")]
public class PostReviewInlineRejectedTests : WireMockTestBase
{
    private const string Owner = "test-owner";
    private const string Repo = "test-repo";

    [Fact]
    public async Task ReviewPostedWithoutInlineComments_IsRecordedAsDegraded()
    {
        var reviewPath = ApiPath($"/repos/{Owner}/{Repo}/pulls/42/reviews");
        StubGet(reviewPath, Array.Empty<object>());

        // GitHub rejects the review with inline comments and accepts the next one.
        Server.Given(Request.Create().WithPath(reviewPath).UsingPost())
            .InScenario("inline-rejected")
            .WillSetStateTo("first-call-done")
            .RespondWith(Response.Create()
                .WithStatusCode(422)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"message":"Unprocessable Entity","errors":["Line could not be resolved"]}"""));
        Server.Given(Request.Create().WithPath(reviewPath).UsingPost())
            .InScenario("inline-rejected")
            .WhenStateIs("first-call-done")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"id":3001,"state":"COMMENTED"}"""));

        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunType = PipelineRunType.Review,
            // Does not exist: the step then submits the comments unfiltered and without a commit.
            WorkspacePath = Path.Combine(Path.GetTempPath(), $"no-workspace-{Guid.NewGuid():N}"),
            CodeReviewAgentsRun = new[] { "SecurityBot" }
        };
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        await using var provider = new GitHubRepositoryProvider(
            new GitHubConnectionInfo(Server.Url!, Owner, Repo), "fake-token-12345", "main");
        using var cts = new CancellationTokenSource();

        var result = await new PostReviewFindingsStep().ExecuteAsync(BuildContext(run, provider, cts), cts.Token);

        result.Should().Be(StepResult.Continue);
        var posts = Server.LogEntries
            .Where(e => e.RequestMessage.Path == reviewPath && e.RequestMessage.Method == "POST")
            .Select(e => e.RequestMessage.Body!)
            .ToList();
        posts.Should().HaveCount(2);
        CountInlineComments(posts[0]).Should().Be(1);
        CountInlineComments(posts[1]).Should().Be(0);
        run.InlineCommentsPosted.Should().Be(0);
        run.InlineCommentsDegraded.Should().BeTrue();
    }

    private static PipelineStepContext BuildContext(
        PipelineRun run, IRepositoryProvider repoProvider, CancellationTokenSource cts)
    {
        var logger = new Serilog.LoggerConfiguration().CreateLogger();
        return new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = "/tmp" },
            RepoProvider = repoProvider,
            AgentProvider = Mock.Of<IAgentProvider>(),
            BrainProvider = null,
            PipelineProvider = null,
            Cts = cts,
            ConfigStore = Mock.Of<IConfigurationStore>(),
            Callbacks = Mock.Of<IPipelineCallbacks>(),
            IssueOps = Mock.Of<IAgentIssueOperations>(),
            AgentExecution = Mock.Of<IAgentPhaseExecutor>(),
            QualityGates = Mock.Of<IQualityGateExecutor>(),
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(logger),
            Logger = logger
        };
    }

    private static int CountInlineComments(string reviewRequestBody)
    {
        using var review = JsonDocument.Parse(reviewRequestBody);
        return review.RootElement.TryGetProperty("comments", out var comments) ? comments.GetArrayLength() : 0;
    }
}
