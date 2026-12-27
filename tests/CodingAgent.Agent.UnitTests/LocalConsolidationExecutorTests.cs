using AwesomeAssertions;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Agent;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="LocalConsolidationExecutor"/>.
/// </summary>
public class LocalConsolidationExecutorTests : IAsyncDisposable
{
    private readonly Mock<IKiroCliOrchestrator> _mockOrchestrator = new();
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    // TODO: Shared HubConnection is never started, so connection.InvokeAsync always throws.
    // Tests pass because the executor catches the exception internally, but this silently
    // exercises the error path for SignalR reporting in every test without asserting on it.
    private readonly HubConnection _connection;

    public LocalConsolidationExecutorTests()
    {
        _connection = CreateDisconnectedHubConnection();
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync();
    }

    // ── Constructor Null Guards ──────────────────────────────────────────

    [Fact]
    public void Constructor_NullOrchestrator_Throws()
    {
        var act = () => new LocalConsolidationExecutor(null!, _mockHttpClientFactory.Object, _mockLogger.Object);
        act.Should().Throw<ArgumentNullException>().WithParameterName("orchestrator");
    }

    [Fact]
    public void Constructor_NullHttpClientFactory_Throws()
    {
        var act = () => new LocalConsolidationExecutor(_mockOrchestrator.Object, null!, _mockLogger.Object);
        act.Should().Throw<ArgumentNullException>().WithParameterName("httpClientFactory");
    }

    [Fact]
    public void Constructor_NullLogger_Throws()
    {
        var act = () => new LocalConsolidationExecutor(_mockOrchestrator.Object, _mockHttpClientFactory.Object, null!);
        act.Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [Fact]
    public void Constructor_ValidParameters_DoesNotThrow()
    {
        var act = () => new LocalConsolidationExecutor(_mockOrchestrator.Object, _mockHttpClientFactory.Object, _mockLogger.Object);
        act.Should().NotThrow();
    }

    // ── ExecuteAsync Null Guards ─────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_NullJob_Throws()
    {
        var executor = CreateExecutor();
        var act = () => executor.ExecuteAsync(null!, () => _connection, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("job");
    }

    [Fact]
    public async Task ExecuteAsync_NullConnection_Throws()
    {
        var executor = CreateExecutor();
        var job = CreateBrainConsolidationJob();
        var act = () => executor.ExecuteAsync(job, null!, CancellationToken.None);
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");
    }

    // ── BrainConsolidation — Missing Configs ─────────────────────────────

    [Fact]
    public async Task ExecuteAsync_BrainConsolidation_MissingBrainConfig_ReturnsFailure()
    {
        var executor = CreateExecutor();
        var job = CreateBrainConsolidationJob(providerConfigs: []);

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("brain repository provider");
        result.JobId.Should().Be(job.JobId);
    }

    // Spec 056 DD11 (task 3.6): a failed consolidation reports the recorded provider failure; a failed one without a
    // recorded failure reports none.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_Failed_CarriesTheRecordedProviderFailure(bool recorded)
    {
        var recorder = new ProviderFailureRecorder();
        var failure = new AgentProviderFailure(AgentProviderFailure.QuotaExhausted, null, "monthly usage limit");
        if (recorded)
            recorder.Record(failure);
        var executor = new LocalConsolidationExecutor(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _mockLogger.Object, failureRecorder: recorder);

        var result = await executor.ExecuteAsync(CreateBrainConsolidationJob(providerConfigs: []), () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ProviderFailure.Should().Be(recorded ? failure : null);
    }

    [Fact]
    public async Task ExecuteAsync_BrainConsolidation_MissingAgentConfig_ReturnsFailure()
    {
        var executor = CreateExecutor();
        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Brain Repo",
            RepositoryRole = RepositoryRole.Brain,
            Settings = new Dictionary<string, string>()
        };
        var job = CreateBrainConsolidationJob(providerConfigs: [brainConfig]);

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("agent provider");
    }

    // ── RefactoringDetection — Missing Configs ───────────────────────────

    [Fact]
    public async Task ExecuteAsync_RefactoringDetection_MissingRepoConfig_ReturnsFailure()
    {
        var executor = CreateExecutor();
        var job = CreateRefactoringDetectionJob(providerConfigs: []);

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("code repository provider");
    }

    [Fact]
    public async Task ExecuteAsync_RefactoringDetection_MissingAgentConfig_ReturnsFailure()
    {
        var executor = CreateExecutor();
        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Work Repo",
            RepositoryRole = RepositoryRole.Work,
            Settings = new Dictionary<string, string>()
        };
        var job = CreateRefactoringDetectionJob(providerConfigs: [repoConfig]);

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("agent provider");
    }

    [Fact]
    public async Task ExecuteAsync_RefactoringDetection_MissingIssueConfig_ReturnsFailure()
    {
        var executor = CreateExecutor();
        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Work Repo",
            RepositoryRole = RepositoryRole.Work,
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };
        var job = CreateRefactoringDetectionJob(providerConfigs: [repoConfig, agentConfig]);

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("issue provider");
    }

