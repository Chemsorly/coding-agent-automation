using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="PipelineExecutionContextBuilder"/>.
/// Validates that the builder correctly constructs all orchestrators, reporter, and context objects.
/// </summary>
public class PipelineExecutionContextBuilderTests : IAsyncDisposable
{
    private static readonly string[] s_BugLabel = new[] { "bug" };

    private readonly Mock<IQualityGateValidator> _mockQualityGateValidator = new();
    private readonly Mock<IPipelineReporterFactory> _mockReporterFactory = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly FeedbackService _feedbackService;
    private readonly AgentId _agentId = new("test-agent");
    private readonly HubConnection _connection;
    private readonly OutputBatcher _batcher = new();

    public PipelineExecutionContextBuilderTests()
    {
        _feedbackService = new FeedbackService(_mockLogger.Object);
        _connection = CreateDisconnectedHubConnection();
    }

    public async ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        await _batcher.DisposeAsync();
        await _connection.DisposeAsync();
    }

    // TODO(#1776): Add a test that invokes the PrContext.CreatePullRequest callback and verifies it delegates
    // to PullRequestFinalizationService.RunFullPrCreationAsync to cover the fixed null-dereference path.
    private PipelineExecutionContextBuilder CreateBuilder(
        IBrainUpdateService? brainUpdateService = null,
        IPipelineRunHistoryService? historyService = null)
    {
        return new PipelineExecutionContextBuilder(new PipelineExecutionContextBuilderDependencies(
            _mockQualityGateValidator.Object,
            _mockReporterFactory.Object,
            _feedbackService,
            _agentId,
            _mockLogger.Object,
            brainUpdateService,
            historyService,
            new PullRequestFinalizationService(_mockLogger.Object)));
    }

    private static JobAssignmentMessage CreateTestJob(
        PipelineRunType runType = PipelineRunType.Implementation, IReadOnlyList<McpServerConfig>? mcpServers = null)
    {
        return new JobAssignmentMessage
        {
            McpServers = mcpServers ?? [],
            JobId = "job-123",
            IssueIdentifier = "test/repo#42",
            RunType = runType,
            InitiatedBy = "test-user",
            RepoProviderConfigId = "repo-config-1",
            AgentProviderConfigId = "agent-config-1",
            PipelineProviderConfigId = "pipeline-config-1",
            BrainProviderConfigId = "brain-config-1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "test/repo#42", Title = "Test Issue", Description = "", Labels = new List<string> { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = new List<ProviderConfig>(),
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            ReviewPrTargetBranch = "main",
            ReviewPrDescription = null,
            ReviewPrAuthor = null,
            LinkedIssueContexts = null
        };
    }

    private PipelineSignalRReporter CreateReporter(PipelineRun run)
    {
        return new PipelineReporterFactory(_mockLogger.Object)
            .Create(() => _connection, _batcher, run.RunId, run, null);
    }

    private void SetupReporterFactory()
    {
        _mockReporterFactory
            .Setup(f => f.Create(
                It.IsAny<Func<HubConnection>>(),
                It.IsAny<OutputBatcher>(),
                It.IsAny<string>(),
                It.IsAny<PipelineRun>(),
                It.IsAny<Action<PipelineStep?>?>()))
            .Returns((Func<HubConnection> conn, OutputBatcher batcher, string jobId, PipelineRun run, Action<PipelineStep?>? onStep) =>
                new PipelineReporterFactory(_mockLogger.Object).Create(conn, batcher, jobId, run, onStep));
    }

    [Fact]
    public async Task Build_CreatesRunWithCorrectParameters()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/my-repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.RunId.Should().Be("job-123");
        result.Run.IssueIdentifier.Value.Should().Be("test/repo#42");
        result.Run.RunType.Should().Be(PipelineRunType.Implementation);
        result.Run.RepositoryName.Should().Be("test/my-repo");
        result.Run.InitiatedBy.Should().Be("test-user");
    }

    [Fact]
    public async Task Build_CopiesRepositoryBaseBranchToRun()
    {
        SetupReporterFactory();
        var repo = new Mock<IRepositoryProvider>();
        repo.SetupGet(r => r.RepositoryFullName).Returns("test/repo");
        repo.SetupGet(r => r.BaseBranch).Returns("develop");
        var agent = new Mock<IAgentProvider>();
        agent.SetupGet(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var proxy = new OrchestratorProxy(() => _connection, "job-123");
        var result = await CreateBuilder().Build(
            CreateTestJob(), new PipelineConfiguration(), repo.Object, agent.Object,
            null, null, proxy, () => _connection, _batcher, null, CancellationToken.None);
        result.Run.BaseBranch.Should().Be("develop");
    }

    [Fact]
    public async Task Build_CreatesReporterViaFactory()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Reporter.Should().NotBeNull();
        _mockReporterFactory.Verify(f => f.Create(
            It.Is<Func<HubConnection>>(current => current() == _connection), _batcher, "job-123",
            It.IsAny<PipelineRun>(), null), Times.Once);
    }

    [Fact]
    public async Task Build_WithBrainProvider_SetsBrainProviderConfigId()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var mockBrain = new Mock<IRepositoryProvider>();

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, mockBrain.Object, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.BrainProviderConfigId.Should().Be("brain-config-1");
    }

    [Fact]
    public async Task Build_WithoutBrainProvider_BrainProviderConfigIdIsNull()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.BrainProviderConfigId.Should().BeNull();
    }

    [Fact]
    public async Task Build_WithBrainUpdateService_ContextHasBrainSync()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var mockBrainService = new Mock<IBrainUpdateService>();

        var builder = CreateBuilder(brainUpdateService: mockBrainService.Object);
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.ExecutionContext.BrainSync.Should().NotBeNull();
    }

    [Fact]
    public async Task Build_WithoutBrainUpdateService_ContextHasNullBrainSync()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder(brainUpdateService: null);
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.ExecutionContext.BrainSync.Should().BeNull();
    }

    [Fact]
    public async Task Build_PopulatesExecutionContextWithAllFields()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var mockPipeline = new Mock<IPipelineProvider>();

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, mockPipeline.Object,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        var ctx = result.ExecutionContext;
        ctx.Job.Should().BeSameAs(job);
        ctx.Run.Should().BeSameAs(result.Run);
        ctx.Config.Should().BeSameAs(config);
        ctx.RepoProvider.Should().BeSameAs(mockRepo.Object);
        ctx.AgentProvider.Should().BeSameAs(mockAgent.Object);
        ctx.PipelineProvider.Should().BeSameAs(mockPipeline.Object);
        ctx.IssueOps.Should().BeSameAs(proxy);
        ctx.AgentExecution.Should().NotBeNull();
        ctx.QualityGates.Should().NotBeNull();
        ctx.PrOrchestrator.Should().NotBeNull();
        ctx.LocalCts.Should().NotBeNull();
        ctx.PrContext.Should().NotBeNull();
        ctx.TransitionTo.Should().NotBeNull();
        ctx.EmitOutputLine.Should().NotBeNull();
        ctx.ReportQualityGateResult.Should().NotBeNull();
    }

    [Fact]
    public async Task Build_LocalCtsIsLinkedToProvidedToken()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        using var cts = new CancellationTokenSource();
        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, cts.Token);

        // Cancelling the parent should cancel the linked token
        cts.Cancel();
        result.LocalCts.Token.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task Build_SetsIssueLabelsOnRun()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.IssueLabels.Should().BeEquivalentTo(s_BugLabel);
        result.Run.CommitType.Should().Be(ConventionalCommitTypes.Fix);
    }

    [Fact]
    public async Task Build_EmitOutputLine_DelegatesToReporter()
    {
        // TODO(#1776): This test only asserts no-throw. Verify the reporter actually receives the output
        // line (e.g., via mock verification). Also add a test for the mutable StepContext
        // late-binding pattern: verify that setting StepContext post-Build causes EmitOutputLine
        // to use it for secret masking.
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        // EmitOutputLine should not throw — it delegates to the reporter's fire-and-forget path
        var act = () => result.EmitOutputLine("test output");
        act.Should().NotThrow();
    }

    [Fact]
    public async Task Build_EmitOutputLine_MasksTheMcpServersCredentials()
    {
        SetupReporterFactory();
        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        await using var result = await CreateBuilder().Build(
            CreateTestJob(mcpServers: McpCredentials.Servers), new PipelineConfiguration(), mockRepo.Object, mockAgent.Object, null, null,
            new OrchestratorProxy(() => _connection, "job-123"), () => _connection, _batcher, null, CancellationToken.None);

        result.EmitOutputLine("✖ sonarqube_get_issues: " + McpCredentials.ErrorText);

        _mockLogger.Verify(l => l.Information("[output] {Line}", "✖ sonarqube_get_issues: " + McpCredentials.MaskedErrorText), Times.Once);
    }

    [Fact]
    public async Task Build_SetsProjectIdAndProjectNameOnRun()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJobWithProject("proj-1", "My Project");
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.ProjectId.Should().Be("proj-1");
        result.Run.ProjectName.Should().Be("My Project");
    }

    [Fact]
    public async Task Build_SetsModelNameFromAgentProvider()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.Model).Returns("claude-sonnet-4-5");
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.ModelName.Should().Be("claude-sonnet-4-5");
        await result.DisposeAsync();
    }

    [Fact]
    public async Task Build_SetsModelNameToNull_WhenAgentProviderModelIsNull()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.ModelName.Should().BeNull();
        await result.DisposeAsync();
    }

    [Fact]
    public async Task Build_SuccessPath_DoesNotDisposeResources()
    {
        // Verify that on the success path, reporter and CTS remain undisposed
        // (disposal is handled by PipelineCleanup.RunAsync in the caller's finally block).
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        // CTS should NOT be disposed after successful Build — caller owns cleanup
        var act = () => result.LocalCts.Token;
        act.Should().NotThrow();

        // Reporter should still be usable (not disposed) — verify by checking the internal
        // semaphore can be acquired. Mirrors the reflection pattern in Build_FailurePath_DisposesLocalCtsAndReporter.
        // TODO(#1776): [WARNING] The null-forgiving operator (!) on GetField() and GetValue() yields an opaque
        // NullReferenceException if '_signalrLock' is ever renamed or removed. Replace with:
        //   Assert.NotNull(lockField, "Expected private field '_signalrLock' on PipelineSignalRReporter — update this test if the field was renamed.");
        // to produce a diagnosable failure message.
        // TODO(#1776): [WARNING] The semaphore WaitAsync(0) returns false if SerializedSendAsync holds the lock
        // at the instant this runs (e.g., a fire-and-forget in flight), causing a spurious test failure.
        // The window is narrow with a disconnected connection and no pending work, but the assumption is
        // undocumented. If this test becomes flaky, add a comment confirming no async work is in flight
        // or switch to asserting ObjectDisposedException is NOT thrown on semaphore.WaitAsync.
        var lockField = typeof(PipelineSignalRReporter)
            .GetField("_signalrLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var semaphore = (SemaphoreSlim)lockField.GetValue(result.Reporter)!;
        var acquired = await semaphore.WaitAsync(0);
        if (acquired) semaphore.Release();
        acquired.Should().BeTrue("reporter semaphore should be acquirable when reporter is not disposed");
        // TODO(#1776): [WARNING] result.DisposeAsync() is intentionally skipped to verify the undisposed state,
        // but this leaks the PipelineSignalRReporter and its internal SemaphoreSlim (and the CancellationTokenSource)
        // for the lifetime of the test process. The assertions are already captured above, so calling
        // 'await result.DisposeAsync()' here would not invalidate them. Consider adding cleanup after
        // the assertions to avoid the resource leak on every test run.
        // Note: result.DisposeAsync() is intentionally NOT called here — this test verifies
        // that Build() leaves resources live on the success path.
    }

    private static JobAssignmentMessage CreateTestJobWithProject(string projectId, string projectName)
    {
        return new JobAssignmentMessage
        {
            JobId = "job-123",
            IssueIdentifier = "test/repo#42",
            RunType = PipelineRunType.Implementation,
            InitiatedBy = "test-user",
            RepoProviderConfigId = "repo-config-1",
            AgentProviderConfigId = "agent-config-1",
            PipelineProviderConfigId = "pipeline-config-1",
            BrainProviderConfigId = "brain-config-1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "test/repo#42", Title = "Test Issue", Description = "", Labels = new List<string> { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = new List<ProviderConfig>(),
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            ReviewPrTargetBranch = "main",
            ReviewPrDescription = null,
            ReviewPrAuthor = null,
            LinkedIssueContexts = null,
            ProjectId = projectId,
            ProjectName = projectName
        };
    }

    private static HubConnection CreateDisconnectedHubConnection()
    {
        return new HubConnectionBuilder()
            .WithUrl($"http://localhost{HubRoutes.Agent}", options =>
            {
                options.HttpMessageHandlerFactory = _ => new NoOpHandler();
            })
            .Build();
    }

    private static JobAssignmentMessage CreateTestJobWithStaleness(bool forceRefresh, string? signal, int refreshCount)
    {
        return new JobAssignmentMessage
        {
            JobId = "job-123",
            IssueIdentifier = "test/repo#42",
            RunType = PipelineRunType.Implementation,
            InitiatedBy = "test-user",
            RepoProviderConfigId = "repo-config-1",
            AgentProviderConfigId = "agent-config-1",
            PipelineProviderConfigId = "pipeline-config-1",
            BrainProviderConfigId = "brain-config-1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "test/repo#42", Title = "Test Issue", Description = "", Labels = new List<string> { "bug" } },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = new List<ProviderConfig>(),
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            ReviewPrTargetBranch = "main",
            ReviewPrDescription = null,
            ReviewPrAuthor = null,
            LinkedIssueContexts = null,
            ForceRefreshAnalysis = forceRefresh,
            StalenessSignal = signal,
            AnalysisRefreshCount = refreshCount
        };
    }

    [Fact]
    public async Task Build_FailurePath_DisposesLocalCtsAndReporter()
    {
        // Exercises the catch block in Build() — verifies that both localCts and reporter
        // are disposed when an exception occurs after CTS creation but before return.
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        // Inject a failure inside the try block via the internal test seam.
        builder._testThrowAfterCtsCreation = () => throw new InvalidOperationException("Simulated construction failure");

        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        // Capture the reporter created by the factory so we can verify its disposal.
        PipelineSignalRReporter? capturedReporter = null;
        _mockReporterFactory
            .Setup(f => f.Create(
                It.IsAny<Func<HubConnection>>(),
                It.IsAny<OutputBatcher>(),
                It.IsAny<string>(),
                It.IsAny<PipelineRun>(),
                It.IsAny<Action<PipelineStep?>?>()))
            .Returns((Func<HubConnection> conn, OutputBatcher batcher, string jobId, PipelineRun run, Action<PipelineStep?>? onStep) =>
            {
                capturedReporter = new PipelineReporterFactory(_mockLogger.Object).Create(conn, batcher, jobId, run, onStep);
                return capturedReporter;
            });

        // Act — Build() should throw the injected exception
        var act = () => builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Simulated construction failure");

        // Assert — reporter should be disposed (internal semaphore is disposed)
        capturedReporter.Should().NotBeNull();
        var lockField = typeof(PipelineSignalRReporter)
            .GetField("_signalrLock", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var semaphore = (SemaphoreSlim)lockField.GetValue(capturedReporter!)!;
        var semaphoreAct = () => semaphore.WaitAsync(CancellationToken.None);
        await semaphoreAct.Should().ThrowAsync<ObjectDisposedException>();
    }

    [Fact]
    public async Task Build_FailurePath_PropagatesOriginalException()
    {
        // Verifies that the original exception is re-thrown (not swallowed or wrapped).
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var expectedException = new ArgumentException("Specific failure message");
        var builder = CreateBuilder();
        builder._testThrowAfterCtsCreation = () => throw expectedException;

        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        // Act
        var act = () => builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        var thrown = await act.Should().ThrowAsync<ArgumentException>();
        thrown.Which.Should().BeSameAs(expectedException);
    }

    // ── CreateStepContext ─────────────────────────────────────────────────

    // TODO(#1776): CreateBuilder() does not pass a PullRequestFinalizationService, leaving _finalization null.
    // Add a test that constructs the builder with a mock finalization service and exercises the
    // CreatePullRequest callback path to cover the moved CreatePullRequestAsync logic.
    [Fact]
    public async Task CreateStepContext_SetsRunAndConfigCorrectly()
    {
        SetupReporterFactory();
        var builder = CreateBuilder();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var job = CreateTestJob();
        var config = new PipelineConfiguration { MaxRetries = 3 };
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var buildResult = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        var reporter = buildResult.Reporter;

        // Act
        var ctx = builder.CreateStepContext(buildResult.ExecutionContext, reporter, CancellationToken.None);

        // Assert
        ctx.Run.Should().BeSameAs(buildResult.Run);
        ctx.Config.Should().BeSameAs(config);
        ctx.RepoProvider.Should().BeSameAs(mockRepo.Object);
        ctx.AgentProvider.Should().BeSameAs(mockAgent.Object);

        await buildResult.DisposeAsync();
    }

    [Fact]
    public async Task Build_CopiesThePreviousFeedbackCategoriesToTheRun()
    {
        SetupReporterFactory();
        var builder = CreateBuilder();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var labels = new FeedbackCategoryLabels { Harness = ["missing file context"], Issue = ["unclear criteria"] };
        var job = CreateTestJob() with { PreviousFeedbackCategories = labels };
        var config = new PipelineConfiguration { MaxRetries = 3 };
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var buildResult = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        buildResult.Run.PreviousFeedbackCategories.Should().BeSameAs(labels);

        await buildResult.DisposeAsync();
    }

    [Fact]
    public async Task Build_CopiesTheEpicScopeToTheRun()
    {
        SetupReporterFactory();
        var builder = CreateBuilder();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var scope = new EpicScope { Identifier = "7", Title = "Rebuild the checkout", Parts = [] };
        var job = CreateTestJob() with { EpicScope = scope };
        var config = new PipelineConfiguration { MaxRetries = 3 };
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var buildResult = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        buildResult.Run.EpicScope.Should().BeSameAs(scope);

        await buildResult.DisposeAsync();
    }

    [Fact]
    public async Task CreateStepContext_PropagatesStalenessFields()
    {
        SetupReporterFactory();
        var builder = CreateBuilder();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var job = CreateTestJobWithStaleness(forceRefresh: true, signal: "file-changed", refreshCount: 2);

        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var buildResult = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        var reporter = buildResult.Reporter;

        // Act
        var ctx = builder.CreateStepContext(buildResult.ExecutionContext, reporter, CancellationToken.None);

        // Assert
        ctx.ForceRefreshAnalysis.Should().BeTrue();
        ctx.StalenessSignal.Should().Be("file-changed");
        ctx.AnalysisRefreshCount.Should().Be(2);

        await buildResult.DisposeAsync();
    }

    [Fact]
    public async Task CreateStepContext_PropagatesTheProjectReview()
    {
        SetupReporterFactory();
        var builder = CreateBuilder();
        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var job = CreateTestJob() with
        {
            ProjectReviewers = [new ReviewAgent { Name = "ProjectReviewer", Prompt = "Check the project." }],
            ProjectReviewRepositories = [new RepositoryTarget { TemplateName = "web", Description = "", RepoProviderId = "repo-web" }]
        };

        var buildResult = await builder.Build(
            job, new PipelineConfiguration(), mockRepo.Object, mockAgent.Object, null, null,
            new OrchestratorProxy(() => _connection, "job-123"), () => _connection, _batcher, null, CancellationToken.None);
        var ctx = builder.CreateStepContext(buildResult.ExecutionContext, buildResult.Reporter, CancellationToken.None);

        ctx.ProjectReviewers.Should().BeSameAs(job.ProjectReviewers);
        ctx.ProjectReviewRepositories.Should().BeSameAs(job.ProjectReviewRepositories);

        await buildResult.DisposeAsync();
    }

    [Fact]
    public async Task CreateStepContext_CallbacksFireTransitionTo()
    {
        SetupReporterFactory();
        var builder = CreateBuilder();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        // TCS must be declared before Build() so the closure can capture it.
        // RunContinuationsAsynchronously ensures TrySetResult does not run test
        // continuations synchronously on the callback's thread-pool thread.
        var tcs = new TaskCompletionSource<PipelineStep>(TaskCreationOptions.RunContinuationsAsynchronously);
        PipelineStep? transitionedStep = null;
        var buildResult = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher,
            step =>
            {
                transitionedStep = step;
                if (step.HasValue) tcs.TrySetResult(step.Value);
            },
            CancellationToken.None);

        var reporter = buildResult.Reporter;

        // Act
        var ctx = builder.CreateStepContext(buildResult.ExecutionContext, reporter, CancellationToken.None);
        ctx.Callbacks.TransitionTo(PipelineStep.AnalyzingCode);

        // Assert — await TCS with timeout instead of Task.Delay:
        // TransitionTo is fire-and-forget; _onStepChanged fires on the thread-pool thread
        // inside SerializedSendAsync. The TCS provides deterministic synchronization.
        var receivedStep = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));
        receivedStep.Should().Be(PipelineStep.AnalyzingCode);
        transitionedStep.Should().Be(PipelineStep.AnalyzingCode);

        await buildResult.DisposeAsync();
    }

    // ── Review run type ───────────────────────────────────────────────────

    [Fact]
    public async Task Build_ReviewRunType_CreatesReviewRun()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob(PipelineRunType.Review);
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.RunType.Should().Be(PipelineRunType.Review);
        result.Run.RunId.Should().Be("job-123");

        await result.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Build_CarriesReviewPrAuthorVerifiedToTheRun(bool value)
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        // The subject's own flag is set to the opposite value, so a copy from the wrong source fails in both rows.
        var job = CreateTestJob(PipelineRunType.Review) with
        {
            IssueDetail = new IssueDetail { IsAuthorVerified = !value, Identifier = "test/repo#42", Title = "Test Issue", Description = "", Labels = [] },
            ReviewPrAuthor = "alice",
            ReviewPrAuthorVerified = value
        };
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.ReviewPrAuthorVerified.Should().Be(value);
        result.Run.ReviewPrAuthor.Should().Be("alice");

        await result.DisposeAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Build_CarriesTheSubjectsAuthorFlagToTheRun(bool value)
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        // The review flag is set to the opposite value, so a copy from the wrong source fails in both rows.
        var job = CreateTestJob(PipelineRunType.Review) with
        {
            IssueDetail = new IssueDetail { IsAuthorVerified = value, Identifier = "test/repo#42", Title = "Test Issue", Description = "", Labels = [] },
            ReviewPrAuthorVerified = !value
        };
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.IsSubjectAuthorVerified.Should().Be(value);

        await result.DisposeAsync();
    }

    [Theory]
    [InlineData(true, null, null, false)]
    [InlineData(true, true, true, false)]
    [InlineData(false, null, null, true)]
    [InlineData(true, false, null, true)]
    [InlineData(true, null, false, true)]
    public async Task Build_ShouldSayWhetherTheRunReadsTextByPeopleOutsideTheRepository(
        bool authorVerified, bool? commentVerified, bool? linkedIssueVerified, bool expected)
    {
        SetupReporterFactory();
        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        mockRepo.Setup(r => r.BaseBranch).Returns("main");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var job = CreateTestJob(PipelineRunType.Implementation) with
        {
            IssueDetail = new IssueDetail { IsAuthorVerified = authorVerified, Identifier = "42", Title = "T", Description = "", Labels = [] },
            IssueComments = commentVerified is { } c ? [new IssueComment { Id = "1", Author = "a", Body = "b", CreatedAt = DateTime.UnixEpoch, IsVerified = c }] : [],
            LinkedIssueContexts = linkedIssueVerified is { } l ? [new LinkedIssueContext { Identifier = "7", Title = "L", Description = "", IsAuthorVerified = l }] : null
        };

        var result = await CreateBuilder().Build(
            job, new PipelineConfiguration(), mockRepo.Object, mockAgent.Object, null, null,
            new OrchestratorProxy(() => _connection, "job-123"), () => _connection, _batcher, null, CancellationToken.None);

        result.Run.HasOutsideInput.Should().Be(expected);
        await result.DisposeAsync();
    }

    // ── Decomposition run type ────────────────────────────────────────────

    [Fact]
    public async Task Build_DecompositionRunType_CreatesDecompositionRun()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob(PipelineRunType.Decomposition);
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.RunType.Should().Be(PipelineRunType.Decomposition);
        result.Run.RunId.Should().Be("job-123");

        await result.DisposeAsync();
    }

    [Fact]
    public async Task Build_DecompositionAnalysisRunType_CreatesDecompositionRun()
    {
        SetupReporterFactory();

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob(PipelineRunType.DecompositionAnalysis);
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.RunType.Should().Be(PipelineRunType.DecompositionAnalysis);

        await result.DisposeAsync();
    }

    // ── CreatePullRequest / ReportQualityGateResult callback coverage ─────

    [Fact]
    public async Task CreatePullRequest_DoesNotCallReportQualityGateResult()
    {
        // PR creation must not send the run's latest gate report; each evaluation reports
        // through QualityGateExecutor.LogAndRecordReport instead.
        SetupReporterFactory();
        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        result.Run.LatestQualityReport = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = true, Details = "OK" },
            Tests = new GateResult { GateName = "Tests", Passed = true, Details = "OK" }
        };

        bool reportCalled = false;
        var trackedContext = result.ExecutionContext with
        {
            ReportQualityGateResult = _ => { reportCalled = true; }
        };

        var stepCtx = builder.CreateStepContext(
            trackedContext, (PipelineSignalRReporter)result.Reporter, CancellationToken.None);

        // Act — CreatePullRequest will proceed to CreatePullRequestAsync which will throw
        // (no real providers), but ReportQualityGateResult must NOT be called.
        try
        {
            await stepCtx.Callbacks.CreatePullRequest(result.Run, isDraft: false, CancellationToken.None);
        }
        catch
        {
            // Expected: CreatePullRequestAsync throws because mock providers have no real setup.
            // We only care whether ReportQualityGateResult was called.
        }

        reportCalled.Should().BeFalse("PR creation should not report the quality gate result");

        await result.DisposeAsync();
    }

    [Fact]
    public async Task FinalizePullRequest_OfAReworkRun_CommentsOnItAndNeverCreatesOrUpdatesAPullRequest()
    {
        SetupReporterFactory();
        var workspace = Path.Combine(Path.GetTempPath(), $"rework-finalize-{Guid.NewGuid():N}");
        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        mockRepo.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("start");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var job = CreateTestJob(PipelineRunType.Rework) with
        {
            IssueIdentifier = "61",
            LinkedPullRequest = new LinkedPullRequest
            {
                Number = 61,
                BranchName = "fix/cache",
                Url = "https://github.com/test/repo/pull/61",
                IsDraft = false
            }
        };
        var proxy = new OrchestratorProxy(() => _connection, "job-123");
        var result = await CreateBuilder().Build(
            job, new PipelineConfiguration(), mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);
        result.Run.WorkspacePath = workspace;
        result.Run.ReworkStartSha = "start";
        var stepContext = CreateBuilder().CreateStepContext(
            result.ExecutionContext, (PipelineSignalRReporter)result.Reporter, CancellationToken.None);

        await stepContext.Callbacks.FinalizePullRequest(result.Run, false, CancellationToken.None);

        mockRepo.Verify(r => r.SubmitPullRequestReviewAsync(61,
            It.Is<string>(body => body.StartsWith(CommentMarkers.PrRework)),
            PullRequestReviewType.Comment, It.IsAny<CancellationToken>()), Times.Once);
        mockRepo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()),
            Times.Never);
        mockRepo.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
        result.Run.PullRequestUrl.Should().BeNull();
        result.Run.FailureReason.Should().Be("The agent changed nothing and did not say why.");

        await result.DisposeAsync();
    }

    // ── A failed agent call in a PR rework run (issue #5166) ─────────────

    [Fact]
    public async Task ReworkStep_WhenTheAgentThrowsAndChangesNothing_FailsWithTheRealReason()
    {
        var rework = await RunReworkStepAsync(
            _ => throw new HttpRequestException("the model endpoint closed the connection"));

        const string reason = "Code generation failed: the model endpoint closed the connection";
        rework.Run.FilesChangedCount.Should().Be(1, "the pull request's own commits keep the count above zero");
        rework.Result.Should().Be(StepResult.Stop);
        rework.Run.FailureReason.Should().Be(reason);
        rework.Run.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
        rework.Run.FinalLabel.Should().Be(AgentLabels.Error);
        rework.Run.CurrentStep.Should().Be(PipelineStep.Failed);
        rework.Comments.Should().ContainSingle().Which.Should().Contain($"\n\n❌ {reason}\n\n");
    }

    [Fact]
    public async Task ReworkStep_WhenTheAgentExitsWithAnErrorAndChangesNothing_FailsWithTheExitCode()
    {
        var rework = await RunReworkStepAsync(
            _ => Task.FromResult(new AgentResult { ExitCode = 7, OutputLines = [] }));

        rework.Result.Should().Be(StepResult.Stop);
        rework.Run.FailureReason.Should().Be("Agent exited with code 7");
        rework.Run.FailureCategory.Should().Be(FailureReason.ExitCodeFailure);
        rework.Run.FinalLabel.Should().Be(AgentLabels.Error);
        rework.Run.CurrentStep.Should().Be(PipelineStep.Failed);
        rework.Comments.Should().ContainSingle().Which.Should().Contain("\n\n❌ Agent exited with code 7\n\n");
    }

    [Fact]
    public async Task ReworkStep_WhenTheAgentWroteASummaryAndExitsWithAnError_EndsWithTheErrorLabel()
    {
        var rework = await RunReworkStepAsync(async request =>
        {
            await File.WriteAllTextAsync(
                Path.Combine(request.WorkspacePath, ".agent", "rework-summary.md"), "- **Open** the cache key");
            return new AgentResult { ExitCode = 7, OutputLines = [] };
        });

        rework.Run.FinalLabel.Should().Be(AgentLabels.Error);
        rework.Run.CurrentStep.Should().Be(PipelineStep.Failed);
        rework.Run.FailureReason.Should().Be("Agent exited with code 7");
        rework.Comments.Should().ContainSingle().Which.Should()
            .Contain("\n\n❌ Agent exited with code 7\n\n").And.Contain("- **Open** the cache key");
    }

    [Fact]
    public async Task ReworkStep_WhenTheAgentFailsAfterChangingFiles_ContinuesToTheQualityGates()
    {
        var rework = await RunReworkStepAsync(
            _ => throw new HttpRequestException("the model endpoint closed the connection"),
            agentChangesAFile: true);

        rework.Result.Should().Be(StepResult.Continue);
        rework.Run.FailureReason.Should().BeNull();
        rework.Run.FailureCategory.Should().BeNull();
        rework.Run.FinalLabel.Should().BeNull();
        rework.Comments.Should().BeEmpty();
    }

    [Fact]
    public async Task ReworkStep_WhenTheAgentSucceedsAndChangesNothing_SaysSo()
    {
        var rework = await RunReworkStepAsync(
            _ => Task.FromResult(new AgentResult { ExitCode = 0, OutputLines = [] }));

        rework.Result.Should().Be(StepResult.Stop);
        rework.Run.FailureReason.Should().Be("The agent changed nothing and did not say why.");
        rework.Run.FailureCategory.Should().BeNull();
        rework.Run.FinalLabel.Should().Be(AgentLabels.Error);
        rework.Comments.Should().ContainSingle().Which.Should()
            .Contain("\n\n❌ The agent changed nothing and did not say why.\n\n");
    }

    private sealed record ReworkOutcome(PipelineRun Run, StepResult Result, IReadOnlyList<string> Comments);

    /// <summary>
    /// Runs the real <see cref="GenerateReworkStep"/>, with the real agent phase and finalization, on a pull request
    /// that already has commits. <c>HEAD</c> stays where it was, and so does the working tree unless
    /// <paramref name="agentChangesAFile"/> is set.
    /// </summary>
    private async Task<ReworkOutcome> RunReworkStepAsync(
        Func<AgentRequest, Task<AgentResult>> agentCall, bool agentChangesAFile = false)
    {
        SetupReporterFactory();
        var comments = new List<string>();
        var repository = new Mock<IRepositoryProvider>();
        repository.Setup(r => r.RepositoryFullName).Returns("test/repo");
        repository.Setup(r => r.BaseBranch).Returns("main");
        repository.Setup(r => r.GetHeadCommitShaAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("start");
        IReadOnlyDictionary<string, string> treeBefore = new Dictionary<string, string> { ["src/A.cs"] = "a" };
        IReadOnlyDictionary<string, string> treeAfter =
            new Dictionary<string, string> { ["src/A.cs"] = agentChangesAFile ? "b" : "a" };
        repository.SetupSequence(r => r.GetWorkingTreeFingerprintAsync(
                It.IsAny<WorkspacePath>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(treeBefore)
            .ReturnsAsync(treeAfter);
        // The diff against the base branch holds the commits the pull request already had.
        repository.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([new FileChangeSummary("Modified", "src/A.cs", LinesAdded: 3, LinesDeleted: 1)]);
        repository.Setup(r => r.SubmitPullRequestReviewAsync(
                61, It.IsAny<string>(), PullRequestReviewType.Comment, It.IsAny<CancellationToken>()))
            .Callback<int, string, PullRequestReviewType, CancellationToken>((_, body, _, _) => comments.Add(body))
            .Returns(Task.CompletedTask);

        var agent = new Mock<IAgentProvider>();
        agent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        agent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, IsProcessAlive = true, LastOutputTime = DateTime.UtcNow });
        agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns((AgentRequest request, CancellationToken _, Action<string>? _) => agentCall(request));

        var job = CreateTestJob(PipelineRunType.Rework) with
        {
            IssueIdentifier = "61",
            LinkedPullRequest = new LinkedPullRequest
            {
                Number = 61,
                BranchName = "fix/cache",
                Url = "https://github.com/test/repo/pull/61",
                IsDraft = false
            }
        };
        var builder = CreateBuilder();
        await using var build = await builder.Build(
            job, new PipelineConfiguration(), repository.Object, agent.Object, null, null,
            new OrchestratorProxy(() => _connection, "job-123"), () => _connection, _batcher, null, CancellationToken.None);
        var workspace = Path.Combine(Path.GetTempPath(), $"rework-step-{Guid.NewGuid():N}");
        build.Run.WorkspacePath = workspace;
        var stepContext = builder.CreateStepContext(build.ExecutionContext, build.Reporter, CancellationToken.None);

        try
        {
            var result = await new GenerateReworkStep().ExecuteAsync(stepContext, CancellationToken.None);
            return new ReworkOutcome(build.Run, result, comments);
        }
        finally
        {
            Directory.Delete(workspace, recursive: true);
        }
    }

    [Fact]
    public async Task ReportQualityGateResult_Callback_ForwardsReportToContext()
    {
        SetupReporterFactory();
        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var builder = CreateBuilder();
        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "Compilation", Passed = false, Details = "Build failed" },
            Tests = new GateResult { GateName = "Tests", Passed = false, Details = "Tests failed" }
        };
        QualityGateReport? capturedReport = null;
        var trackedContext = result.ExecutionContext with
        {
            ReportQualityGateResult = r => { capturedReport = r; }
        };

        var stepCtx = builder.CreateStepContext(
            trackedContext, (PipelineSignalRReporter)result.Reporter, CancellationToken.None);

        stepCtx.Callbacks.ReportQualityGateResult(report);

        capturedReport.Should().BeSameAs(report);
        await result.DisposeAsync();
    }

    // ── CreatePullRequest callback / null finalization ────────────────────

    [Fact]
    public async Task Build_CreatePullRequestCallback_WhenFinalizationNull_ThrowsInvalidOperationException()
    {
        // Build without a PullRequestFinalizationService — _finalization is null.
        // Invoking the CreatePullRequest callback through the step context's Callbacks
        // must throw InvalidOperationException.
        var builderWithoutFinalization = new PipelineExecutionContextBuilder(new PipelineExecutionContextBuilderDependencies(
            _mockQualityGateValidator.Object,
            _mockReporterFactory.Object,
            _feedbackService,
            _agentId,
            _mockLogger.Object,
            BrainUpdateService: null,
            HistoryService: null,
            Finalization: null));

        SetupReporterFactory();
        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());

        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builderWithoutFinalization.Build(
            job, config, mockRepo.Object, mockAgent.Object, null, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        // CreateStepContext wires up AgentCallbacks which delegates CreatePullRequest
        // to the private CreatePullRequestAsync (which throws when _finalization is null).
        var stepCtx = builderWithoutFinalization.CreateStepContext(
            result.ExecutionContext, (PipelineSignalRReporter)result.Reporter, CancellationToken.None);

        var act = () => stepCtx.Callbacks.CreatePullRequest(
            result.Run, isDraft: false, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*PullRequestFinalizationService*");

        await result.DisposeAsync();
    }

    [Fact]
    public async Task CreateStepContext_RewriteBrainInbox_WritesInboxThroughProvider()
    {
        SetupReporterFactory();
        var mockBrainService = new Mock<IBrainUpdateService>();
        mockBrainService
            .Setup(s => s.WriteInboxFileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .ReturnsAsync(new BrainSyncResult { Success = true, FilesCommitted = 1, CommitSha = "sha1" });
        var builder = CreateBuilder(brainUpdateService: mockBrainService.Object);

        var mockRepo = new Mock<IRepositoryProvider>();
        mockRepo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var mockAgent = new Mock<IAgentProvider>();
        mockAgent.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var mockBrainProvider = new Mock<IRepositoryProvider>();

        var job = CreateTestJob();
        var config = new PipelineConfiguration();
        var proxy = new OrchestratorProxy(() => _connection, "job-123");

        var result = await builder.Build(
            job, config, mockRepo.Object, mockAgent.Object, mockBrainProvider.Object, null,
            proxy, () => _connection, _batcher, null, CancellationToken.None);

        try
        {
            var stepCtx = builder.CreateStepContext(
                result.ExecutionContext, result.Reporter, CancellationToken.None);
            result.Run.BrainInboxFile = BrainLayout.InboxFileName(
                DateOnly.FromDateTime(DateTime.UtcNow), result.Run.RunId);

            await stepCtx.Callbacks.RewriteBrainInbox(result.Run, CancellationToken.None);

            mockBrainService.Verify(s => s.WriteInboxFileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()),
                Times.Once);
        }
        finally
        {
            await result.DisposeAsync();
        }
    }

    [Fact]
    public void RunOutputSecrets_HasInjectedAndMcpSecrets()
    {
        var injected = new Dictionary<string, string> { ["API_TOKEN"] = "canary-injected-7f3a" };
        var mcpServers = new List<McpServerConfig>
        {
            new()
            {
                Name = "obs",
                Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer canary-mcp-9c1d" }
            }
        };

        var values = PipelineExecutionContextBuilder.RunOutputSecrets(injected, mcpServers).Values;

        values.Should().Contain("canary-injected-7f3a");
        values.Should().Contain("canary-mcp-9c1d");
    }

    [Fact]
    public async Task CreateStepContext_RewriteBrainInbox_MasksSecretsInTheInbox()
    {
        SetupReporterFactory();
        var brainUpdateMock = new Mock<IBrainUpdateService>();
        string? writtenInbox = null;
        brainUpdateMock
            .Setup(s => s.WriteInboxFileAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IRepositoryProvider>(), It.IsAny<CancellationToken>(), It.IsAny<int>()))
            .Callback<string, string, string, IRepositoryProvider, CancellationToken, int>((_, text, _, _, _, _) => writtenInbox = text)
            .ReturnsAsync(new BrainSyncResult { Success = true, FilesCommitted = 1, CommitSha = "sha1" });
        var sutBuilder = CreateBuilder(brainUpdateService: brainUpdateMock.Object);

        var repository = new Mock<IRepositoryProvider>();
        repository.Setup(r => r.RepositoryFullName).Returns("test/repo");
        var agentProviderMock = new Mock<IAgentProvider>();
        agentProviderMock.Setup(a => a.PipelineInjectedPaths).Returns(Array.Empty<string>());
        var brainRepo = new Mock<IRepositoryProvider>();

        var inboxJob = CreateTestJob() with
        {
            McpServers =
            [
                new McpServerConfig
                {
                    Name = "obs",
                    Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer canary-mcp-9c1d" }
                }
            ]
        };
        var pipelineConfig = new PipelineConfiguration();
        var orchestratorProxy = new OrchestratorProxy(() => _connection, "job-123");
        orchestratorProxy.SetSecretsToMask(new Dictionary<string, string> { ["API_TOKEN"] = "canary-injected-7f3a" });

        var buildResult = await sutBuilder.Build(
            inboxJob, pipelineConfig, repository.Object, agentProviderMock.Object, brainRepo.Object, null,
            orchestratorProxy, () => _connection, _batcher, null, CancellationToken.None);

        try
        {
            var callbackContext = sutBuilder.CreateStepContext(
                buildResult.ExecutionContext, buildResult.Reporter, CancellationToken.None);
            buildResult.Run.BrainInboxFile = BrainLayout.InboxFileName(
                DateOnly.FromDateTime(DateTime.UtcNow), buildResult.Run.RunId);
            var evidence = new BrainEvidence();
            evidence.AddAttempt(new BrainEvidenceAttempt(
                Number: 1, Gate: "External CI", FailedTests: [],
                CiJobs: [new BrainEvidenceCiJob("build", ["unit-tests"], ["Error: leaked canary-injected-7f3a and canary-mcp-9c1d"])],
                Classification: "code", NoCodeChange: null, ChangedPaths: ["src/Foo.cs"], CommitSha: "abc1234"));
            buildResult.Run.BrainEvidence = evidence;

            await callbackContext.Callbacks.RewriteBrainInbox(buildResult.Run, CancellationToken.None);

            writtenInbox.Should().NotBeNull();
            writtenInbox.Should().Contain("leaked");
            writtenInbox.Should().NotContain("canary-injected-7f3a");
            writtenInbox.Should().NotContain("canary-mcp-9c1d");
        }
        finally
        {
            await buildResult.DisposeAsync();
        }
    }

    [Fact]
    public async Task CreatePullRequest_SecretsAreMaskedInThePrBodyThroughCallback()
    {
        SetupReporterFactory();
        var repository = new Mock<IRepositoryProvider>();
        repository.Setup(r => r.RepositoryFullName).Returns("test/repo");
        PullRequestInfo? createdPr = null;
        repository.Setup(r => r.CommitAllAsync(It.IsAny<WorkspacePath>(), It.IsAny<string>(),
                It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>(), It.IsAny<IReadOnlyList<string>?>()))
            .ReturnsAsync(Array.Empty<string>());
        repository.Setup(r => r.PushBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        repository.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        repository.Setup(r => r.GetFileChangesAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<FileChangeSummary>());
        repository.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => createdPr = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");
        repository.Setup(r => r.BaseBranch).Returns("main");
        repository.Setup(r => r.FormatCloseReference(It.IsAny<IssueIdentifier>(), It.IsAny<string?>())).Returns("Closes #42");

        var sutBuilder = CreateBuilder();
        var prJob = CreateTestJob() with
        {
            McpServers =
            [
                new McpServerConfig
                {
                    Name = "obs",
                    Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer canary-mcp-9c1d" }
                }
            ]
        };
        var pipelineConfig = new PipelineConfiguration();
        var orchestratorProxy = new OrchestratorProxy(() => _connection, "job-123");
        orchestratorProxy.SetSecretsToMask(new Dictionary<string, string> { ["API_TOKEN"] = "canary-injected-7f3a" });

        var buildResult = await sutBuilder.Build(
            prJob, pipelineConfig, repository.Object, Mock.Of<IAgentProvider>(), null, null,
            orchestratorProxy, () => _connection, _batcher, null, CancellationToken.None);

        try
        {
            buildResult.Run.BranchName = "agent/test-1";
            buildResult.Run.WorkspacePath = "/tmp/workspace";
            buildResult.Run.AcceptanceCriteriaReport = new AcceptanceCriteriaReport
            {
                Summary = "ok",
                Criteria =
                [
                    new CriterionResult
                    {
                        Criterion = "Read canary-injected-7f3a and canary-mcp-9c1d",
                        Status = CriterionStatus.Compliant,
                        Evidence = "canary-injected-7f3a and canary-mcp-9c1d found"
                    }
                ]
            };

            var callbackContext = sutBuilder.CreateStepContext(
                buildResult.ExecutionContext, buildResult.Reporter, CancellationToken.None);

            await callbackContext.Callbacks.CreatePullRequest(buildResult.Run, isDraft: true, CancellationToken.None);

            createdPr.Should().NotBeNull();
            createdPr!.Body.Should().NotContain("canary-injected-7f3a");
            createdPr.Body.Should().NotContain("canary-mcp-9c1d");
            createdPr.Body.Should().Contain("***");
        }
        finally
        {
            await buildResult.DisposeAsync();
        }
    }

    // ── Gate re-check, draft PR, label removal and brain sync callbacks ───

    /// <summary>The callbacks of a built step context and the run they act on.</summary>
    private sealed record CallbacksUnderTest(PipelineExecutionBuildResult Build, IPipelineCallbacks Callbacks) : IAsyncDisposable
    {
        public PipelineRun Run => Build.Run;
        public ValueTask DisposeAsync() => Build.DisposeAsync();
    }

    private async Task<CallbacksUnderTest> BuildCallbacksAsync(
        IRepositoryProvider repoProvider,
        PipelineRunType runType = PipelineRunType.Implementation,
        HubConnection? connection = null,
        CancellationToken stepContextToken = default)
    {
        SetupReporterFactory();
        var builder = CreateBuilder();
        var hub = connection ?? _connection;

        var build = await builder.Build(
            CreateTestJob(runType), new PipelineConfiguration(), repoProvider, Mock.Of<IAgentProvider>(), null, null,
            new OrchestratorProxy(() => hub, "job-123"), () => hub, _batcher, null, CancellationToken.None);
        var stepCtx = builder.CreateStepContext(build.ExecutionContext, build.Reporter, stepContextToken);

        return new CallbacksUnderTest(build, stepCtx.Callbacks);
    }

    private static Mock<IRepositoryProvider> CreateRepositoryMock()
    {
        var repo = new Mock<IRepositoryProvider>();
        repo.Setup(r => r.RepositoryFullName).Returns("test/repo");
        return repo;
    }

    /// <summary>PR #42 changes <paramref name="files"/>. The read honours its token, as a real provider does.</summary>
    private static Mock<IRepositoryProvider> CreateRepositoryWithChangedFiles(params string[] files)
    {
        var repo = CreateRepositoryMock();
        repo.Setup(r => r.GetPullRequestChangedFilesAsync(42, It.IsAny<CancellationToken>()))
            .Returns((int _, CancellationToken token) =>
            {
                token.ThrowIfCancellationRequested();
                return Task.FromResult<PullRequestChangedFiles?>(new PullRequestChangedFiles(files, true, ""));
            });
        return repo;
    }

    private static void GivePullRequest(PipelineRun run)
    {
        run.WorkspacePath = "/tmp/workspace";
        run.PullRequestNumber = "42";
        run.PullRequestBody = "Body";
    }

    [Fact]
    public async Task RecheckGateConfig_GateFileChanged_ConvertsThePrToADraftAndWarns()
    {
        var repo = CreateRepositoryWithChangedFiles("SonarQube.Analysis.xml");
        repo.Setup(r => r.GetOpenPullRequestAsync(42, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PullRequestSummary
            {
                Number = 42,
                Identifier = "42",
                Title = "test PR",
                Description = "",
                Labels = [],
                BranchName = "agent/test-1",
                TargetBranch = "main",
                Url = "https://github.com/org/repo/pull/42",
                IsDraft = true
            });
        await using var sut = await BuildCallbacksAsync(repo.Object);
        GivePullRequest(sut.Run);
        using var cts = new CancellationTokenSource();

        await sut.Callbacks.RecheckGateConfig(sut.Run, cts.Token);

        sut.Run.PullRequestBody.Should().Contain(GateConfigGuard.WarningHeading).And.Contain("SonarQube.Analysis.xml");
        repo.Verify(r => r.UpdatePullRequestAsync(42, null, false, cts.Token), Times.Once);
        repo.Verify(r => r.UpdatePullRequestAsync(42, sut.Run.PullRequestBody, false, cts.Token), Times.Once);
        repo.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        sut.Run.OutputLines.Should().Equal(
            "⚠️ PR #42 changes quality-gate configuration (SonarQube.Analysis.xml) — left as draft for review");
    }

    [Fact]
    public async Task RecheckGateConfig_OnlyOtherFilesChanged_LeavesThePrAlone()
    {
        var repo = CreateRepositoryWithChangedFiles("src/Foo.cs");
        await using var sut = await BuildCallbacksAsync(repo.Object);
        GivePullRequest(sut.Run);
        using var cts = new CancellationTokenSource();

        await sut.Callbacks.RecheckGateConfig(sut.Run, cts.Token);

        // The files were read, so "no update" is the verdict on them and not a skipped check.
        repo.Verify(r => r.GetPullRequestChangedFilesAsync(42, cts.Token), Times.Once);
        repo.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
        sut.Run.PullRequestBody.Should().Be("Body");
        sut.Run.OutputLines.Should().BeEmpty();
    }

    [Fact]
    public async Task RecheckGateConfig_CancelledToken_PropagatesTheCancellation()
    {
        var repo = CreateRepositoryWithChangedFiles("SonarQube.Analysis.xml");
        await using var sut = await BuildCallbacksAsync(repo.Object);
        GivePullRequest(sut.Run);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => sut.Callbacks.RecheckGateConfig(sut.Run, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        repo.Verify(r => r.UpdatePullRequestAsync(
            It.IsAny<int>(), It.IsAny<string?>(), It.IsAny<bool?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    /// <summary>The agent branch is ahead of <c>develop</c>, so a draft PR can be opened for it.</summary>
    private static Mock<IRepositoryProvider> CreateRepositoryWithCommitsAhead()
    {
        var repo = CreateRepositoryMock();
        repo.Setup(r => r.BaseBranch).Returns("develop");
        repo.Setup(r => r.HasCommitsAheadAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        return repo;
    }

    private static void GiveAgentBranch(PipelineRun run)
    {
        run.WorkspacePath = "/tmp/workspace";
        run.BranchName = "agent/test-1";
    }

    [Fact]
    public async Task CreateDraftPrIfNotExists_CreatesOneDraftPr()
    {
        var repo = CreateRepositoryWithCommitsAhead();
        PullRequestInfo? createdPr = null;
        repo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .Callback<PullRequestInfo, CancellationToken>((info, _) => createdPr = info)
            .ReturnsAsync("https://github.com/org/repo/pull/99");
        await using var sut = await BuildCallbacksAsync(repo.Object);
        GiveAgentBranch(sut.Run);
        using var cts = new CancellationTokenSource();

        await sut.Callbacks.CreateDraftPrIfNotExists(sut.Run, cts.Token);

        repo.Verify(r => r.HasCommitsAheadAsync(new WorkspacePath("/tmp/workspace"), cts.Token), Times.Once);
        repo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        repo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), cts.Token), Times.Once);
        createdPr!.IsDraft.Should().BeTrue();
        createdPr.BranchName.Should().Be("agent/test-1");
        createdPr.BaseBranch.Should().Be("develop");
        sut.Run.PullRequestUrl.Should().Be("https://github.com/org/repo/pull/99");
        sut.Run.PullRequestNumber.Should().Be("99");
        sut.Run.IsDraftPr.Should().BeTrue();
        sut.Run.OutputLines.Should().Equal("📋 Draft PR #99 created");
    }

    [Fact]
    public async Task CreateDraftPrIfNotExists_ProviderFails_DoesNotThrow()
    {
        var repo = CreateRepositoryWithCommitsAhead();
        repo.Setup(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("provider unavailable"));
        await using var sut = await BuildCallbacksAsync(repo.Object);
        GiveAgentBranch(sut.Run);

        var act = () => sut.Callbacks.CreateDraftPrIfNotExists(sut.Run, CancellationToken.None);

        await act.Should().NotThrowAsync();
        repo.Verify(r => r.CreatePullRequestAsync(It.IsAny<PullRequestInfo>(), It.IsAny<CancellationToken>()), Times.Once);
        sut.Run.PullRequestUrl.Should().BeNull();
        sut.Run.OutputLines.Should().BeEmpty();
    }

    [Fact]
    public async Task RemoveAllAgentLabels_OnAReviewRun_SendsAnEmptyLabelForThePullRequest()
    {
        await using var hub = new RecordingHubConnection();
        await using var sut = await BuildCallbacksAsync(CreateRepositoryMock().Object, PipelineRunType.Review, hub);

        await sut.Callbacks.RemoveAllAgentLabels(sut.Run.IssueIdentifier, CancellationToken.None);

        hub.Invocations.Where(i => i.MethodName == HubMethodNames.RequestLabelChange)
            .Should().ContainSingle()
            .Which.Args.Should().Equal("job-123", string.Empty, (int)LabelTargetKind.PullRequest);
    }

    [Fact]
    public async Task RemoveAllAgentLabels_CancelledToken_SendsNothing()
    {
        await using var hub = new RecordingHubConnection();
        await using var sut = await BuildCallbacksAsync(CreateRepositoryMock().Object, PipelineRunType.Review, hub);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var act = () => sut.Callbacks.RemoveAllAgentLabels(sut.Run.IssueIdentifier, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        hub.Invocations.Should().NotContain(i => i.MethodName == HubMethodNames.RequestLabelChange);
    }

    [Theory]
    [InlineData(true, 7)]
    [InlineData(false, 3)]
    public async Task ReportBrainSyncResult_SendsBothValuesToTheHub(bool contextLoaded, int knowledgeFileCount)
    {
        await using var hub = new RecordingHubConnection();
        using var stepContextCts = new CancellationTokenSource();
        await using var sut = await BuildCallbacksAsync(
            CreateRepositoryMock().Object, connection: hub, stepContextToken: stepContextCts.Token);

        await sut.Callbacks.ReportBrainSyncResult(contextLoaded, knowledgeFileCount);

        var report = hub.Invocations.Where(i => i.MethodName == HubMethodNames.ReportBrainSyncResult)
            .Should().ContainSingle().Which;
        report.Args.Should().Equal("job-123", contextLoaded, knowledgeFileCount);
        report.CancellationToken.Should().Be(stepContextCts.Token);
    }

    private sealed class NoOpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }
}
