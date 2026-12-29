using AwesomeAssertions;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Models;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// TDD tests for <see cref="IWorkItemExecutor"/> and <see cref="WorkItemExecutorRouter"/>.
/// Defines the behavioral contract:
/// - Routes Implementation/Review/Decomposition to the pipeline executor
/// - Routes Consolidation to the consolidation executor
/// - Returns JobCompletionPayload uniformly regardless of task type
/// - Adapts ConsolidationJobResult → JobCompletionPayload transparently
/// </summary>
public class WorkItemExecutorRouterTests
{
    // ── Interface compliance ─────────────────────────────────────────────

    [Fact]
    public void WorkItemExecutorRouter_Implements_IWorkItemExecutor()
    {
        var router = CreateRouter();
        router.Should().BeAssignableTo<IWorkItemExecutor>();
    }

    // ── Routing by TaskType ──────────────────────────────────────────────





    // ── Interface definition ─────────────────────────────────────────────



    // ── Constructor validation ───────────────────────────────────────────

    [Fact]
    public void Constructor_NullPipelineExecutor_Throws()
    {
        var act = () => new WorkItemExecutorRouter(
            null!,
            CreateMockConsolidationExecutor(),
            Mock.Of<Serilog.ILogger>());

        act.Should().Throw<ArgumentNullException>().WithParameterName("pipelineExecutor");
    }

    [Fact]
    public void Constructor_NullConsolidationExecutor_Throws()
    {
        var act = () => new WorkItemExecutorRouter(
            CreateMockPipelineExecutor(),
            null!,
            Mock.Of<Serilog.ILogger>());

        act.Should().Throw<ArgumentNullException>().WithParameterName("consolidationExecutor");
    }