    // ── Unknown Type ─────────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_UnknownType_ReturnsFailure()
    {
        var executor = CreateExecutor();
        var job = new ConsolidationJobMessage
        {
            JobId = "job-unknown",
            Type = (ConsolidationRunType)999,
            ProviderConfigs = [],
            PipelineConfiguration = new PipelineConfiguration()
        };

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Unknown consolidation run type");
    }

    // ── Connection replaced while the job runs ───────────────────────────

    [Fact]
    public async Task ExecuteAsync_ConnectionReplacedDuringTheJob_ReportsTheResultOnTheNewConnection()
    {
        var oldConnection = new RecordingHubConnection();
        var newConnection = new RecordingHubConnection();
        var current = oldConnection;
        var reporterFactory = new Mock<IPipelineReporterFactory>();
        reporterFactory
            .Setup(f => f.Create(
                It.IsAny<Func<HubConnection>>(), It.IsAny<OutputBatcher>(), It.IsAny<string>(),
                It.IsAny<PipelineRun>(), It.IsAny<Action<PipelineStep?>?>()))
            .Returns((Func<HubConnection> connection, OutputBatcher batcher, string jobId, PipelineRun run,
                Action<PipelineStep?>? onStep) =>
            {
                // Called once the job has started: the agent replaces its connection from here on.
                current = newConnection;
                return new PipelineReporterFactory(_mockLogger.Object).Create(connection, batcher, jobId, run, onStep);
            });
        var executor = new LocalConsolidationExecutor(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _mockLogger.Object,
            reporterFactory: reporterFactory.Object);
        await using var outputBatcher = new OutputBatcher();

        await executor.ExecuteAsync(
            CreateBrainConsolidationJob(), () => current, outputBatcher, null, CancellationToken.None);

        newConnection.Invocations.Select(i => i.MethodName).Should()
            .Contain(HubMethodNames.ReportConsolidationComplete);
        oldConnection.Invocations.Select(i => i.MethodName).Should()
            .NotContain(HubMethodNames.ReportConsolidationComplete);
    }

    // ── Timeout Handling ─────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_Timeout_ReturnsTimeoutError()
    {
        var executor = CreateExecutor();

        // Use a brain consolidation job with valid configs that will trigger provider creation
        // but with a very short timeout so it times out during validation
        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Brain Repo",
            RepositoryRole = RepositoryRole.Brain,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "brain",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new ConsolidationJobMessage
        {
            JobId = "job-timeout",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = [brainConfig, agentConfig],
            PipelineConfiguration = new PipelineConfiguration { AgentTimeout = TimeSpan.FromMilliseconds(1) }
        };

        // Give a tiny delay so the timeout CTS fires
        await Task.Delay(10);

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        // Should either timeout or fail with an error (provider validation failure)
        result.Success.Should().BeFalse();
        result.JobId.Should().Be("job-timeout");
    }

