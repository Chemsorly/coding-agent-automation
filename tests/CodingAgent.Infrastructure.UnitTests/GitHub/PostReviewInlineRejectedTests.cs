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

namespace CodingAgent.Infrastructure.UnitTests;

/// <summary>
/// Runs <see cref="PostReviewFindingsStep"/> against the real <see cref="GitHubRepositoryProvider"/> when GitHub
/// rejects the inline comments of a review with HTTP 422. The fallback to a body-only review belongs to the step,
/// so the run must record that the inline comments were not posted.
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

        // The first POST (with inline comments) is rejected, the second (body-only) is accepted.
        Server.Given(Request.Create().WithPath(reviewPath).UsingPost())
            .InScenario("422-retry")
            .WillSetStateTo("first-call-done")
            .RespondWith(Response.Create()
                .WithStatusCode(422)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"message":"Unprocessable Entity","errors":["Line could not be resolved"]}"""));

        Server.Given(Request.Create().WithPath(reviewPath).UsingPost())
            .InScenario("422-retry")
            .WhenStateIs("first-call-done")
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    id = 3001,
                    body = "Review body",
                    state = "COMMENTED",
                    user = new { login = "pipeline-bot", id = 100 },
                    html_url = $"https://github.com/{Owner}/{Repo}/pull/42#pullrequestreview-3001",
                    submitted_at = "2026-01-15T10:00:00Z"
                })));

        await using var provider = new GitHubRepositoryProvider(
            new GitHubConnectionInfo(Server.Url!, Owner, Repo), "fake-token", "main");

        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test PR",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            RunType = PipelineRunType.Review,
            WorkspacePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N")),
            CodeReviewAgentsRun = new[] { "SecurityBot" }
        };
        run.CodeReviewAgentFindings["SecurityBot"] = "[CRITICAL] src/Service.cs:42 — SQL injection vulnerability";

        using var cts = new CancellationTokenSource();
        var logger = new Serilog.LoggerConfiguration().CreateLogger();
        var context = new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration { WorkspaceBaseDirectory = "/tmp" },
            RepoProvider = provider,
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

        var result = await new PostReviewFindingsStep().ExecuteAsync(context, CancellationToken.None);

        result.Should().Be(StepResult.Continue);

        var posts = Server.LogEntries
            .Select(e => e.RequestMessage!)
            .Where(request => request.Method == "POST")
            .ToList();
        posts.Should().HaveCount(2);
        CountComments(posts[0].Body!).Should().Be(1);
        CountComments(posts[1].Body!).Should().Be(0);

        // The review that GitHub accepts says that the comments are missing, without the provider's error text.
        ReviewBody(posts[1].Body!).Should().Contain("The inline comments could not be posted.")
            .And.NotContain("inline comment(s) posted")
            .And.NotContain("Line could not be resolved");

        run.InlineCommentsPosted.Should().Be(0);
        run.InlineCommentsDegraded.Should().BeTrue();
    }

    /// <summary>Counts the entries of the <c>comments</c> array in a review request; zero when the array is absent.</summary>
    private static int CountComments(string requestBody)
    {
        using var json = JsonDocument.Parse(requestBody);
        return json.RootElement.TryGetProperty("comments", out var comments) ? comments.GetArrayLength() : 0;
    }

    /// <summary>Reads the review text of a review request.</summary>
    private static string ReviewBody(string requestBody)
    {
        using var json = JsonDocument.Parse(requestBody);
        return json.RootElement.GetProperty("body").GetString()!;
    }
}