    [Fact]
    public void Constructor_NullLogger_Throws()
    {
        var act = () => new WorkItemExecutorRouter(
            CreateMockPipelineExecutor(),
            CreateMockConsolidationExecutor(),
            null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [Fact]
    public void Constructor_ValidParams_DoesNotThrow()
    {
        var act = () => CreateRouter();
        act.Should().NotThrow();
    }

    // ── Runtime Routing (Behavioral) ────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_ImplementationTask_DelegatesToPipelineExecutor()
    {
        // Verify actual runtime routing: Implementation task goes to pipeline executor.
        // This test exercises the real code path (not source-code inspection).
        var router = CreateRouter();
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Implementation);

        // The pipeline executor will throw because connection is not connected —
        // but it proves the pipeline path was taken (not consolidation).
        var act = async () => await router.ExecuteAsync(
            assignment,
            () => CreateDisconnectedConnection(),
            new OutputBatcher(),
            _ => { },
            CancellationToken.None);

        // Pipeline executor tries to use the hub connection → throws InvalidOperationException
        // ("The connection is not in the 'Connected' state") — proving it was invoked.
        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidationTask_DelegatesToConsolidationExecutor()
    {
        // Verify actual runtime routing: Consolidation task goes to consolidation executor.
        // The consolidation executor internally handles errors and returns a result
        // (unlike the pipeline executor which throws on disconnection).
        var router = CreateRouter();
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Consolidation);

        // Execute — consolidation executor wraps errors in ConsolidationJobResult,
        // then the router adapts that to a Failed JobCompletionPayload.
        var result = await router.ExecuteAsync(
            assignment,
            () => CreateDisconnectedConnection(),
            new OutputBatcher(),
            _ => { },
            CancellationToken.None);

        // The consolidation path was taken (it returned a result rather than throwing)
        result.Should().NotBeNull();
        // Consolidation with disconnected hub fails gracefully
        result.FinalStep.Should().Be(PipelineStep.Failed,
            "Consolidation with disconnected connection fails (provider resolution needs hub)");
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidationTask_PassesTheAssignmentMcpServersOn()
    {
        // Consolidation agents must get the project's MCP servers, as pipeline runs do
        ConsolidationJobMessage? captured = null;
        var consolidationExecutor = new Mock<IConsolidationExecutor>();
        consolidationExecutor
            .Setup(x => x.ExecuteAsync(It.IsAny<ConsolidationJobMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(), It.IsAny<OutputBatcher?>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Callback<ConsolidationJobMessage, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>, OutputBatcher?, Action<PipelineStep?>?, CancellationToken>((job, _, _, _, _) => captured = job)
            .ReturnsAsync(new ConsolidationJobResult { JobId = "test-job-1", Success = true });
        var router = new WorkItemExecutorRouter(
            Mock.Of<IPipelineExecutor>(), consolidationExecutor.Object, Mock.Of<Serilog.ILogger>());
        var servers = new[] { new McpServerConfig { Name = "code-quality", Type = "http", Url = "https://example.test/mcp" } };
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Consolidation) with { McpServers = servers };

        await router.ExecuteAsync(assignment, () => CreateDisconnectedConnection(), new OutputBatcher(), _ => { }, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.McpServers.Should().Equal(servers);
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidationTask_PassesTheSteeringOn()
    {
        // Consolidation agents must follow the project's and the repository's steering, as pipeline runs do
        ConsolidationJobMessage? captured = null;
        var consolidationExecutor = new Mock<IConsolidationExecutor>();
        consolidationExecutor
            .Setup(x => x.ExecuteAsync(It.IsAny<ConsolidationJobMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(), It.IsAny<OutputBatcher?>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Callback<ConsolidationJobMessage, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>, OutputBatcher?, Action<PipelineStep?>?, CancellationToken>((job, _, _, _, _) => captured = job)
            .ReturnsAsync(new ConsolidationJobResult { JobId = "test-job-1", Success = true });
        var router = new WorkItemExecutorRouter(
            Mock.Of<IPipelineExecutor>(), consolidationExecutor.Object, Mock.Of<Serilog.ILogger>());
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Consolidation) with
        {
            ProjectSteeringContent = "project steering",
            RepoSteeringContent = "repository steering"
        };

        await router.ExecuteAsync(assignment, () => CreateDisconnectedConnection(), new OutputBatcher(), _ => { }, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.ProjectSteeringContent.Should().Be("project steering");
        captured.RepoSteeringContent.Should().Be("repository steering");
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidationTask_PassesTheSecretsOfProjectAndRepositoryOn()
    {
        // The OpenCode server gets these secrets for every work item, so consolidation must know them to mask them
        ConsolidationJobMessage? captured = null;
        var consolidationExecutor = new Mock<IConsolidationExecutor>();
        consolidationExecutor
            .Setup(x => x.ExecuteAsync(It.IsAny<ConsolidationJobMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(), It.IsAny<OutputBatcher?>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Callback<ConsolidationJobMessage, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>, OutputBatcher?, Action<PipelineStep?>?, CancellationToken>((job, _, _, _, _) => captured = job)
            .ReturnsAsync(new ConsolidationJobResult { JobId = "test-job-1", Success = true });
        var router = new WorkItemExecutorRouter(
            Mock.Of<IPipelineExecutor>(), consolidationExecutor.Object, Mock.Of<Serilog.ILogger>());
        var repository = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Repo",
            RepositoryRole = RepositoryRole.Work,
            Settings = new Dictionary<string, string>(),
            Secrets = new Dictionary<string, string> { ["SHARED"] = "from-repository", ["REPO"] = "repository-only" }
        };
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Consolidation) with
        {
            ProviderConfigs = [repository],
            ProjectSecrets = new Dictionary<string, string> { ["SHARED"] = "from-project", ["PROJECT"] = "project-only" }
        };

        await router.ExecuteAsync(assignment, () => CreateDisconnectedConnection(), new OutputBatcher(), _ => { }, CancellationToken.None);

        captured!.AgentSecrets.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            ["SHARED"] = "from-repository",
            ["REPO"] = "repository-only",
            ["PROJECT"] = "project-only"
        });
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidationTask_PassesHistoryContextAndTraceOn()
    {
        // Brain consolidation needs its last successful run, harness suggestions their feedback data;
        // without these the executors treat every run as the first one / as having no feedback
        ConsolidationJobMessage? captured = null;
        var consolidationExecutor = new Mock<IConsolidationExecutor>();
        consolidationExecutor
            .Setup(x => x.ExecuteAsync(It.IsAny<ConsolidationJobMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(), It.IsAny<OutputBatcher?>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Callback<ConsolidationJobMessage, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>, OutputBatcher?, Action<PipelineStep?>?, CancellationToken>((job, _, _, _, _) => captured = job)
            .ReturnsAsync(new ConsolidationJobResult { JobId = "test-job-1", Success = true });
        var router = new WorkItemExecutorRouter(
            Mock.Of<IPipelineExecutor>(), consolidationExecutor.Object, Mock.Of<Serilog.ILogger>());
        var lastSuccess = new DateTimeOffset(2026, 10, 1, 14, 0, 0, TimeSpan.FromHours(2));
        var trace = new Dictionary<string, string> { ["traceparent"] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" };
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Consolidation) with
        {
            ConsolidationLastSuccessfulRunUtc = lastSuccess,
            TraceContext = trace
        };

        await router.ExecuteAsync(assignment, () => CreateDisconnectedConnection(), new OutputBatcher(), _ => { }, CancellationToken.None);

        captured!.LastSuccessfulRunUtc.Should().Be(new DateTime(2026, 10, 1, 12, 0, 0, DateTimeKind.Utc));
        captured.TraceContext.Should().BeSameAs(trace);
    }

    [Fact]
    public async Task ExecuteAsync_ReviewTask_DelegatesToPipelineExecutor()
    {
        var router = CreateRouter();
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Review);

        var act = async () => await router.ExecuteAsync(
            assignment,
            () => CreateDisconnectedConnection(),
            new OutputBatcher(),
            _ => { },
            CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public void ExecuteAsync_NullAssignment_ThrowsArgumentNullException()
    {
        var router = CreateRouter();

        var act = async () => await router.ExecuteAsync(
            null!,
            () => CreateDisconnectedConnection(),
            new OutputBatcher(),
            _ => { },
            CancellationToken.None);

        act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task ExecuteAsync_ConsolidationResult_PhaseBreakdownPropagatedToPayload()
    {
        // Arrange — mock consolidation executor returns a result with PhaseBreakdown set
        var breakdown = new Dictionary<string, PhaseUsagePayload>
        {
            ["refactoring_structural"] = new() { Tokens = 500, Provider = "kiro", Cost = 0.05m }
        };
        var resultWithBreakdown = new ConsolidationJobResult
        {
            JobId = "test-job-breakdown",
            Success = true,
            PhaseBreakdown = breakdown
        };

        var consolidationExecutor = new Mock<IConsolidationExecutor>();
        consolidationExecutor
            .Setup(x => x.ExecuteAsync(
                It.IsAny<ConsolidationJobMessage>(),
                It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(),
                It.IsAny<OutputBatcher?>(),
                It.IsAny<Action<PipelineStep?>?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(resultWithBreakdown);

        var router = new WorkItemExecutorRouter(
            CreateMockPipelineExecutor(), consolidationExecutor.Object, Mock.Of<Serilog.ILogger>());
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Consolidation);

        // Act
        var payload = await router.ExecuteAsync(
            assignment,
            () => CreateDisconnectedConnection(),
            new OutputBatcher(),
            _ => { },
            CancellationToken.None);

        // Assert
        payload.PhaseBreakdown.Should().NotBeNull(
            "AdaptResult must copy PhaseBreakdown from ConsolidationJobResult into the JobCompletionPayload");
        payload.PhaseBreakdown.Should().ContainKey("refactoring_structural");
        payload.PhaseBreakdown!["refactoring_structural"].Tokens.Should().Be(500);
    }

    // Spec 061 R3: consolidation jobs copy the fallback config and credential but never add them to ProviderConfigs.
    [Fact]
    public async Task Consolidation_CopiesTheFallbackConfig_ButNotIntoProviderConfigs_Spec061R3()
    {
        ConsolidationJobMessage? captured = null;
        var consolidationExecutor = new Mock<IConsolidationExecutor>();
        consolidationExecutor
            .Setup(x => x.ExecuteAsync(It.IsAny<ConsolidationJobMessage>(), It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(), It.IsAny<OutputBatcher?>(), It.IsAny<Action<PipelineStep?>?>(), It.IsAny<CancellationToken>()))
            .Callback<ConsolidationJobMessage, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>, OutputBatcher?, Action<PipelineStep?>?, CancellationToken>((job, _, _, _, _) => captured = job)
            .ReturnsAsync(new ConsolidationJobResult { JobId = "test-job-1", Success = true });
        var router = new WorkItemExecutorRouter(
            Mock.Of<IPipelineExecutor>(), consolidationExecutor.Object, Mock.Of<Serilog.ILogger>());
        var agent = new ProviderConfig
        {
            Id = "agent-1",
            DisplayName = "Agent",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.ClaudeCode,
            Settings = new Dictionary<string, string>()
        };
        var fallback = new ProviderConfig
        {
            Id = "fallback-1",
            DisplayName = "Fallback",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.ClaudeCode,
            Settings = new Dictionary<string, string>()
        };
        var assignment = CreateMinimalAssignment(WorkItemTaskType.Consolidation) with
        {
            ProviderConfigs = [agent],
            FallbackAgentConfig = fallback,
            FallbackCredential = "claude-subscription",
        };

        await router.ExecuteAsync(assignment, () => CreateDisconnectedConnection(), new OutputBatcher(), _ => { }, CancellationToken.None);

        captured.Should().NotBeNull();
        captured!.FallbackAgentConfig.Should().BeSameAs(fallback);
        captured.FallbackCredential.Should().Be("claude-subscription");
        captured.ProviderConfigs.Should().ContainSingle();
        captured.ProviderConfigs[0].Should().BeSameAs(agent);
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static WorkItemExecutorRouter CreateRouter()
    {
        return new WorkItemExecutorRouter(
            CreateMockPipelineExecutor(),
            CreateMockConsolidationExecutor(),
            Mock.Of<Serilog.ILogger>());
    }

    private static LocalPipelineExecutor CreateMockPipelineExecutor()
    {
        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        var mockHttpFactory = new Mock<IHttpClientFactory>();
        var mockQgValidator = new Mock<CodingAgent.Pipeline.Interfaces.IQualityGateValidator>();
        return new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            mockOrchestrator.Object, mockHttpFactory.Object,
            new PipelineConfiguration(), mockQgValidator.Object,
            Mock.Of<Serilog.ILogger>(),
            AgentIdentity: new AgentId("test-agent")));
    }

    private static LocalConsolidationExecutor CreateMockConsolidationExecutor()
    {
        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        var mockHttpFactory = new Mock<IHttpClientFactory>();
        return new LocalConsolidationExecutor(
            mockOrchestrator.Object, mockHttpFactory.Object,
            Mock.Of<Serilog.ILogger>());
    }

    private static string GetSourceDirectory()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "CodingAgentAutomation.sln")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Could not find solution root");
    }

    private static Microsoft.AspNetCore.SignalR.Client.HubConnection CreateDisconnectedConnection()
    {
        var hubManager = new HubConnectionManager(
            "http://localhost:9999", "test-agent", "test-key",
            Mock.Of<Serilog.ILogger>());
        return hubManager.Connection;
    }

    private static JobAssignmentMessage CreateMinimalAssignment(WorkItemTaskType taskType)
    {
        return new JobAssignmentMessage
        {
            JobId = "test-job-1",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            IssueComments = [],
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            ProviderConfigs = [],
            PipelineConfiguration = new PipelineConfiguration(),
            InitiatedBy = "test",
            QualityGateConfigs = [],
            TaskType = taskType,
            ConsolidationRunType = taskType == WorkItemTaskType.Consolidation
                ? ConsolidationRunType.BrainConsolidation : null
        };
    }
}

public class WorkItemExecutorRouterNewTests
{
    [Fact]
    public async Task ExecuteAsync_ConsolidationTask_PassesOutputBatcherAndStepCallbackOn()
    {
        // The router must forward the exact OutputBatcher and step callback to the consolidation executor
        OutputBatcher? capturedBatcher = null;
        Action<PipelineStep?>? capturedStepCallback = null;
        var consolidationExecutor = new Mock<IConsolidationExecutor>();
        consolidationExecutor
            .Setup(x => x.ExecuteAsync(
                It.IsAny<ConsolidationJobMessage>(),
                It.IsAny<Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>>(),
                It.IsAny<OutputBatcher?>(),
                It.IsAny<Action<PipelineStep?>?>(),
                It.IsAny<CancellationToken>()))
            .Callback<ConsolidationJobMessage, Func<Microsoft.AspNetCore.SignalR.Client.HubConnection>, OutputBatcher?, Action<PipelineStep?>?, CancellationToken>(
                (_, _, batcher, stepCb, _) =>
                {
                    capturedBatcher = batcher;
                    capturedStepCallback = stepCb;
                })
            .ReturnsAsync(new ConsolidationJobResult { JobId = "test-job-1", Success = true });

        var mockOrchestrator = new Mock<KiroCliLib.Core.IKiroCliOrchestrator>();
        var mockHttpFactory = new Mock<IHttpClientFactory>();
        var mockQgValidator = new Mock<CodingAgent.Pipeline.Interfaces.IQualityGateValidator>();
        var pipelineExecutor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            mockOrchestrator.Object, mockHttpFactory.Object,
            new PipelineConfiguration(), mockQgValidator.Object,
            Mock.Of<Serilog.ILogger>(),
            AgentIdentity: new AgentId("test-agent")));

        var router = new WorkItemExecutorRouter(
            pipelineExecutor, consolidationExecutor.Object, Mock.Of<Serilog.ILogger>());

        var expectedBatcher = new OutputBatcher();
        Action<PipelineStep?> expectedCallback = _ => { };
        var assignment = new JobAssignmentMessage
        {
            JobId = "test-job-1",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            IssueComments = [],
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            ProviderConfigs = [],
            PipelineConfiguration = new PipelineConfiguration(),
            InitiatedBy = "test",
            QualityGateConfigs = [],
            TaskType = WorkItemTaskType.Consolidation,
            ConsolidationRunType = ConsolidationRunType.BrainConsolidation
        };

        var hubManager = new HubConnectionManager(
            "http://localhost:9999", "test-agent", "test-key",
            Mock.Of<Serilog.ILogger>());

        await router.ExecuteAsync(assignment, () => hubManager.Connection, expectedBatcher, expectedCallback, CancellationToken.None);

        capturedBatcher.Should().BeSameAs(expectedBatcher);
        capturedStepCallback.Should().BeSameAs(expectedCallback);
    }
}