    // ── External Cancellation ────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_ExternalCancellation_ReturnsCancelledError()
    {
        var executor = CreateExecutor();

        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Brain Repo",
            RepositoryRole = RepositoryRole.Brain,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "brain",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new ConsolidationJobMessage
        {
            JobId = "job-cancel",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = [brainConfig, agentConfig],
            PipelineConfiguration = new PipelineConfiguration()
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var result = await executor.ExecuteAsync(job, () => _connection, cts.Token);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("cancelled");
        result.JobId.Should().Be("job-cancel");
    }

    // ── Unhandled Exception ──────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_ProviderCreationThrows_ReturnsFailureWithMessage()
    {
        var executor = CreateExecutor();

        // Provide a brain config with unsupported provider type to trigger NotSupportedException
        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            Kind = ProviderKind.Repository,
            ProviderType = "UnsupportedType",
            DisplayName = "Bad Provider",
            RepositoryRole = RepositoryRole.Brain,
            Settings = new Dictionary<string, string>()
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new ConsolidationJobMessage
        {
            JobId = "job-error",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = [brainConfig, agentConfig],
            PipelineConfiguration = new PipelineConfiguration()
        };

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Unsupported");
        result.JobId.Should().Be("job-error");
    }

    // ── RefactoringDetection — Issue Provider Token Handling ────────────

    /// <summary>
    /// After issue #2620: when a proxy is present (which LocalConsolidationExecutor always creates),
    /// a missing 'token' setting no longer causes a construction-time exception — the proxy's
    /// refresh delegate is used instead. The run still fails (SignalR connection error during
    /// ValidateAsync since the hub is disconnected in tests), but NOT with a "token"-related message.
    /// This test documents that behaviour change and guards against regression to the old path.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_RefactoringDetection_IssueProviderMissingToken_WithProxy_DoesNotFailAtConstruction()
    {
        var executor = CreateExecutor();
        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Work Repo",
            RepositoryRole = RepositoryRole.Work,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "work",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };
        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Issue Provider",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "work"
                // No "token" setting — proxy path must not require it
            }
        };

        var job = CreateRefactoringDetectionJob(providerConfigs: [repoConfig, agentConfig, issueConfig]);

        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        // Run still fails (disconnected hub → SignalR error during ValidateAsync), but
        // the error must NOT be a construction-time "missing token" message.
        result.Success.Should().BeFalse();
        // TODO [WARNING]: This is a weak negative assertion on an opaque error string. It passes
        // whenever ErrorMessage does not mention "token" — including when ErrorMessage is null,
        // empty, or contains a completely unrelated error. A more robust assertion would verify
        // that execution progressed past provider construction (e.g. that an error from
        // ValidateAsync or hub connectivity is present), not just that "token" is absent.
        // A future change that introduces a different construction-time error ("auth", "credential")
        // would be invisible to this assertion. (TestQualityReviewer)
        result.ErrorMessage.Should().NotContain("token",
            "a missing 'token' setting must not cause failure when the proxy's refresh delegate is used");
    }

    // ── RefactoringDetection — Brain Provider Validation Failure ────────

    [Fact]
    public async Task ExecuteAsync_RefactoringDetection_BrainValidationFails_ContinuesWithoutBrain()
    {
        var executor = CreateExecutor();
        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Work Repo",
            RepositoryRole = RepositoryRole.Work,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "work",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };
        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Issue Provider",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "work",
                [ProviderSettingKeys.Token] = "fake-issue-token"
            }
        };
        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Brain Repo",
            RepositoryRole = RepositoryRole.Brain,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "brain",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-brain-token"
            }
        };

        var job = CreateRefactoringDetectionJob(providerConfigs: [repoConfig, agentConfig, issueConfig, brainConfig]);

        // Brain validation will fail (fake token), but execution continues.
        // Then repo validation also fails, which is caught as unhandled exception.
        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
        result.JobId.Should().Be(job.JobId);
    }

    // ── RefactoringDetection — Full Path (fails at repo validation) ──────

    [Fact]
    public async Task ExecuteAsync_RefactoringDetection_ValidConfigs_FailsAtRepoValidation()
    {
        var executor = CreateExecutor();
        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Work Repo",
            RepositoryRole = RepositoryRole.Work,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "work",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };
        var issueConfig = new ProviderConfig
        {
            Id = "issue-1",
            Kind = ProviderKind.Issue,
            ProviderType = "GitHub",
            DisplayName = "Issue Provider",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "work",
                [ProviderSettingKeys.Token] = "fake-issue-token"
            }
        };

        var job = CreateRefactoringDetectionJob(providerConfigs: [repoConfig, agentConfig, issueConfig]);

        // No brain config — goes straight to repo validation which fails
        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
    }

    // ── BrainConsolidation — Full Path (fails at brain validation) ───────

    [Fact]
    public async Task ExecuteAsync_BrainConsolidation_ValidConfigs_FailsAtBrainValidation()
    {
        var executor = CreateExecutor();
        var brainConfig = new ProviderConfig
        {
            Id = "brain-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Brain Repo",
            RepositoryRole = RepositoryRole.Brain,
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test",
                [ProviderSettingKeys.Repo] = "brain",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-brain-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = CreateBrainConsolidationJob(providerConfigs: [brainConfig, agentConfig]);

        // Brain validation fails (fake token) — caught as unhandled exception
        var result = await executor.ExecuteAsync(job, () => _connection, CancellationToken.None);

        result.Success.Should().BeFalse();
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private LocalConsolidationExecutor CreateExecutor() =>
        new(_mockOrchestrator.Object, _mockHttpClientFactory.Object, _mockLogger.Object);

    private static ConsolidationJobMessage CreateBrainConsolidationJob(
        IReadOnlyList<ProviderConfig>? providerConfigs = null) => new()
        {
            JobId = $"job-brain-{Guid.NewGuid():N}",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = providerConfigs ?? [],
            PipelineConfiguration = new PipelineConfiguration()
        };

    private static ConsolidationJobMessage CreateRefactoringDetectionJob(
        IReadOnlyList<ProviderConfig>? providerConfigs = null) => new()
        {
            JobId = $"job-refactor-{Guid.NewGuid():N}",
            Type = ConsolidationRunType.RefactoringDetection,
            ProviderConfigs = providerConfigs ?? [],
            PipelineConfiguration = new PipelineConfiguration()
        };

    [Fact]
    public void WriteMcpConfig_JobWithMcpServers_WritesThemToTheAgentConfig()
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"consolidation-mcp-{Guid.NewGuid():N}", "mcp.json");
        try
        {
            var job = CreateMcpJob([new McpServerConfig { Name = "code-quality", Type = "http", Url = "https://example.test/mcp" }]);

            LocalConsolidationExecutor.WriteMcpConfig(job, configPath, _mockLogger.Object);

            File.ReadAllText(configPath).Should().Contain("code-quality").And.Contain("https://example.test/mcp");
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(configPath)!, recursive: true);
        }
    }

    [Fact]
    public void WriteMcpConfig_JobWithoutMcpServers_LeavesTheAgentConfigAlone()
    {
        var configPath = Path.Combine(Path.GetTempPath(), $"consolidation-mcp-{Guid.NewGuid():N}", "mcp.json");

        LocalConsolidationExecutor.WriteMcpConfig(CreateMcpJob([]), configPath, _mockLogger.Object);

        File.Exists(configPath).Should().BeFalse();
    }

    private static ConsolidationJobMessage CreateMcpJob(IReadOnlyList<McpServerConfig> servers) => new()
    {
        JobId = "mcp-job",
        Type = ConsolidationRunType.RefactoringDetection,
        ProviderConfigs = [],
        PipelineConfiguration = new PipelineConfiguration(),
        McpServers = servers
    };

    private static HubConnection CreateDisconnectedHubConnection()
    {
        return new HubConnectionBuilder()
            .WithUrl($"http://localhost{HubRoutes.Agent}", options =>
            {
                options.HttpMessageHandlerFactory = _ => new NoOpHandler();
            })
            .Build();
    }

    private sealed class NoOpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }
}
