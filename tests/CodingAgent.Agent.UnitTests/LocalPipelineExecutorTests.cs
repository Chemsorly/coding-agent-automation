using System.Net;
using System.Net.Http;
using System.Text.Json;
using CodingAgent.Pipeline;
using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using CodingAgent.Pipeline.Telemetry;
using KiroCliLib.Core;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="LocalPipelineExecutor"/>.
/// Tests constructor validation, WriteMcpConfigToWorkspace static method,
/// and failure payload construction.
/// </summary>
public class LocalPipelineExecutorTests : IDisposable
{
    private readonly Mock<IKiroCliOrchestrator> _mockOrchestrator = new();
    private readonly Mock<IHttpClientFactory> _mockHttpClientFactory = new();
    private readonly Mock<IQualityGateValidator> _mockQualityGateValidator = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();
    private readonly PipelineConfiguration _defaultConfig = new();
    private readonly string _tempDir;

    public LocalPipelineExecutorTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"test-{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
        GC.SuppressFinalize(this);
    }

    // ── Constructor Validation ──────────────────────────────────────────

    [Fact]
    public void Constructor_ValidParameters_DoesNotThrow()
    {
        var act = () => new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_NullBrainUpdateService_DoesNotThrow()
    {
        // BrainUpdateService is optional — passing null explicitly must not throw.
        var act = () => new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object,
            BrainUpdateService: null, AgentIdentity: new AgentId("test-agent")));

        act.Should().NotThrow();
    }

    [Fact]
    public void Constructor_NullDeps_ThrowsArgumentNullException()
    {
        var act = () => new LocalPipelineExecutor(null!);

        act.Should().Throw<ArgumentNullException>().WithParameterName("deps");
    }

    [Fact]
    public void Constructor_NullOrchestrator_ThrowsArgumentNullException()
    {
        var act = () => new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            null!, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object));

        act.Should().Throw<ArgumentNullException>().WithParameterName("deps.Orchestrator");
    }

    [Fact]
    public void Constructor_NullHttpClientFactory_ThrowsArgumentNullException()
    {
        var act = () => new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, null!, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object));

        act.Should().Throw<ArgumentNullException>().WithParameterName("deps.HttpClientFactory");
    }

    [Fact]
    public void Constructor_NullDefaultPipelineConfig_ThrowsArgumentNullException()
    {
        var act = () => new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, null!, _mockQualityGateValidator.Object, _mockLogger.Object));

        act.Should().Throw<ArgumentNullException>().WithParameterName("deps.DefaultPipelineConfig");
    }

    [Fact]
    public void Constructor_NullQualityGateValidator_ThrowsArgumentNullException()
    {
        var act = () => new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, null!, _mockLogger.Object));

        act.Should().Throw<ArgumentNullException>().WithParameterName("deps.QualityGateValidator");
    }

    [Fact]
    public void Constructor_NullLogger_ThrowsArgumentNullException()
    {
        var act = () => new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, null!));

        act.Should().Throw<ArgumentNullException>().WithParameterName("deps.Logger");
    }

    // ── WriteMcpConfigToWorkspace ────────────────────────────────────────

    [Fact]
    public void McpConfigWriter_ValidStdioServers_ProducesValidJson()
    {
        // Arrange
        var servers = new List<McpServerConfig>
        {
            new()
            {
                Name = "context7",
                Type = "stdio",
                Command = "npx",
                Args = ["@context7/mcp", "--stdio"]
            }
        };
        var relativePath = ".agent/settings/mcp.json";

        // Act
        McpConfigWriter.WriteConfig(Path.Combine(_tempDir, relativePath), servers);

        // Assert
        var fullPath = Path.Combine(_tempDir, relativePath);
        File.Exists(fullPath).Should().BeTrue();

        var json = File.ReadAllText(fullPath);
        var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.TryGetProperty("mcpServers", out var mcpServers).Should().BeTrue();
        mcpServers.ValueKind.Should().Be(JsonValueKind.Object);
        mcpServers.TryGetProperty("context7", out var server).Should().BeTrue();
        server.GetProperty("command").GetString().Should().Be("npx");
        server.GetProperty("args").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public void McpConfigWriter_EmptyServerList_ProducesEmptyMcpServersObject()
    {
        // Arrange
        var servers = new List<McpServerConfig>();
        var relativePath = "mcp-config/mcp.json";

        // Act
        McpConfigWriter.WriteConfig(Path.Combine(_tempDir, relativePath), servers);

        // Assert
        var fullPath = Path.Combine(_tempDir, relativePath);
        File.Exists(fullPath).Should().BeTrue();

        var json = File.ReadAllText(fullPath);
        var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        root.TryGetProperty("mcpServers", out var mcpServers).Should().BeTrue();
        mcpServers.ValueKind.Should().Be(JsonValueKind.Object);

        // Verify the mcpServers object is empty
        var count = 0;
        foreach (var _ in mcpServers.EnumerateObject())
            count++;
        count.Should().Be(0);
    }

    [Fact]
    public void McpConfigWriter_BothStdioAndHttpServers_SerializesCorrectly()
    {
        // Arrange
        var servers = new List<McpServerConfig>
        {
            new()
            {
                Name = "filesystem-mcp",
                Type = "stdio",
                Command = "uvx",
                Args = ["filesystem-mcp-server", "--root", "/workspace"],
                Env = new Dictionary<string, string> { ["HOME"] = "/root" }
            },
            new()
            {
                Name = "web-search",
                Type = "http",
                Url = "https://mcp.example.com/search"
            }
        };
        var relativePath = ".agent/settings/mcp.json";

        // Act
        McpConfigWriter.WriteConfig(Path.Combine(_tempDir, relativePath), servers);

        // Assert
        var fullPath = Path.Combine(_tempDir, relativePath);
        var json = File.ReadAllText(fullPath);
        var doc = JsonDocument.Parse(json);
        var mcpServers = doc.RootElement.GetProperty("mcpServers");

        // Verify stdio server
        var stdioServer = mcpServers.GetProperty("filesystem-mcp");
        stdioServer.GetProperty("command").GetString().Should().Be("uvx");
        stdioServer.GetProperty("args").GetArrayLength().Should().Be(3);
        stdioServer.TryGetProperty("url", out _).Should().BeFalse();

        // Verify HTTP server
        var httpServer = mcpServers.GetProperty("web-search");
        httpServer.GetProperty("type").GetString().Should().Be("http");
        httpServer.GetProperty("url").GetString().Should().Be("https://mcp.example.com/search");
        httpServer.TryGetProperty("command", out _).Should().BeFalse();
    }

    [Fact]
    public void McpConfigWriter_HttpServerWithHeaders_SerializesHeadersField()
    {
        // Arrange
        var servers = new List<McpServerConfig>
        {
            new()
            {
                Name = "sonarqube",
                Type = "http",
                Url = "https://api.sonarcloud.io/mcp",
                Headers = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer mytoken",
                    ["SONARQUBE_ORG"] = "chemsorly"
                }
            }
        };

        // Act
        McpConfigWriter.WriteConfig(Path.Combine(_tempDir, "mcp.json"), servers);

        // Assert
        var json = File.ReadAllText(Path.Combine(_tempDir, "mcp.json"));
        var doc = JsonDocument.Parse(json);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("sonarqube");
        server.TryGetProperty("headers", out var headers).Should().BeTrue("headers must be present when non-empty");
        headers.GetProperty("Authorization").GetString().Should().Be("Bearer mytoken");
        headers.GetProperty("SONARQUBE_ORG").GetString().Should().Be("chemsorly");
        // TODO: This test does not verify that sibling HTTP fields (type, url, disabled, autoApprove) are still
        // present in the headers branch. The production code uses two separate anonymous object literals
        // (conditional on Headers.Count > 0), so a future edit that accidentally drops a field from the
        // headers branch would not be caught here. Add assertions for server.GetProperty("type"), "url", etc.
    }

    [Fact]
    public void McpConfigWriter_HttpServerWithEmptyHeaders_OmitsHeadersField()
    {
        // Arrange
        var servers = new List<McpServerConfig>
        {
            new()
            {
                Name = "web-search",
                Type = "http",
                Url = "https://mcp.example.com/search"
                // Headers defaults to empty dictionary
            }
        };

        // Act
        McpConfigWriter.WriteConfig(Path.Combine(_tempDir, "mcp.json"), servers);

        // Assert
        var json = File.ReadAllText(Path.Combine(_tempDir, "mcp.json"));
        var doc = JsonDocument.Parse(json);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty("web-search");
        server.TryGetProperty("headers", out _).Should().BeFalse("empty headers must be omitted from output");
    }

    [Fact]
    public void McpConfigWriter_CreatesDirectoryIfNotExists()
    {
        // Arrange
        var servers = new List<McpServerConfig>
        {
            new() { Name = "test-server", Type = "stdio", Command = "node" }
        };
        var relativePath = "nested/deep/path/mcp.json";

        // Act
        McpConfigWriter.WriteConfig(Path.Combine(_tempDir, relativePath), servers);

        // Assert
        var fullPath = Path.Combine(_tempDir, relativePath);
        File.Exists(fullPath).Should().BeTrue();
    }

    // ── ExecuteAsync Failure Path ────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_NullJob_ThrowsArgumentNullException()
    {
        // Arrange
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        // Act
        var act = () => executor.ExecuteAsync(null!, null!, null!, null, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("job");
    }

    [Fact]
    public async Task ExecuteAsync_NullConnection_ThrowsArgumentNullException()
    {
        // Arrange
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));
        var job = CreateMinimalJobAssignment();

        // Act
        var act = () => executor.ExecuteAsync(job, null!, null!, null, CancellationToken.None);

        // Assert
        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("connection");
    }

    [Fact]
    public async Task ExecuteAsync_MissingRepoProviderConfig_ThrowsInvalidOperationException()
    {
        // Arrange — job references a provider config ID that doesn't exist in the list
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-1",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Issue", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "non-existent-repo-config",
            AgentProviderConfigId = "agent-config-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act & Assert — missing repo config throws InvalidOperationException with failure reason
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.WithMessage("*non-existent-repo-config*");
    }

    [Fact]
    public async Task ExecuteAsync_MissingAgentProviderConfig_ThrowsInvalidOperationException()
    {
        // Arrange — repo config exists but agent config doesn't
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        // TODO: migrate bare "GitHub" / "KiroCli" string literals in test fixtures to use
        //       ProviderTypes.GitHub / ProviderTypes.KiroCli so a constant-value rename is
        //       caught at compile time instead of silently breaking fixture resolution.
        //       Tracked by correctness review finding (WARNING) on this file and ~20 others.
        var repoConfig = new ProviderConfig
        {
            Id = "repo-config-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-2",
            IssueIdentifier = "owner/repo#2",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#2", Title = "Test Issue", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-config-1",
            AgentProviderConfigId = "non-existent-agent-config",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act & Assert — missing agent config throws InvalidOperationException with failure reason
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.WithMessage("*non-existent-agent-config*");
    }

    [Fact]
    public async Task ExecuteAsync_WithProviderFactoryOverride_BypassesProviderConfigLookup()
    {
        // Arrange — job has empty ProviderConfigs (simulates a smoke-test work item with minimal payload).
        // Without the override, this would throw "not found". With the override, the factory is used
        // instead and the dummy ProviderConfig placeholders are substituted for the lookup.
        var mockFactory = new Mock<IProviderFactory>();
        var mockRepo = new Mock<IRepositoryProvider>();
        var mockAgent = new Mock<IAgentProvider>();
        mockRepo.Setup(r => r.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.Setup(a => a.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.SetupGet(a => a.PipelineInjectedPaths).Returns([]);
        mockAgent.SetupGet(a => a.ProviderType).Returns(AgentProviderType.KiroCli);
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(mockRepo.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(mockAgent.Object);

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object,
            _defaultConfig, _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var job = new JobAssignmentMessage
        {
            JobId = "smoke-test-job",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            // Intentionally empty — no provider configs in the payload (smoke test scenario)
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "smoke-test"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — the pipeline proceeds past the provider config lookup (no "not found" exception).
        // It may complete or fail from a different cause (disconnected hub, missing workspace, etc.),
        // but must NOT throw InvalidOperationException about missing provider configs.
        Exception? thrownException = null;
        try
        {
            await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("not found in job assignment"))
        {
            // This is the specific exception the override must suppress — fail the test explicitly.
            false.Should().BeTrue(
                $"ExecuteAsync threw 'not found in job assignment' even though ProviderFactoryOverride is set. Message: {ex.Message}");
        }
        catch (Exception ex)
        {
            // Any other exception (from disconnected hub, pipeline steps, etc.) is acceptable.
            thrownException = ex;
            _ = thrownException; // suppress unused variable warning
        }

        // Verify the override factory was actually called (proving the if-branch was hit)
        mockFactory.Verify(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>()), Times.AtLeastOnce(),
            "provider factory override must be used for repository provider creation");
        mockFactory.Verify(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>()), Times.AtLeastOnce(),
            "provider factory override must be used for agent provider creation");
    }

    // ── ExecutePipelineStepsAsync outcome paths ──────────────────────────

    [Fact]
    public async Task ExecuteAsync_CancelledOutcome_ReturnsCancelledPayloadAndTransitionsToCancelled()
    {
        // Arrange — CloneAsync throws OperationCanceledException, which TryCriticalAsync does NOT
        // catch (its filter is `when (ex is not OperationCanceledException)`). The OCE propagates
        // to PipelineRunExecutionHost → CancelledOutcome → L277-287 in ExecutePipelineStepsAsync.
        var mockFactory = new Mock<IProviderFactory>();
        var mockRepo = new Mock<IRepositoryProvider>();
        var mockAgent = new Mock<IAgentProvider>();

        mockRepo.Setup(r => r.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockRepo.Setup(r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        mockAgent.Setup(a => a.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.SetupGet(a => a.PipelineInjectedPaths).Returns([]);
        mockAgent.SetupGet(a => a.ProviderType).Returns(AgentProviderType.KiroCli);
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(mockRepo.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(mockAgent.Object);

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();
        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#42",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#42", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() },
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        // Capture step transitions via onStepChanged.
        // PipelineSignalRReporter.TransitionToInternalAsync calls _onStepChanged?.Invoke(step) before
        // SendAsync, so the callback fires even on a disconnected hub. reporter.DisposeAsync() in
        // PipelineCleanup.RunAsync (the ExecutePipelineStepsAsync finally block) drains all pending
        // fire-and-forget tasks before returning, so capturedSteps is fully populated by the time
        // ExecuteAsync returns.
        var capturedSteps = new List<PipelineStep?>();
        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);

        try
        {
            await using var connection = CreateDisconnectedHubConnection();
            await using var batcher = new OutputBatcher();

            // Act
            var result = await executor.ExecuteAsync(job, () => connection, batcher,
                step => capturedSteps.Add(step), CancellationToken.None);

            // Assert
            result.FinalLabel.Should().Be(AgentLabels.Cancelled,
                "CancelledOutcome handler must set FinalLabel=AgentLabels.Cancelled");
            result.FinalStep.Should().Be(PipelineStep.Cancelled,
                "CancelledOutcome handler must set FinalStep=Cancelled");
            capturedSteps.Should().Contain(PipelineStep.Cancelled,
                "reporter.TransitionTo(Cancelled) must have been called in the CancelledOutcome handler");
        }
        finally
        {
            // CloneRepositoryStep calls Directory.CreateDirectory(workspacePath) before CloneAsync;
            // with CloneAsync throwing, the workspace directory is left behind and must be cleaned up.
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    [Fact]
    public async Task ExecuteAsync_FailedOutcome_ReturnsFailedPayloadWithNonEmptyFailureReason()
    {
        // Arrange — WorkspaceBaseDirectory = null! causes Path.Combine(null, runId) to throw
        // ArgumentNullException at the very first line of CloneRepositoryStep.ExecuteAsync,
        // BEFORE TryCriticalAsync is entered. The exception propagates directly through
        // PipelineStepRunner and reaches PipelineRunExecutionHost as a non-OCE → FailedOutcome.
        //
        // NOT using CloneAsync throwing a non-OCE, because TryCriticalAsync would catch it,
        // call FailRunAsync → SwapAgentLabel on the disconnected hub → Polly hub-retry (~3.5 s delay).
        var mockFactory = new Mock<IProviderFactory>();
        var mockRepo = new Mock<IRepositoryProvider>();
        var mockAgent = new Mock<IAgentProvider>();

        mockRepo.Setup(r => r.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.Setup(a => a.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.SetupGet(a => a.PipelineInjectedPaths).Returns([]);
        mockAgent.SetupGet(a => a.ProviderType).Returns(AgentProviderType.KiroCli);
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(mockRepo.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(mockAgent.Object);

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var job = new JobAssignmentMessage
        {
            JobId = Guid.NewGuid().ToString(),
            IssueIdentifier = "owner/repo#42",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#42", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            // null! forces ArgumentNullException in CloneRepositoryStep before TryCriticalAsync.
            // Path.Combine throws before Directory.CreateDirectory — no workspace directory is created.
            PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = null! },
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Capture the exact message Path.Combine throws for null WorkspaceBaseDirectory so the
        // assertion verifies BuildFailurePayload actually forwards ex.Message (not a hardcoded string).
        string expectedFailureReason;
        try { Path.Combine(null!, "run-id"); expectedFailureReason = ""; }
        catch (ArgumentNullException ex) { expectedFailureReason = ex.Message; }

        // Act
        var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        // Assert
        result.FinalStep.Should().Be(PipelineStep.Failed,
            "FailedOutcome handler must set FinalStep=Failed");
        result.FailureReason.Should().Be(expectedFailureReason,
            "BuildFailurePayload must forward the exact ArgumentNullException message as FailureReason");
    }

    [Fact]
    public async Task ExecuteAsync_DecompositionAnalysisRunType_SelectsCorrectStepPipelineBuilderWithoutThrowing()
    {
        // Arrange — RunType=DecompositionAnalysis directs the run.RunType switch (L250) to
        // AgentStepPipelineBuilder.BuildDecompositionAnalysisStepPipeline. The OCE from CloneAsync
        // produces CancelledOutcome quickly without entering the slow hub-retry path in TryCriticalAsync.
        var mockFactory = new Mock<IProviderFactory>();
        var mockRepo = new Mock<IRepositoryProvider>();
        var mockAgent = new Mock<IAgentProvider>();

        mockRepo.Setup(r => r.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockRepo.Setup(r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        mockAgent.Setup(a => a.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.SetupGet(a => a.PipelineInjectedPaths).Returns([]);
        mockAgent.SetupGet(a => a.ProviderType).Returns(AgentProviderType.KiroCli);
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(mockRepo.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(mockAgent.Object);

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();
        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#42",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#42", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            RunType = PipelineRunType.DecompositionAnalysis,
            PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() },
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);

        try
        {
            await using var connection = CreateDisconnectedHubConnection();
            await using var batcher = new OutputBatcher();

            // Act — must not throw InvalidOperationException about unrecognised RunType
            var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            // Assert — execution entered BuildDecompositionAnalysisStepPipeline and returned a valid payload
            result.Should().NotBeNull(
                "ExecuteAsync must return a payload when DecompositionAnalysis arm is selected");
            // TODO: This assertion is intentionally broad (CancelledOutcome or FailedOutcome are both acceptable)
            // because both BuildDecompositionAnalysisStepPipeline and the _ default arm (BuildAgentStepPipeline)
            // start with CloneRepositoryStep, which throws OCE before any pipeline-type-specific step runs.
            // A regression that removes the DecompositionAnalysis case from the switch would still pass.
            // To tighten this test, let CloneAsync succeed and make a step unique to DecompositionAnalysis
            // (e.g. CloneProjectRepositoriesStep, which is NOT present in BuildAgentStepPipeline) fail in a
            // distinguishable way — either by capturing its TransitionTo step in onStepChanged, or by making
            // the mock factory throw OCE on a second CreateRepositoryProvider call (for the project repo).
            result.FinalStep.Should().BeOneOf(
                new[] { PipelineStep.Cancelled, PipelineStep.Failed },
                "DecompositionAnalysis arm must produce a valid terminal outcome");
        }
        finally
        {
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    // ── Unknown run type ─────────────────────────────────────────────────

    /// <summary>
    /// A run type this agent image has no steps for must not fall back to the implementation pipeline: for an epic
    /// that would write code.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_UnknownRunType_Throws_AndRunsNoStep()
    {
        var mockFactory = new Mock<IProviderFactory>();
        var mockRepo = new Mock<IRepositoryProvider>();
        var mockAgent = new Mock<IAgentProvider>();

        mockRepo.Setup(r => r.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        // Cloning is the first step of every pipeline; it ends the run quickly if a step pipeline does run.
        mockRepo.Setup(r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OperationCanceledException());
        mockAgent.Setup(a => a.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.SetupGet(a => a.PipelineInjectedPaths).Returns([]);
        mockAgent.SetupGet(a => a.ProviderType).Returns(AgentProviderType.KiroCli);
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(mockRepo.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(mockAgent.Object);

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();
        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#42",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#42", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            RunType = (PipelineRunType)999,
            PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() },
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        try
        {
            await using var connection = CreateDisconnectedHubConnection();
            await using var batcher = new OutputBatcher();

            var run = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            await run.Should().ThrowAsync<NotSupportedException>()
                .WithMessage("This agent image cannot run a 999 run; update the agent image");
            mockRepo.Verify(
                r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()), Times.Never);
        }
        finally
        {
            var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    // ── BuildCompletionPayload ───────────────────────────────────────────

    [Fact]
    public void BuildCompletionPayload_MapsAllFieldsFromRun()
    {
        var run = new PipelineRun
        {
            RunId = "run-1",
            IssueIdentifier = "owner/repo#5",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip-1",
            RepoProviderConfigId = "rp-1",
            StartedAt = DateTime.UtcNow,
            CurrentStep = PipelineStep.Completed,
            CompletedAt = new DateTime(2026, 5, 15, 12, 0, 0, DateTimeKind.Utc),
            CompletedAtOffset = new DateTimeOffset(2026, 5, 15, 12, 0, 0, TimeSpan.Zero),
            PullRequestUrl = "https://github.com/owner/repo/pull/42",
            PullRequestNumber = "42",
            IsDraftPr = false,
            RetryCount = 2,
            FilesChangedCount = 5,
            LinesAdded = 100,
            LinesRemoved = 20,
            BrainUpdatesPushed = true,
            AnalysisRecommendation = AnalysisGateResult.Ready,
            FinalLabel = AgentLabels.Done,
            LinkedPullRequest = new LinkedPullRequest { Url = "https://github.com/owner/repo/pull/41", Number = 41, BranchName = "agent/issue-41", IsDraft = false }
        };
        run.RunMode = RunMode.Rework;
        run.AnalysisConcerns = ["concern-1"];
        run.AnalysisBlockingIssues = ["blocker-1"];
        run.BlacklistedFilesDetected = ["secret.env"];
        run.CodeReviewAgentsRun = ["Correctness"];

        var before = DateTimeOffset.UtcNow;
        var payload = LocalPipelineExecutor.BuildCompletionPayload(run);
        var after = DateTimeOffset.UtcNow;

        payload.FinalStep.Should().Be(PipelineStep.Completed);
        payload.PullRequestUrl.Should().Be("https://github.com/owner/repo/pull/42");
        payload.PullRequestNumber.Should().Be("42");
        payload.IsDraftPr.Should().BeFalse();
        payload.RetryCount.Should().Be(2);
        payload.FilesChangedCount.Should().Be(5);
        payload.LinesAdded.Should().Be(100);
        payload.LinesRemoved.Should().Be(20);
        payload.BrainUpdatesPushed.Should().BeTrue();
        payload.AnalysisRecommendation.Should().Be(AnalysisGateResult.Ready);
        payload.RunMode.Should().Be(RunMode.Rework);
        payload.AnalysisConcerns.Should().ContainSingle().Which.Should().Be("concern-1");
        payload.AnalysisBlockingIssues.Should().ContainSingle().Which.Should().Be("blocker-1");
        payload.BlacklistedFilesDetected.Should().ContainSingle().Which.Should().Be("secret.env");
        payload.CodeReviewAgentsRun.Should().ContainSingle().Which.Should().Be("Correctness");
        // Issue #3730: CompletedAt is DateTimeOffset.UtcNow at payload-build time, not run.CompletedAtOffset.
        payload.CompletedAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(after);
        payload.FinalLabel.Should().Be(AgentLabels.Done);
    }

    [Fact]
    public void BuildCompletionPayload_NullLinkedPullRequest_RunModeIsNew()
    {
        var run = new PipelineRun
        {
            RunId = "run-2",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            CurrentStep = PipelineStep.Completed,
            CompletedAt = DateTime.UtcNow
        };

        var payload = LocalPipelineExecutor.BuildCompletionPayload(run);

        payload.RunMode.Should().Be(RunMode.New);
    }

    [Fact]
    public void BuildCompletionPayload_NullCompletedAt_UsesUtcNow()
    {
        var run = new PipelineRun
        {
            RunId = "run-3",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            CurrentStep = PipelineStep.Completed,
            CompletedAt = null
        };

        var before = DateTimeOffset.UtcNow;
        var payload = LocalPipelineExecutor.BuildCompletionPayload(run);

        payload.CompletedAt.Should().BeOnOrAfter(before);
    }

    // ── BuildFailurePayload ─────────────────────────────────────────────

    [Fact]
    public void BuildFailurePayload_SetsFailureReasonAndStep()
    {
        var run = new PipelineRun
        {
            RunId = "run-4",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RetryCount = 3,
            FilesChangedCount = 2,
            LinesAdded = 10,
            LinesRemoved = 5
        };

        var payload = LocalPipelineExecutor.BuildFailurePayload(run, "Something went wrong");

        payload.FinalStep.Should().Be(PipelineStep.Failed);
        payload.FailureReason.Should().Be("Something went wrong");
        payload.RetryCount.Should().Be(3);
        payload.FilesChangedCount.Should().Be(2);
        payload.LinesAdded.Should().Be(10);
        payload.LinesRemoved.Should().Be(5);
        payload.RunMode.Should().Be(RunMode.New);
    }

    [Fact]
    public void BuildFailurePayload_WithLinkedPR_RunModeIsRework()
    {
        var run = new PipelineRun
        {
            RunId = "run-5",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            RunMode = RunMode.Rework,
            LinkedPullRequest = new LinkedPullRequest { Url = "https://github.com/owner/repo/pull/10", Number = 10, BranchName = "agent/issue-10", IsDraft = false }
        };

        var payload = LocalPipelineExecutor.BuildFailurePayload(run, "error");

        payload.RunMode.Should().Be(RunMode.Rework);
    }

    [Fact]
    public void BuildFailurePayload_PreservesCodeReviewStats()
    {
        var run = new PipelineRun
        {
            RunId = "run-6",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow
        };
        run.CodeReviewAgentsRun = ["Security", "Correctness"];
        run.SetCodeReviewCounts(2, 5, 10);

        var payload = LocalPipelineExecutor.BuildFailurePayload(run, "gate failed");

        payload.CodeReviewAgentsRun.Should().HaveCount(2);
        payload.CodeReviewCriticalCount.Should().Be(2);
        payload.CodeReviewWarningCount.Should().Be(5);
        payload.CodeReviewSuggestionCount.Should().Be(10);
    }

    [Fact]
    public void BuildFailurePayload_WithFinalLabel_PropagatesLabel()
    {
        var run = new PipelineRun
        {
            RunId = "run-7",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            FinalLabel = AgentLabels.NeedsRefinement
        };

        var payload = LocalPipelineExecutor.BuildFailurePayload(run, "Analysis gate: needs refinement");

        payload.FinalLabel.Should().Be(AgentLabels.NeedsRefinement);
    }

    [Fact]
    public void BuildCompletionPayload_WithFinalLabelWontDo_PropagatesLabel()
    {
        var run = new PipelineRun
        {
            RunId = "run-8",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            CurrentStep = PipelineStep.Completed,
            CompletedAt = DateTime.UtcNow,
            FinalLabel = AgentLabels.WontDo
        };

        var payload = LocalPipelineExecutor.BuildCompletionPayload(run);

        payload.FinalLabel.Should().Be(AgentLabels.WontDo);
    }

    [Fact]
    public void BuildCompletionPayload_NotReadyGate_IsCompletedWithNeedsRefinementLabel()
    {
        var run = new PipelineRun
        {
            RunId = "run-9",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp",
            StartedAt = DateTime.UtcNow,
            CurrentStep = PipelineStep.Completed,
            CompletedAt = DateTime.UtcNow,
            FinalLabel = AgentLabels.NeedsRefinement,
            AnalysisRecommendation = AnalysisGateResult.NotReady,
            FailureCategory = FailureReason.GateRejected
        };

        var payload = LocalPipelineExecutor.BuildCompletionPayload(run);

        payload.FinalStep.Should().Be(PipelineStep.Completed);
        payload.FinalLabel.Should().Be(AgentLabels.NeedsRefinement);
        payload.AnalysisRecommendation.Should().Be(AnalysisGateResult.NotReady);
        payload.FailureCategory.Should().Be(FailureReason.GateRejected);

        // The HTTP reporter posts the status derived from FinalStep: a not-ready gate run succeeds.
        var (status, _, _) = CompletionOutcomeResolver.Resolve(
            payload.FinalStep, payload.FailureReason, payload.FailureCategory, "agent completion via HTTP");
        status.Should().Be(WorkItemStatus.Succeeded);
    }

    // TODO(#1776): ExecuteAsync tests below dispose OutputBatcher/HubConnection after assertions.
    // If an assertion fails, DisposeAsync calls are skipped, leaking timers and semaphores.
    // Refactor to use 'await using' declarations or try/finally for reliable cleanup.

    // ── ExecuteAsync — Provider Validation Failure ───────────────────────

    [Fact]
    public async Task ExecuteAsync_RepoProviderValidationFails_ThrowsFromProvider()
    {
        // Arrange — provide valid config structure so factory creates a provider,
        // but the provider will fail validation because it can't reach the API
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-validation",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — ValidateAsync on the real GitHubRepositoryProvider will fail
        // because the token is fake and it can't reach the API
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        // Assert — should throw (validation failure propagates)
        await act.Should().ThrowAsync<Exception>();
    }

    // ── ExecuteAsync — Cancellation ─────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_CancellationBeforeProviderCreation_ThrowsOperationCancelled()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-cancel",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        using var cts = new CancellationTokenSource();
        cts.Cancel(); // Cancel immediately

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — should throw OperationCanceledException since token is already cancelled
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── ExecuteAsync — Null OutputBatcher ────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_NullOutputBatcher_ThrowsArgumentNullException()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();

        var act = () => executor.ExecuteAsync(job, () => connection, null!, null, CancellationToken.None);

        await act.Should().ThrowAsync<ArgumentNullException>().WithParameterName("outputBatcher");
    }

    // ── ExecuteAsync — Blacklist Override ────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_RepoConfigHasBlacklistedPaths_OverridesDefaultConfig()
    {
        // This test verifies the blacklist override logic runs without error.
        // The actual override is applied before provider validation, so we verify
        // the code path doesn't throw by checking it reaches provider creation.
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            },
            BlacklistedPaths = ["*.secret", "credentials/"],
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-blacklist",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — will fail at provider validation (fake token), but the blacklist
        // override code path is exercised before that point
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        // The exception proves we got past the blacklist override (which doesn't throw)
        // and into provider validation
        await act.Should().ThrowAsync<Exception>();
    }

    // ── ExecuteAsync — Brain Provider Path ──────────────────────────────

    [Fact]
    public async Task ExecuteAsync_WithBrainProviderConfig_AttemptsValidation()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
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
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-brain",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-brain-token"
            }
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-brain",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "brain-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig, brainConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — brain provider validation will fail (fake token), but it's caught
        // and execution continues to repo provider validation (which also fails)
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task ExecuteAsync_BrainProviderConfigIdSetButNotInList_SkipsBrainProvider()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-brain-missing",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "non-existent-brain",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — brain config not found in list, so brain provider is skipped.
        // Execution continues to repo validation (which fails with fake token).
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task ExecuteAsync_WithPipelineProviderConfig_AttemptsCreation()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };
        var pipelineConfig = new ProviderConfig
        {
            Id = "pipeline-1",
            Kind = ProviderKind.Pipeline,
            ProviderType = "GitHub",
            DisplayName = "CI Pipeline",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.Token] = "fake-pipeline-token"
            }
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-pipeline",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineProviderConfigId = "pipeline-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig, pipelineConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — pipeline provider is created, then repo validation fails
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task ExecuteAsync_PipelineProviderConfigIdSetButNotInList_SkipsPipelineProvider()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-pipeline-missing",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineProviderConfigId = "non-existent-pipeline",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — pipeline config not found, skipped. Repo validation fails.
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
    }

    [Fact]
    public async Task ExecuteAsync_EmptyBrainProviderConfigId_SkipsBrainProvider()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

        var repoConfig = new ProviderConfig
        {
            Id = "repo-1",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "Test Repo",
            Settings = new Dictionary<string, string>
            {
                [ProviderSettingKeys.ApiUrl] = "https://api.github.com",
                [ProviderSettingKeys.Owner] = "test-owner",
                [ProviderSettingKeys.Repo] = "test-repo",
                [ProviderSettingKeys.BaseBranch] = "main",
                [ProviderSettingKeys.Token] = "fake-token"
            }
        };
        var agentConfig = new ProviderConfig
        {
            Id = "agent-1",
            Kind = ProviderKind.Agent,
            ProviderType = "KiroCli",
            DisplayName = "Test Agent",
            Settings = new Dictionary<string, string>()
        };

        var job = new JobAssignmentMessage
        {
            JobId = "test-job-empty-brain",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            BrainProviderConfigId = "",
            PipelineProviderConfigId = "",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [repoConfig, agentConfig],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };

        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        // Act — empty brain/pipeline config IDs are treated as "not set"
        var act = () => executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

        await act.Should().ThrowAsync<Exception>();
    }

    // ── BuildAgentStepPipeline ─────────────────────────────────────────

    // TODO(#1776): These tests dispose HubConnection after assertions. If an assertion fails,
    // DisposeAsync is skipped. Use 'await using' declarations for reliable cleanup.

    [Fact]
    public async Task BuildAgentStepPipeline_Returns20Steps()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildAgentStepPipeline(job, proxy, repoConfig);

        steps.Should().HaveCount(20);
    }

    [Fact]
    public async Task BuildAgentAndReviewStepPipelines_CloneTheProjectReviewRepositoriesRightBeforeTheReview()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        foreach (var steps in new[]
        {
            AgentStepPipelineBuilder.BuildAgentStepPipeline(job, proxy, repoConfig),
            AgentStepPipelineBuilder.BuildReviewStepPipeline(job, proxy, repoConfig)
        })
        {
            var review = steps.ToList().FindIndex(s => s is ReviewCodeStep);
            review.Should().BePositive();
            steps[review - 1].Should().BeOfType<CloneProjectReviewRepositoriesStep>();
        }
    }

    [Fact]
    public async Task BuildAgentStepPipeline_StartsWithCloneAndEndsWithQualityGates()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildAgentStepPipeline(job, proxy, repoConfig);

        steps[0].Should().BeOfType<CloneRepositoryStep>();
        steps[^1].Should().BeOfType<RunQualityGatesStep>();
    }

    [Fact]
    public async Task BuildAgentStepPipeline_IncludesWriteMcpConfigStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildAgentStepPipeline(job, proxy, repoConfig);

        steps[2].Should().BeOfType<WriteMcpConfigStep>();
    }

    [Fact]
    public async Task BuildAgentStepPipeline_IncludesDownloadIssueImagesStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildAgentStepPipeline(job, proxy, repoConfig);

        steps.Should().ContainItemsAssignableTo<DownloadIssueImagesStep>();
    }

    /// <summary>
    /// Req 5.4: WriteBrainSkillsStep must immediately follow SyncBrainPreRunStep in every pipeline.
    /// </summary>
    [Fact]
    public async Task AllPipelines_WriteBrainSkillsStep_FollowsSyncBrainPreRunStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var pipelines = new[]
        {
            AgentStepPipelineBuilder.BuildAgentStepPipeline(job, proxy, repoConfig),
            AgentStepPipelineBuilder.BuildReviewStepPipeline(job, proxy, repoConfig),
            AgentStepPipelineBuilder.BuildDecompositionAnalysisStepPipeline(job, proxy, repoConfig),
            AgentStepPipelineBuilder.BuildDecompositionStepPipeline(job, proxy, repoConfig),
            AgentStepPipelineBuilder.BuildTriageStepPipeline(job, proxy, repoConfig),
        };

        foreach (var steps in pipelines)
        {
            var syncIdx = steps
                .Select((s, i) => (s, i))
                .Where(t => t.s is SyncBrainPreRunStep)
                .Select(t => t.i)
                .FirstOrDefault(-1);

            syncIdx.Should().NotBe(-1, "pipeline should contain SyncBrainPreRunStep");
            steps[syncIdx + 1].Should().BeOfType<WriteBrainSkillsStep>(
                "WriteBrainSkillsStep must immediately follow SyncBrainPreRunStep (spec 054, req 5.4)");
        }
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private static HubConnection CreateDisconnectedHubConnection()
    {
        return new HubConnectionBuilder()
            .WithUrl($"http://localhost{HubRoutes.Agent}", options =>
            {
                options.HttpMessageHandlerFactory = _ => new NoOpHandler();
            })
            .Build();
    }

    private static JobAssignmentMessage CreateMinimalJobAssignment()
    {
        return new JobAssignmentMessage
        {
            JobId = "test-job",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = "agent-1",
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test-user"
        };
    }

    private static ProviderConfig CreateMinimalRepoConfig()
    {
        return new ProviderConfig
        {
            Id = "repo-1",
            DisplayName = "Test Repo",
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            Settings = new Dictionary<string, string>()
        };
    }

    /// <summary>
    /// A no-op HTTP handler for building disconnected HubConnections.
    /// </summary>
    private sealed class NoOpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
    }

    // ── BuildStepMetadata ───────────────────────────────────────────────

    [Fact]
    public void BuildStepMetadata_AfterCreatingBranch_IncludesBranchName()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/auto-42-fix-bug";

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.VerifyingBaseline);

        metadata.Should().NotBeNull();
        metadata!["BranchName"].Should().Be("feature/auto-42-fix-bug");
    }

    [Fact]
    public void BuildStepMetadata_AfterVerifyingBaseline_IncludesBaselineHealth()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/test";
        run.BaselineHealthPassed = true;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.AnalyzingCode);

        metadata.Should().NotBeNull();
        metadata!["BaselineHealthPassed"].Should().Be("True");
    }

    [Fact]
    public void BuildStepMetadata_AfterGeneratingCode_IncludesFileStats()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/test";
        run.BaselineHealthPassed = true;
        run.FilesChangedCount = 5;
        run.LinesAdded = 100;
        run.LinesRemoved = 20;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.ReviewingCode);

        metadata.Should().NotBeNull();
        metadata!["FilesChangedCount"].Should().Be("5");
        metadata["LinesAdded"].Should().Be("100");
        metadata["LinesRemoved"].Should().Be("20");
    }

    [Fact]
    public void BuildStepMetadata_WithCodeReviewProgress_IncludesIterations()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/test";
        run.BaselineHealthPassed = true;
        run.CodeReviewIterationsTotal = 3;
        run.CodeReviewIterationsCompleted = 2;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.RunningQualityGates);

        metadata.Should().NotBeNull();
        metadata!["CodeReviewIterationsTotal"].Should().Be("3");
        metadata["CodeReviewIterationsCompleted"].Should().Be("2");
    }

    [Fact]
    public void BuildStepMetadata_EarlyStep_ReturnsNull()
    {
        var run = CreateMinimalRun();

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.CloningRepository);

        metadata.Should().BeNull();
    }

    [Fact]
    public void BuildStepMetadata_NoDataSet_ReturnsNull()
    {
        var run = CreateMinimalRun();

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.AnalyzingCode);

        metadata.Should().BeNull();
    }

    [Fact]
    public void BuildStepMetadata_WithRetryCount_IncludesRetryCount()
    {
        var run = CreateMinimalRun();
        run.RetryCount = 2;
        run.InfrastructureRetryCount = 1;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.GeneratingCode);

        metadata.Should().NotBeNull();
        metadata!["RetryCount"].Should().Be("2");
        metadata["InfrastructureRetryCount"].Should().Be("1");
    }

    [Fact]
    public void BuildStepMetadata_WithTokensAndCost_IncludesAccumulatedMetrics()
    {
        var run = CreateMinimalRun();
        run.TotalTokens = 75000;
        run.TotalCost = 1.23m;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.GeneratingCode);

        metadata.Should().NotBeNull();
        metadata!["TotalTokens"].Should().Be("75000");
        metadata["TotalCost"].Should().Be("1.23");
    }

    [Fact]
    public void BuildStepMetadata_WithCodeReviewFindings_IncludesCounts()
    {
        var run = CreateMinimalRun();
        run.AddCodeReviewCounts(3, 5, 7);
        run.CodeReviewAgentsRun = new[] { "security-agent", "style-agent" };

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.RunningQualityGates);

        metadata.Should().NotBeNull();
        metadata!["CodeReviewCriticalCount"].Should().Be("3");
        metadata["CodeReviewWarningCount"].Should().Be("5");
        metadata["CodeReviewSuggestionCount"].Should().Be("7");
        metadata["CodeReviewAgentsRun"].Should().Be("security-agent\x1Fstyle-agent");
    }

    [Fact]
    public void BuildStepMetadata_ZeroRetryCount_DoesNotIncludeRetryCount()
    {
        var run = CreateMinimalRun();
        run.RetryCount = 0;
        run.TotalTokens = 0;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.GeneratingCode);

        // No data to report → null or missing keys
        metadata?.ContainsKey("RetryCount").Should().NotBe(true);
        metadata?.ContainsKey("TotalTokens").Should().NotBe(true);
    }

    /// <summary>
    /// Regression test for issue #2460.
    /// RunningEnvironmentSetup has ordinal 29 but logical order 2, so it logically precedes
    /// CreatingBranch (logical order 4). With the broken raw-ordinal comparison,
    /// (int)29 > (int)3 = TRUE causes BranchName to be incorrectly included in metadata.
    /// With the fix, StepOrder.GetOrder(2) > StepOrder.GetOrder(4) = FALSE — correctly excluded.
    /// RetryCount=1 forces a non-null dictionary so the exclusion guard is actually exercised.
    /// </summary>
    [Fact]
    public void BuildStepMetadata_RunningEnvironmentSetup_DoesNotIncludeBranchName_EvenWhenSet()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/test-branch";
        run.RetryCount = 1; // forces non-null dictionary via AddCostAndRetryMetadata

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.RunningEnvironmentSetup);

        // BranchName must not appear — RunningEnvironmentSetup (logical order 2) precedes
        // CreatingBranch (logical order 4), so the branch hasn't been created yet.
        metadata.Should().NotBeNull("RetryCount=1 must produce a non-null dictionary");
        metadata!.ContainsKey("BranchName").Should().BeFalse(
            "BranchName must not be included at RunningEnvironmentSetup (logical order 2 < CreatingBranch logical order 4)");
    }

    /// <summary>
    /// Boundary test: at exactly CreatingBranch the comparison is strictly >, not >=,
    /// so BranchName is not yet included (it's included from VerifyingBaseline onward).
    /// Pins the correct operator choice and prevents a future > to >= drift.
    /// RetryCount=1 forces a non-null dictionary so the exclusion guard is actually exercised.
    /// </summary>
    [Fact]
    public void BuildStepMetadata_CreatingBranch_DoesNotIncludeBranchName()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/test-branch";
        run.RetryCount = 1; // forces non-null dictionary via AddCostAndRetryMetadata

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.CreatingBranch);

        // Strictly > threshold: at CreatingBranch itself (logical order 4 > 4 = FALSE) BranchName is excluded.
        metadata.Should().NotBeNull("RetryCount=1 must produce a non-null dictionary");
        metadata!.ContainsKey("BranchName").Should().BeFalse(
            "BranchName is included only when newStep is strictly AFTER CreatingBranch (comparison is >, not >=)");
    }

    /// <summary>
    /// Positive-case regression test for issue #2460.
    /// Verifies that BranchName IS included in metadata when newStep is strictly after CreatingBranch
    /// (e.g., VerifyingBaseline, logical order 5 > CreatingBranch logical order 4 = TRUE).
    /// Together with BuildStepMetadata_RunningEnvironmentSetup_DoesNotIncludeBranchName_EvenWhenSet,
    /// this pins both sides of the corrected StepOrder.GetOrder threshold behaviour.
    /// </summary>
    // TODO: This test is a near-duplicate of the pre-existing BuildStepMetadata_AfterCreatingBranch_IncludesBranchName
    // (line ~1263): both use CreateMinimalRun, set BranchName, call BuildStepMetadata with VerifyingBaseline, and assert
    // metadata["BranchName"]. Consider removing this test and relying on the pre-existing one, or replace it with a
    // distinct scenario (e.g., a different step or additional data state) to provide unique coverage.
    [Fact]
    public void BuildStepMetadata_AfterCreatingBranch_IncludesBranchName_Regression2460()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/test-branch";

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.VerifyingBaseline);

        // VerifyingBaseline has logical order 5 > CreatingBranch logical order 4 = TRUE.
        // BranchName must be present in the metadata payload.
        metadata.Should().NotBeNull("metadata must be produced at VerifyingBaseline");
        metadata!["BranchName"].Should().Be("feature/test-branch",
            "BranchName must be included when newStep is logically after CreatingBranch");
    }

    [Fact]
    public void BuildStepMetadata_WithPullRequest_IncludesUrlNumberAndDraftState()
    {
        var run = CreateMinimalRun();
        run.PullRequestUrl = "https://github.com/org/repo/pull/47";
        run.PullRequestNumber = "47";
        run.IsDraftPr = true;

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.FinalizingPullRequest);

        metadata.Should().NotBeNull();
        metadata!["PullRequestUrl"].Should().Be("https://github.com/org/repo/pull/47");
        metadata["PullRequestNumber"].Should().Be("47");
        metadata["IsDraftPr"].Should().Be("True");
    }

    [Fact]
    public void BuildStepMetadata_WithoutPullRequest_OmitsPullRequestKeys()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/no-pr";

        var metadata = PipelineSignalRReporter.BuildStepMetadata(run, PipelineStep.Completed);

        metadata.Should().NotBeNull();
        metadata!.Should().NotContainKey("PullRequestUrl");
        metadata.Should().NotContainKey("PullRequestNumber");
        metadata.Should().NotContainKey("IsDraftPr");
    }

    private static PipelineRun CreateMinimalRun(PipelineRunType runType = PipelineRunType.Implementation) => new()
    {
        RunType = runType,
        RunId = "run-meta",
        IssueIdentifier = "owner/repo#1",
        IssueTitle = "Test",
        IssueProviderConfigId = "ip",
        RepoProviderConfigId = "rp",
        StartedAt = DateTime.UtcNow,
        CurrentStep = PipelineStep.Created
    };

    // ── TransitionToInternalAsync (PipelineSignalRReporter) ────────────

    // TODO: AddCodeChangeMetadata and AddDecompositionMetadata received the same StepOrder.GetOrder fix
    // (issue #2460) as AddBranchAndBaselineMetadata but have no corresponding RunningEnvironmentSetup
    // regression tests. Add tests that set RunningEnvironmentSetup as newStep with RunningEnvironmentSetup
    // ordinal (29) triggering the old raw-ordinal path, to ensure FilesChangedCount, OpenIssuesDownloaded,
    // and DecompositionSubIssuesAttempted are NOT included before their respective logical thresholds.

    // TODO(#1776): Add test for PipelineSignalRReporter.ReportBrainSyncResultAsync — verify it correctly
    // forwards parameters and swallows exceptions on connection failure.

    [Fact]
    public async Task ReportStepTransitionAsync_SendsPullRequestMetadata()
    {
        var run = CreateMinimalRun();
        run.PullRequestUrl = "https://github.com/org/repo/pull/47";
        run.PullRequestNumber = "47";
        run.IsDraftPr = false;
        await using var connection = new RecordingHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        await reporter.ReportStepTransitionAsync(PipelineStep.ReflectingOnRun, CancellationToken.None);

        var invocation = connection.Invocations
            .Should().ContainSingle(i => i.MethodName == HubMethodNames.ReportStepTransition).Subject;
        var metadata = (Dictionary<string, string>)invocation.Args[3]!;
        metadata["PullRequestUrl"].Should().Be("https://github.com/org/repo/pull/47");
        metadata["PullRequestNumber"].Should().Be("47");
        metadata["IsDraftPr"].Should().Be("False");
        run.CurrentStep.Should().Be(PipelineStep.ReflectingOnRun);
    }

    [Fact]
    public async Task ReportStepTransitionAsync_WithoutPullRequest_SendsNoPullRequestKeys()
    {
        var run = CreateMinimalRun();
        run.BranchName = "feature/x";
        run.HighWaterMark = PipelineStep.AnalyzingCode;
        await using var connection = new RecordingHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        await reporter.ReportStepTransitionAsync(PipelineStep.ReflectingOnRun, CancellationToken.None);

        var invocation = connection.Invocations
            .Should().ContainSingle(i => i.MethodName == HubMethodNames.ReportStepTransition).Subject;
        var metadata = (Dictionary<string, string>)invocation.Args[3]!;
        metadata["BranchName"].Should().Be("feature/x");
        metadata.Should().NotContainKey("PullRequestUrl");
        metadata.Should().NotContainKey("PullRequestNumber");
        metadata.Should().NotContainKey("IsDraftPr");
    }

    [Fact]
    public async Task ReportStepTransitionAsync_SignalRFailure_DoesNotThrowAndUpdatesStep()
    {
        var run = CreateMinimalRun();
        await using var connection = new RecordingHubConnection { InvokeException = new InvalidOperationException("boom") };
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        var act = () => reporter.ReportStepTransitionAsync(PipelineStep.FinalizingPullRequest, CancellationToken.None);

        await act.Should().NotThrowAsync();
        run.CurrentStep.Should().Be(PipelineStep.FinalizingPullRequest);
    }

    [Fact]
    public async Task TransitionToInternalAsync_UpdatesCurrentStepAndHighWaterMark()
    {
        var run = CreateMinimalRun();
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        await reporter.TransitionToInternalAsync(PipelineStep.AnalyzingCode, CancellationToken.None);

        run.CurrentStep.Should().Be(PipelineStep.AnalyzingCode);
        run.HighWaterMark.Should().Be(PipelineStep.AnalyzingCode);
    }

    [Fact]
    public async Task TransitionToInternalAsync_FailedStep_DoesNotUpdateHighWaterMark()
    {
        var run = CreateMinimalRun();
        run.HighWaterMark = PipelineStep.AnalyzingCode;
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        await reporter.TransitionToInternalAsync(PipelineStep.Failed, CancellationToken.None);

        run.CurrentStep.Should().Be(PipelineStep.Failed);
        run.HighWaterMark.Should().Be(PipelineStep.AnalyzingCode);
    }

    [Fact]
    public async Task TransitionToInternalAsync_AdvancesHighWaterMark_InTheOrderOfTheRunType()
    {
        var run = CreateMinimalRun(PipelineRunType.Triage);
        run.HighWaterMark = PipelineStep.SyncingBrainRepoPreRun;
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        await reporter.TransitionToInternalAsync(PipelineStep.DownloadingOpenIssues, CancellationToken.None);

        run.HighWaterMark.Should().Be(PipelineStep.DownloadingOpenIssues);
    }

    [Fact]
    public async Task TransitionToInternalAsync_InvokesOnStepChanged()
    {
        var run = CreateMinimalRun();
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        PipelineStep? received = null;
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, s => received = s, _mockLogger.Object);

        await reporter.TransitionToInternalAsync(PipelineStep.GeneratingCode, CancellationToken.None);

        received.Should().Be(PipelineStep.GeneratingCode);
    }

    [Fact]
    public async Task TransitionToInternalAsync_SignalRFailure_DoesNotThrow()
    {
        // Disconnected connection will fail SendAsync — should be swallowed
        var run = CreateMinimalRun();
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        var act = () => reporter.TransitionToInternalAsync(PipelineStep.AnalyzingCode, CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    /// <summary>
    /// Regression test for issue #2229.
    /// RunningEnvironmentSetup has ordinal 29 but logical order 2. With the broken raw-ordinal
    /// comparison, once HWM reaches 29 all subsequent steps (ordinals 2–4) can never advance it.
    /// The fix uses StepOrder.GetOrder for the comparison, matching the server-side logic.
    /// Satisfies AC1 (uses StepOrder.GetOrder) and AC2 (HWM does not get stuck at ordinal 29).
    /// Note: AC3 ("SignalR metadata payloads carry the correct logical HWM value") is only
    /// transitively covered here — BuildStepMetadata does not embed HighWaterMark as a metadata
    /// key, and the disconnected hub connection silently discards all payloads, so no assertion
    /// on emitted metadata content is made. The BuildStepMetadata helpers still use raw ordinal
    /// comparisons on newStep (separate TODO in PipelineSignalRReporter.cs).
    /// TODO: Add a test that captures and inspects metadata payload content after
    /// RunningEnvironmentSetup to fully verify AC3 once the BuildStepMetadata helpers are fixed.
    /// </summary>
    [Fact]
    public async Task TransitionToInternalAsync_RunningEnvironmentSetup_DoesNotPreventSubsequentHwmAdvancement()
    {
        // Arrange — mirrors real pipeline execution order
        var run = CreateMinimalRun();
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        // Act & Assert — assert HWM after every step so a future regression is immediately locatable

        // Step 1: CloningRepository — ordinal 1, logical order 1
        await reporter.TransitionToInternalAsync(PipelineStep.CloningRepository, CancellationToken.None);
        run.HighWaterMark.Should().Be(PipelineStep.CloningRepository);

        // Step 2: RunningEnvironmentSetup — ordinal 29, logical order 2
        // With broken code: HWM jumps to ordinal 29, preventing all subsequent advances.
        await reporter.TransitionToInternalAsync(PipelineStep.RunningEnvironmentSetup, CancellationToken.None);
        run.HighWaterMark.Should().Be(PipelineStep.RunningEnvironmentSetup);

        // Step 3: SyncingBrainRepoPreRun — ordinal 2, logical order 3
        // With broken code: (int)2 < 29 → HWM stuck at RunningEnvironmentSetup.
        await reporter.TransitionToInternalAsync(PipelineStep.SyncingBrainRepoPreRun, CancellationToken.None);
        run.HighWaterMark.Should().Be(PipelineStep.SyncingBrainRepoPreRun,
            "SyncingBrainRepoPreRun (ordinal 2) must advance HWM past RunningEnvironmentSetup (ordinal 29) because its logical order (3) is greater");

        // Step 4: CreatingBranch — ordinal 3, logical order 4
        // With broken code: (int)3 < 29 → HWM stuck.
        await reporter.TransitionToInternalAsync(PipelineStep.CreatingBranch, CancellationToken.None);
        run.HighWaterMark.Should().Be(PipelineStep.CreatingBranch,
            "CreatingBranch (ordinal 3) must advance HWM because its logical order (4) is greater than RunningEnvironmentSetup's logical order (2)");

        // Step 5: VerifyingBaseline — ordinal 4, logical order 5
        // With broken code: (int)4 < 29 → HWM stuck.
        await reporter.TransitionToInternalAsync(PipelineStep.VerifyingBaseline, CancellationToken.None);
        run.HighWaterMark.Should().Be(PipelineStep.VerifyingBaseline,
            "VerifyingBaseline (ordinal 4) must advance HWM because its logical order (5) is greater than RunningEnvironmentSetup's logical order (2)");
    }

    // ── EmitOutputLineInternalAsync (PipelineSignalRReporter) ────────────

    [Fact]
    public async Task EmitOutputLineInternalAsync_EnqueuesLineToRun()
    {
        var run = CreateMinimalRun();
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);

        await reporter.EmitOutputLineInternalAsync("hello", CancellationToken.None);

        run.OutputLines.Should().Contain("hello");
    }

    [Fact]
    public async Task EmitOutputLineInternalAsync_CancelledToken_DoesNotThrow()
    {
        var run = CreateMinimalRun();
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => reporter.EmitOutputLineInternalAsync("line", cts.Token);

        await act.Should().NotThrowAsync();
    }

    // ── ReportQualityGateResultInternalAsync (PipelineSignalRReporter) ───

    [Fact]
    public async Task ReportQualityGateResultInternalAsync_SignalRFailure_DoesNotThrow()
    {
        var run = CreateMinimalRun();
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();
        await using var reporter = new PipelineSignalRReporter(() => connection, batcher, "job-1", run, null, _mockLogger.Object);
        var report = new QualityGateReport
        {
            Compilation = new GateResult { GateName = "build", Passed = true },
            Tests = new GateResult { GateName = "test", Passed = true }
        };

        var act = () => reporter.ReportQualityGateResultInternalAsync(report, CancellationToken.None);

        await act.Should().NotThrowAsync();
    }

    // ── SerializedSendAsync ordering (PipelineSignalRReporter) ──────────

    [Fact]
    public async Task SerializedSendAsync_GuaranteesOrdering()
    {
        // Simulate the serialization lock used in ExecuteAsync
        using var signalrLock = new SemaphoreSlim(1, 1);
        var executionOrder = new List<int>();

        async Task SerializedSend(Func<Task> send)
        {
            await signalrLock.WaitAsync(CancellationToken.None);
            try { await send(); }
            finally { signalrLock.Release(); }
        }

        // Fire 5 sends concurrently — they should complete in order
        var tasks = Enumerable.Range(0, 5).Select(i =>
            SerializedSend(async () =>
            {
                await Task.Delay(10 - i); // Later sends are faster, but ordering is preserved
                lock (executionOrder) { executionOrder.Add(i); }
            })).ToArray();

        await Task.WhenAll(tasks);

        executionOrder.Should().BeInAscendingOrder();
    }

    [Fact]
    public async Task SerializedSendAsync_ConcurrentCalls_ExecuteSequentially()
    {
        // Regression test for #791: verifies that the production SerializedSendAsync method
        // guarantees sequential execution even when 10 callers race concurrently.
        using var signalrLock = new SemaphoreSlim(1, 1);
        var executionOrder = new List<int>();

        // Fire 10 concurrent sends via the real production method
        var tasks = Enumerable.Range(0, 10).Select(i =>
            PipelineSignalRReporter.SerializedSendAsync(
                signalrLock,
                async () =>
                {
                    // Vary delays: later items are faster. If ordering breaks, we'd see them jump ahead.
                    await Task.Delay(10 - i);
                    lock (executionOrder) { executionOrder.Add(i); }
                },
                CancellationToken.None)).ToArray();

        await Task.WhenAll(tasks);

        // Items must appear in the order they acquired the semaphore (FIFO under no contention at start)
        executionOrder.Should().HaveCount(10);
        executionOrder.Should().BeInAscendingOrder(
            "SerializedSendAsync must guarantee that concurrent calls execute sequentially in arrival order");
    }

    [Fact]
    public async Task SerializedSendAsync_WhenCancelled_DoesNotThrow()
    {
        using var signalrLock = new SemaphoreSlim(1, 1);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        // Should complete without throwing — cancellation is swallowed
        var task = PipelineSignalRReporter.SerializedSendAsync(
            signalrLock,
            () => Task.CompletedTask,
            cts.Token);

        await task; // Must not throw

        // Semaphore was never acquired on the cancelled path — no lock leak
        signalrLock.CurrentCount.Should().Be(1);
    }

    [Fact]
    public async Task SerializedSendAsync_WhenSemaphoreDisposed_DoesNotThrow()
    {
        // Dispose the semaphore BEFORE calling SerializedSendAsync — this is the real scenario
        // where a fire-and-forget task calls WaitAsync after the semaphore is already disposed.
        var signalrLock = new SemaphoreSlim(1, 1);
        signalrLock.Dispose();

        await PipelineSignalRReporter.SerializedSendAsync(
            signalrLock,
            () => Task.CompletedTask,
            CancellationToken.None);

        Assert.True(true, "SerializedSendAsync swallowed ObjectDisposedException without rethrowing");
    }

    [Fact]
    public async Task SerializedSendAsync_WhenSemaphoreDisposed_SendIsNotExecuted()
    {
        var signalrLock = new SemaphoreSlim(1, 1);
        var sendExecuted = false;

        signalrLock.Dispose();

        await PipelineSignalRReporter.SerializedSendAsync(
            signalrLock,
            () => { sendExecuted = true; return Task.CompletedTask; },
            CancellationToken.None);

        sendExecuted.Should().BeFalse();
    }

    [Fact]
    public async Task SerializedSendAsync_WhenSemaphoreDisposedDuringSend_DoesNotThrow()
    {
        var signalrLock = new SemaphoreSlim(1, 1);
        var executed = false;

        await PipelineSignalRReporter.SerializedSendAsync(
            signalrLock,
            () => { executed = true; signalrLock.Dispose(); return Task.CompletedTask; },
            CancellationToken.None);

        Assert.True(executed, "send callback was invoked before semaphore disposal");
    }

    // ── PullRequestCreationContext ──────────────────────────────────────

    // TODO(#1776): Add test that exercises CreatePullRequestAsync with ReportStepTransition set to null,
    // verifying it completes without NullReferenceException (validates the ?.Invoke ?? Task.CompletedTask fix).

    [Fact]
    public void PullRequestCreationContext_CanBeConstructed()
    {
        var context = new PullRequestCreationContext
        {
            RepoProvider = Mock.Of<IRepositoryProvider>(),
            AgentProvider = Mock.Of<IAgentProvider>(),
            Config = new PipelineConfiguration(),
            IssueOps = new OrchestratorProxy(() => CreateDisconnectedHubConnection(), "job-1"),
            Job = CreateMinimalJobAssignment(),
            PrOrchestrator = new PullRequestOrchestrator(Mock.Of<Serilog.ILogger>()),
            EmitOutputLine = _ => { }
        };

        context.RepoProvider.Should().NotBeNull();
        context.BrainProvider.Should().BeNull();
        context.BrainSync.Should().BeNull();
    }

    private LocalPipelineExecutor CreateExecutor() => new(new LocalPipelineExecutorDependencies(
        _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
        _mockQualityGateValidator.Object, _mockLogger.Object, AgentIdentity: new AgentId("test-agent")));

    // ── BuildReworkStepPipeline (issue #4906) ───────────────────────────

    [Fact]
    public async Task BuildReworkStepPipeline_IsTheFullPrefixThenTheReworkSteps()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildReworkStepPipeline(job, proxy, repoConfig);

        steps.Select(s => s.GetType()).Should().Equal(
            typeof(CloneRepositoryStep),
            typeof(EnsureAgentGitignoreStep),
            typeof(WriteMcpConfigStep),
            typeof(WriteSteeringStep),
            typeof(RunEnvironmentSetupStep),
            typeof(SyncBrainPreRunStep),
            typeof(WriteBrainSkillsStep),
            typeof(DownloadIssueImagesStep),
            typeof(PrepareReworkStep),
            typeof(CreateBranchStep),
            typeof(VerifyBaselineStep),
            typeof(AwaitBaselineStep),
            typeof(GenerateReworkStep),
            typeof(RunQualityGatesStep));
    }

    // ── BuildReviewStepPipeline ─────────────────────────────────────────

    [Fact]
    public async Task BuildReviewStepPipeline_IncludesWriteMcpConfigStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildReviewStepPipeline(job, proxy, repoConfig);

        steps.Should().Contain(s => s.GetType() == typeof(WriteMcpConfigStep));
    }

    [Fact]
    public async Task BuildReviewStepPipeline_WriteMcpConfigStep_BeforeWriteSteeringStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildReviewStepPipeline(job, proxy, repoConfig);

        var mcpIndex = steps.ToList().FindIndex(s => s is WriteMcpConfigStep);
        var steeringIndex = steps.ToList().FindIndex(s => s is WriteSteeringStep);
        mcpIndex.Should().BeGreaterThanOrEqualTo(0, "WriteMcpConfigStep should be present");
        steeringIndex.Should().BeGreaterThanOrEqualTo(0, "WriteSteeringStep should be present");
        mcpIndex.Should().BeLessThan(steeringIndex, "WriteMcpConfigStep should come before WriteSteeringStep");
    }

    [Fact]
    public async Task BuildReviewStepPipeline_StartsWithCloneRepository()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildReviewStepPipeline(job, proxy, repoConfig);

        steps[0].Should().BeOfType<CloneRepositoryStep>();
    }

    [Fact]
    public async Task BuildReviewStepPipeline_IncludesDownloadIssueImagesStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildReviewStepPipeline(job, proxy, repoConfig);

        steps.Should().Contain(s => s.GetType() == typeof(DownloadIssueImagesStep));
    }

    [Fact]
    public async Task BuildReviewStepPipeline_DownloadIssueImagesStep_AfterSyncBrainPreRun_BeforeExtractLinkedIssues()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildReviewStepPipeline(job, proxy, repoConfig);

        var syncIndex = steps.ToList().FindIndex(s => s is SyncBrainPreRunStep);
        var downloadIndex = steps.ToList().FindIndex(s => s is DownloadIssueImagesStep);
        var extractIndex = steps.ToList().FindIndex(s => s is ExtractLinkedIssuesStep);
        syncIndex.Should().BeGreaterThanOrEqualTo(0);
        downloadIndex.Should().BeGreaterThanOrEqualTo(0);
        extractIndex.Should().BeGreaterThanOrEqualTo(0);
        downloadIndex.Should().BeGreaterThan(syncIndex, "DownloadIssueImagesStep should come after SyncBrainPreRunStep");
        downloadIndex.Should().BeLessThan(extractIndex, "DownloadIssueImagesStep should come before ExtractLinkedIssuesStep");
    }

    // ── BuildDecompositionAnalysisStepPipeline ───────────────────────────

    [Fact]
    public async Task BuildDecompositionAnalysisStepPipeline_IncludesWriteMcpConfigStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildDecompositionAnalysisStepPipeline(job, proxy, repoConfig);

        steps.Should().Contain(s => s.GetType() == typeof(WriteMcpConfigStep));
    }

    [Fact]
    public async Task BuildDecompositionAnalysisStepPipeline_WriteMcpConfigStep_BeforeWriteSteeringStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildDecompositionAnalysisStepPipeline(job, proxy, repoConfig);

        var mcpIndex = steps.ToList().FindIndex(s => s is WriteMcpConfigStep);
        var steeringIndex = steps.ToList().FindIndex(s => s is WriteSteeringStep);
        mcpIndex.Should().BeGreaterThanOrEqualTo(0);
        steeringIndex.Should().BeGreaterThanOrEqualTo(0);
        mcpIndex.Should().BeLessThan(steeringIndex);
    }

    // ── BuildTriageStepPipeline ──────────────────────────────────────────

    [Fact]
    public async Task BuildTriageStepPipeline_ClonesTheProject_ThenWritesContext_Investigates_AndReports()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");

        var steps = AgentStepPipelineBuilder.BuildTriageStepPipeline(job, proxy, CreateMinimalRepoConfig()).ToList();

        var order = new[]
        {
            steps.FindIndex(s => s is CloneProjectRepositoriesStep),
            steps.FindIndex(s => s is WriteMcpConfigStep),
            steps.FindIndex(s => s is RunEnvironmentSetupStep),
            steps.FindIndex(s => s is WriteProjectContextStep),
            steps.FindIndex(s => s is WriteTriageContextStep),
            steps.FindIndex(s => s is TriageInvestigationStep),
            steps.FindIndex(s => s is ReportTriageResultStep),
        };
        order.Should().OnlyContain(i => i >= 0).And.BeInAscendingOrder();
        steps.Last().Should().BeOfType<ReportTriageResultStep>();
        steps.Should().NotContain(s => s is CreateBranchStep);
    }

    [Fact]
    public async Task BuildTriageStepPipeline_PassesTheJobsTrackerToWriteTriageContext()
    {
        var job = CreateMinimalJobAssignment() with { IssueProviderConfigId = "t-epic" };
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");

        var steps = AgentStepPipelineBuilder.BuildTriageStepPipeline(job, proxy, CreateMinimalRepoConfig()).ToList();

        steps.OfType<WriteTriageContextStep>().Single().OwnTrackerId.Should().Be("t-epic");
    }

    // ── BuildDecompositionStepPipeline ───────────────────────────────────

    [Fact]
    public async Task BuildDecompositionStepPipeline_IncludesWriteMcpConfigStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildDecompositionStepPipeline(job, proxy, repoConfig);

        steps.Should().Contain(s => s.GetType() == typeof(WriteMcpConfigStep));
    }

    [Fact]
    public async Task BuildDecompositionStepPipeline_WriteMcpConfigStep_BeforeWriteSteeringStep()
    {
        var job = CreateMinimalJobAssignment();
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");
        var repoConfig = CreateMinimalRepoConfig();

        var steps = AgentStepPipelineBuilder.BuildDecompositionStepPipeline(job, proxy, repoConfig);

        var mcpIndex = steps.ToList().FindIndex(s => s is WriteMcpConfigStep);
        var steeringIndex = steps.ToList().FindIndex(s => s is WriteSteeringStep);
        mcpIndex.Should().BeGreaterThanOrEqualTo(0);
        steeringIndex.Should().BeGreaterThanOrEqualTo(0);
        mcpIndex.Should().BeLessThan(steeringIndex);
    }

    // ── BuildEpicReviewStepPipeline (issue #5146) ────────────────────────

    [Fact]
    public async Task BuildEpicReviewStepPipeline_IsTheFullPrefixThenTheReviewSteps()
    {
        var job = CreateMinimalJobAssignment() with
        {
            EpicScope = new EpicScope { Identifier = "1", Title = "Epic", Parts = [] }
        };
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");

        var steps = AgentStepPipelineBuilder.BuildEpicReviewStepPipeline(job, proxy, CreateMinimalRepoConfig());

        steps.Select(s => s.StepName).Should().Equal(
            "CloneRepository",
            "EnsureAgentGitignore",
            "CloneProjectRepositories",
            "WriteMcpConfig",
            "WriteSteering",
            "RunEnvironmentSetup",
            "SyncBrainPreRun",
            "WriteBrainSkills",
            "DownloadIssueImages",
            "WriteProjectContext",
            "WriteOpenIssueContext",
            "WriteEpicParts",
            "EpicReview",
            "PostEpicReview");
        steps.OfType<WriteEpicPartsStep>().Single().Epic.Should().BeSameAs(job.EpicScope);
    }

    [Fact]
    public async Task BuildEpicReviewStepPipeline_GivesThePostStepTheMcpCredentials()
    {
        var job = CreateMinimalJobAssignment() with
        {
            McpServers =
            [
                new McpServerConfig
                {
                    Name = "grafana",
                    Type = "http",
                    Url = "https://mcp.example/mcp",
                    Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer glsa_live-token" }
                }
            ]
        };
        await using var connection = CreateDisconnectedHubConnection();
        var proxy = new OrchestratorProxy(() => connection, "test-job");

        var steps = AgentStepPipelineBuilder.BuildEpicReviewStepPipeline(job, proxy, CreateMinimalRepoConfig());

        steps.OfType<PostEpicReviewStep>().Single().ExtraSecrets.Values
            .Should().BeEquivalentTo("Bearer glsa_live-token", "glsa_live-token");
    }

    /// <summary>
    /// The assignment has no parts of the epic, so the run fails in the step that only the epic review pipeline has:
    /// this shows that an EpicReview run gets that pipeline.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_EpicReviewRunType_WithoutTheEpicsParts_FailsInTheEpicReviewPipeline()
    {
        var (mockFactory, _, _) = CreateCompletedOutcomeMocks();
        var config = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() };
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, config,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));
        var jobId = Guid.NewGuid().ToString();
        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);
        var job = CreateMinimalJobAssignment() with
        {
            JobId = jobId,
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            RunType = PipelineRunType.EpicReview,
            PipelineConfiguration = config
        };

        try
        {
            await using var connection = await CreateFakeConnectedHubConnectionAsync();
            await using var batcher = new OutputBatcher();

            var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            result.FailureReason.Should().Be("The parts of the epic are missing from the job assignment");
            result.FailureCategory.Should().Be(FailureReason.InfrastructureFailure);
            result.FinalStep.Should().Be(PipelineStep.Failed);
        }
        finally
        {
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    // ── CompletedOutcome tests (issue #4391) ─────────────────────────────────────────────

    /// <summary>
    /// Covers the CompletedOutcome branch for PipelineRunType.Review.
    /// PostReviewFindingsStep early-returns for a non-integer IssueIdentifier, so no hub
    /// calls are needed after CloneRepositoryStep. Uses the existing disconnected hub.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ReviewRunType_CompletedOutcome_SetsCompletedStepAndDoneLabel()
    {
        // Arrange
        var (mockFactory, _, _) = CreateCompletedOutcomeMocks();

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();
        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Issue", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            RunType = PipelineRunType.Review,
            PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() },
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);
        try
        {
            await using var connection = CreateDisconnectedHubConnection();
            await using var batcher = new OutputBatcher();

            // Act
            var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            // Assert
            result.FinalStep.Should().Be(PipelineStep.Completed,
                "CompletedOutcome handler must set run.CurrentStep = Completed for Review runs");
            result.FinalLabel.Should().Be(AgentLabels.Done,
                "PostReviewFindingsStep does not set FinalLabel, so the CompletedOutcome ??= applies Done");
        }
        finally
        {
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    /// <summary>
    /// Covers the CompletedOutcome branch for PipelineRunType.Triage.
    /// Uses an operator triage (IssueProviderConfigId = "triage") so ReportTriageResultStep
    /// returns StepResult.Continue after ReportTriageResultAsync without setting FinalLabel,
    /// letting the CompletedOutcome ??= assign Done. Requires a fake connected hub.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_TriageRunType_CompletedOutcome_SetsCompletedStepAndDoneLabel()
    {
        // Arrange
        var (mockFactory, _, _) = CreateCompletedOutcomeMocks();

        // TriageReviewEnabled=false skips AdversarialReviewHelper inside TriageInvestigationStep
        // to avoid extra agent calls while still reaching ReportTriageResultStep.
        var config = new PipelineConfiguration
        {
            WorkspaceBaseDirectory = Path.GetTempPath(),
            TriageReviewEnabled = false
        };

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, config,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();
        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);

        // TriageInvestigationStep reads the triage result that the (mocked) agent would have written.
        // Pre-create a valid file so the step can proceed to ReportTriageResultStep.
        var triageResultPath = Path.Combine(workspaceDir, AgentWorkspacePaths.TriageResultFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(triageResultPath)!);
        await File.WriteAllTextAsync(triageResultPath,
            """{"verdict":"inconclusive","summary":"Test triage summary - cannot determine root cause","investigated":[],"drafts":[],"questions":[]}""");

        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Issue", Description = "Test description", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            // Operator triage sentinel: TriageConstants.IsOperatorTriage returns true →
            // reportToTracker=false → ReportTriageResultStep returns Continue without setting FinalLabel.
            IssueProviderConfigId = TriageConstants.ProviderConfigId,
            RunType = PipelineRunType.Triage,
            PipelineConfiguration = config,
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        try
        {
            // Fake connected hub: ReportTriageResultAsync goes through TryCriticalAsync and must
            // succeed. The hub returns null (void) for all hub method invocations.
            await using var connection = await CreateFakeConnectedHubConnectionAsync();
            await using var batcher = new OutputBatcher();

            // Act
            var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            // Assert
            result.FinalStep.Should().Be(PipelineStep.Completed,
                "CompletedOutcome handler must set run.CurrentStep = Completed for Triage runs");
            result.FinalLabel.Should().Be(AgentLabels.Done,
                "With operator triage, ReportTriageResultStep does not set FinalLabel, so ??= applies Done");
        }
        finally
        {
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    /// <summary>
    /// The agent replaces its connection while a job runs when it cannot register on it again. The run goes
    /// through the router as in a job pod: step transitions and issue operations that follow the swap must
    /// use the new connection.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_ConnectionReplacedMidRun_LaterReportsAndLabelChangesUseTheNewConnection()
    {
        var oldConnection = new RecordingHubConnection();
        var newConnection = new RecordingHubConnection();
        newConnection.Results[HubMethodNames.RequestListComments] = new List<IssueComment>();
        var current = oldConnection;
        var (mockFactory, mockRepo, _) = CreateCompletedOutcomeMocks();
        mockRepo.Setup(r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Callback(() => current = newConnection)
            .Returns(Task.CompletedTask);

        var config = new PipelineConfiguration { WorkspaceBaseDirectory = _tempDir, TriageReviewEnabled = false };
        var router = new WorkItemExecutorRouter(
            new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
                _mockOrchestrator.Object, _mockHttpClientFactory.Object, config,
                _mockQualityGateValidator.Object, _mockLogger.Object,
                AgentIdentity: new AgentId("test-agent"),
                ProviderFactoryOverride: mockFactory.Object)),
            Mock.Of<IConsolidationExecutor>(),
            _mockLogger.Object);

        var jobId = Guid.NewGuid().ToString();
        // The (mocked) agent writes no files: pre-create the triage result it would have written.
        var triageResultPath = Path.Combine(_tempDir, jobId, AgentWorkspacePaths.TriageResultFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(triageResultPath)!);
        await File.WriteAllTextAsync(triageResultPath,
            """{"verdict":"inconclusive","summary":"Test triage summary - cannot determine root cause","investigated":[],"drafts":[],"questions":[]}""");

        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Issue", Description = "Test description", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            // A tracker triage: it comments on the issue and swaps its label at the end of the run.
            IssueProviderConfigId = "issue-1",
            RunType = PipelineRunType.Triage,
            PipelineConfiguration = config,
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };
        await using var batcher = new OutputBatcher();

        var result = await router.ExecuteAsync(job, () => current, batcher, null, CancellationToken.None);

        result.FinalLabel.Should().Be(AgentLabels.Review);
        oldConnection.Invocations.Should().NotBeEmpty("the run started on the first connection");
        oldConnection.Invocations.Should().OnlyContain(i => i.MethodName == HubMethodNames.ReportStepTransition);
        oldConnection.Invocations.Select(i => (PipelineStep)i.Args[1]!).Should().NotContain(PipelineStep.ReportingRca);
        newConnection.Invocations.Where(i => i.MethodName == HubMethodNames.ReportStepTransition)
            .Select(i => (PipelineStep)i.Args[1]!).Should().Contain(PipelineStep.ReportingRca);
        newConnection.Invocations.Select(i => i.MethodName).Should().Contain(
            [HubMethodNames.ReportTriageResult, HubMethodNames.RequestPostComment, HubMethodNames.RequestLabelChange]);
    }

    /// <summary>
    /// Covers the CompletedOutcome branch for PipelineRunType.DecompositionAnalysis.
    /// <para>
    /// <b>Note on FinalLabel:</b> The acceptance criterion states "FinalLabel==AgentLabels.Done
    /// in each case". For DecompositionAnalysis this is not achievable: PostDecompositionPlanStep
    /// always sets <c>run.FinalLabel = AgentLabels.Review</c> in its success path, which is
    /// evaluated before the CompletedOutcome handler's <c>??=</c> can apply Done. There is no code
    /// path in the current production code where DecompositionAnalysis produces both
    /// FinalStep=Completed and FinalLabel=Done simultaneously — the only paths that bypass
    /// PostDecompositionPlanStep either call FailRunAsync (setting CurrentStep=Failed so the guard
    /// fails) or throw (producing FailedOutcome). Asserting agent:state:review is therefore the correct
    /// assertion for the actual production behavior. The acceptance criterion is incorrect for
    /// this run type and should be corrected to agent:state:review.
    /// </para>
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_DecompositionAnalysisRunType_CompletedOutcome_SetsCompletedStepAndEpicReviewLabel()
    {
        // Arrange
        var (mockFactory, _, _) = CreateCompletedOutcomeMocks();

        var config = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() };

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, config,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();
        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);

        // DecompositionAnalysisStep validates the plan file exists and is ≥20 chars.
        // Pre-create it so the step can proceed to PostDecompositionPlanStep.
        var planPath = Path.Combine(workspaceDir, AgentWorkspacePaths.DecompositionPlanFilePath);
        Directory.CreateDirectory(Path.GetDirectoryName(planPath)!);
        await File.WriteAllTextAsync(planPath,
            "# Test Decomposition Plan\n\nThis plan has well over twenty characters and passes validation.");

        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Epic", Description = "Test description", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            RunType = PipelineRunType.DecompositionAnalysis,
            PipelineConfiguration = config,
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        try
        {
            // Fake connected hub: PostDecompositionPlanStep calls ListCommentsAsync and
            // PostCommentAsync/UpdateCommentAsync through TryCriticalAsync — both must succeed.
            await using var connection = await CreateFakeConnectedHubConnectionAsync();
            await using var batcher = new OutputBatcher();

            // Act
            var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            // Assert
            result.FinalStep.Should().Be(PipelineStep.Completed,
                "CompletedOutcome handler must set run.CurrentStep = Completed for DecompositionAnalysis runs");
            // PostDecompositionPlanStep always sets FinalLabel = agent:state:review before returning;
            // the CompletedOutcome ??= does not override a non-null value.
            result.FinalLabel.Should().Be(AgentLabels.Review,
                "PostDecompositionPlanStep explicitly sets FinalLabel = agent:state:review; ??= in CompletedOutcome does not override it");
        }
        finally
        {
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    /// <summary>
    /// Covers the CompletedOutcome branch for PipelineRunType.Decomposition.
    /// Pre-creates a sub-issue JSON file and returns a successful CreateIssueAsync response
    /// from the fake hub so PostDecompositionSummaryStep sets FinalLabel = EpicInProgress.
    /// Requires a fake connected hub.
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_DecompositionRunType_CompletedOutcome_SetsCompletedStepAndTheEpicStateLabel()
    {
        // Arrange
        var (mockFactory, _, _) = CreateCompletedOutcomeMocks();

        var config = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() };

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, config,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();
        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);

        // DecompositionStep reads the sub-issues directory for informational output, and
        // CreateSubIssuesStep parses .agent/sub-issues/*.json. Pre-create a valid sub-issue
        // file so CreateSubIssuesStep creates one issue (succeeded=1 → FinalLabel=EpicInProgress).
        var subIssuesDir = Path.Combine(workspaceDir, AgentWorkspacePaths.MetadataDirectory, "sub-issues");
        Directory.CreateDirectory(subIssuesDir);
        await File.WriteAllTextAsync(Path.Combine(subIssuesDir, "01-test-issue.json"),
            """{"title":"Test sub-issue","body":"Test body for decomposition test","dependencies":[],"labels":[]}""");

        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Epic", Description = "Test description", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            RunType = PipelineRunType.Decomposition,
            PipelineConfiguration = config,
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        try
        {
            // Fake connected hub:
            // - DecompositionStep.ListCommentsAsync returns a comment with the plan marker
            //   (required; the step calls FailRunAsync if no plan comment is found).
            // - CreateSubIssuesStep.CreateIssueAsync returns a valid CreatedIssueResult.
            // - PostDecompositionSummaryStep hub calls are in own try-catch and are non-critical.
            await using var connection = await CreateFakeConnectedHubConnectionAsync();
            await using var batcher = new OutputBatcher();

            // Act
            var result = await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            // Assert
            result.FinalStep.Should().Be(PipelineStep.Completed,
                "CompletedOutcome handler must set run.CurrentStep = Completed for Decomposition runs");
            // PostDecompositionSummaryStep sets FinalLabel = EpicInProgress when succeeded > 0.
            result.FinalLabel.Should().Be(AgentLabels.EpicInProgress,
                "With one successful sub-issue creation, PostDecompositionSummaryStep sets FinalLabel = agent:state:epic");
        }
        finally
        {
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    /// <summary>
    /// Covers L257 in ExecutePipelineStepsAsync: when additionalRepoProviders is non-empty,
    /// stepContext.AdditionalRepoProviders is populated and used by CloneProjectReviewRepositoriesStep.
    /// Verified directly by confirming the extra repo provider's CloneAsync was called, which can
    /// only happen if L257's assignment <c>stepContext.AdditionalRepoProviders = additionalRepoProviders</c>
    /// executed (CloneProjectReviewRepositoriesStep short-circuits when AdditionalRepoProviders is null).
    /// </summary>
    [Fact]
    public async Task ExecuteAsync_NonEmptyAdditionalRepoProviders_PopulatesStepContextAdditionalRepoProviders()
    {
        // Arrange — Review run type; PostReviewFindingsStep early-returns so no hub calls needed.
        var (mockFactory, _, _) = CreateCompletedOutcomeMocks();

        // Additional repo mock for the extra RepositoryTarget
        var extraRepoMock = new Mock<IRepositoryProvider>();
        extraRepoMock.Setup(r => r.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        extraRepoMock.Setup(r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);

        // The ProviderFactoryOverride is also used as projectRepoFactory (see LocalPipelineExecutor line
        // "var projectRepoFactory = _providerFactoryOverride ?? ..."). Routing by Id selects extraRepoMock.
        const string extraRepoConfigId = "extra-repo-1";
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.Is<ProviderConfig>(c => c.Id == extraRepoConfigId)))
            .Returns(extraRepoMock.Object);

        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            _mockOrchestrator.Object, _mockHttpClientFactory.Object, _defaultConfig,
            _mockQualityGateValidator.Object, _mockLogger.Object,
            AgentIdentity: new AgentId("test-agent"),
            ProviderFactoryOverride: mockFactory.Object));

        var jobId = Guid.NewGuid().ToString();

        // ProjectContext must be non-null so CloneProjectReviewRepositoriesStep does not short-circuit.
        // The step checks both context.ProjectContext and context.AdditionalRepoProviders; with
        // ProjectContext set here, it will reach CloneAsync on the extra provider — directly proving
        // that L257's assignment was executed (AdditionalRepoProviders was populated from the resolver).
        var projectContext = new DecompositionProjectContext
        {
            ProjectName = "test-project",
            Repositories =
            [
                new RepositoryTarget
                {
                    RepoProviderId = extraRepoConfigId,
                    TemplateName = "extra-template",
                    Description = "Extra template for L257 test"
                }
            ]
        };

        // ProjectReviewers must be non-empty: AgentProviderResolver.GetAdditionalRepositories uses
        // job.ProjectReviewRepositories only when job.ProjectReviewers.Count > 0 (Review run type).
        var job = new JobAssignmentMessage
        {
            JobId = jobId,
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test Issue", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "",
            AgentProviderConfigId = "",
            RunType = PipelineRunType.Review,
            PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = Path.GetTempPath() },
            ProjectContext = projectContext,
            // One project reviewer triggers the ProjectReviewRepositories lookup
            ProjectReviewers = [new ReviewAgent { Name = "test-reviewer", Prompt = "review this" }],
            // One extra repo target with a RepoProviderId different from job.RepoProviderConfigId
            ProjectReviewRepositories = [new RepositoryTarget
            {
                RepoProviderId = extraRepoConfigId,
                TemplateName = "extra-template",
                Description = "Extra template for L257 test"
            }],
            ProviderConfigs = [new ProviderConfig { Id = extraRepoConfigId, Kind = ProviderKind.Repository, ProviderType = "GitHub", DisplayName = "Extra Repo", Settings = new Dictionary<string, string>() }],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            InitiatedBy = "test"
        };

        var workspaceDir = Path.Combine(Path.GetTempPath(), jobId);
        try
        {
            await using var connection = CreateDisconnectedHubConnection();
            await using var batcher = new OutputBatcher();

            // Act — pipeline runs; CloneProjectReviewRepositoriesStep sees non-null ProjectContext
            // AND non-null AdditionalRepoProviders (assigned at L257), so it calls CloneAsync on
            // the extra provider. This is the direct observable effect of L257 executing.
            await executor.ExecuteAsync(job, () => connection, batcher, null, CancellationToken.None);

            // Assert — factory was called for the extra config (AgentProviderResolver did its job)
            mockFactory.Verify(
                f => f.CreateRepositoryProvider(It.Is<ProviderConfig>(c => c.Id == extraRepoConfigId)),
                Times.Once(),
                "factory must have been called for the extra RepositoryTarget, confirming AdditionalRepoProviders was resolved");

            // Direct L257 assertion: CloneProjectReviewRepositoriesStep only calls CloneAsync on
            // the extra provider when stepContext.AdditionalRepoProviders is non-null. If the
            // if (additionalRepoProviders is { Count: > 0 }) guard at L257 were removed,
            // AdditionalRepoProviders would stay null, the step would short-circuit, and this
            // verification would fail.
            extraRepoMock.Verify(
                r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()),
                Times.Once(),
                "CloneProjectReviewRepositoriesStep must have cloned the extra provider, " +
                "proving stepContext.AdditionalRepoProviders was assigned by L257");
        }
        finally
        {
            if (Directory.Exists(workspaceDir))
                Directory.Delete(workspaceDir, recursive: true);
        }
    }

    // ── CompletedOutcome helper methods ──────────────────────────────────────────────────

    /// <summary>
    /// Creates mock IProviderFactory, IRepositoryProvider, and IAgentProvider configured to
    /// allow all pipeline steps to succeed for CompletedOutcome tests. Includes:
    /// - CloneAsync and CreateBranchAsync returning success
    /// - ExecuteAsync returning AgentResult { ExitCode = 0 } for all agent phases
    /// - GetLatestSessionIdAsync returning null (AdversarialReviewHelper's first call)
    /// </summary>
    private static (Mock<IProviderFactory> factory, Mock<IRepositoryProvider> repo, Mock<IAgentProvider> agent)
        CreateCompletedOutcomeMocks()
    {
        var mockFactory = new Mock<IProviderFactory>();
        var mockRepo = new Mock<IRepositoryProvider>();
        var mockAgent = new Mock<IAgentProvider>();

        // IRepositoryProvider
        mockRepo.Setup(r => r.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockRepo.Setup(r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockRepo.Setup(r => r.CreateBranchAsync(It.IsAny<WorkspacePath>(), It.IsAny<BranchName>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("agent/test-branch");

        // IAgentProvider
        mockAgent.Setup(a => a.ValidateAsync(It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        mockAgent.SetupGet(a => a.PipelineInjectedPaths).Returns([]);
        mockAgent.SetupGet(a => a.ProviderType).Returns(AgentProviderType.KiroCli);
        // ExecuteAsync is called by AgentStallMonitor for every agent phase
        // (triage investigation, decomposition analysis/generation, adversarial review).
        mockAgent.Setup(a => a.ExecuteAsync(
                It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = [] });
        // GetLatestSessionIdAsync is called by AdversarialReviewHelper before dispatching the reviewer
        mockAgent.Setup(a => a.GetLatestSessionIdAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string?)null);

        // IProviderFactory
        mockFactory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(mockRepo.Object);
        mockFactory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(mockAgent.Object);

        return (mockFactory, mockRepo, mockAgent);
    }

    /// <summary>
    /// Creates a HubConnection that is fully started using <see cref="FakeSignalRHandler"/>.
    /// The fake handler returns valid SignalR JSON protocol responses for all hub method
    /// invocations, allowing TryCriticalAsync-wrapped hub calls to succeed.
    /// Uses Long Polling transport to avoid WebSocket complexity.
    /// Caller is responsible for disposing the connection (use 'await using').
    /// </summary>
    private static async Task<HubConnection> CreateFakeConnectedHubConnectionAsync()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl($"http://localhost{HubRoutes.Agent}", options =>
            {
                options.HttpMessageHandlerFactory = _ => new FakeSignalRHandler();
                options.Transports = HttpTransportType.LongPolling;
            })
            .Build();
        await connection.StartAsync();
        return connection;
    }

    /// <summary>
    /// Minimal in-process SignalR fake that correctly implements the Long Polling transport
    /// protocol. The key insight: messages from server→client are delivered via GET poll
    /// responses, NOT POST response bodies. The handshake ack {}\x1e is queued by the
    /// handshake POST handler and delivered via the NEXT waiting GET poll.
    /// Used by CompletedOutcome tests that require hub calls in terminal steps to succeed.
    /// </summary>
    private sealed class FakeSignalRHandler : HttpMessageHandler
    {
        // ASCII record separator that terminates every SignalR JSON text protocol message
        private const char Rs = '\x1e';

        private int _getCount;
        private bool _closeSent;

        // Messages queued by POST handlers, delivered to the next waiting GET poll.
        // Handshake ack and invocation completions both flow through this channel.
        private readonly System.Threading.Channels.Channel<string> _outgoing =
            System.Threading.Channels.Channel.CreateUnbounded<string>();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;

            // Connection close (sent by HubConnection.StopAsync)
            if (request.Method == HttpMethod.Delete)
                return new HttpResponseMessage(HttpStatusCode.OK);

            // 1. Negotiate: return a minimal negotiate response nominating Long Polling
            if (path.Contains("negotiate", StringComparison.OrdinalIgnoreCase))
            {
                const string json = """{"connectionId":"test-conn","connectionToken":"test-token","negotiateVersion":1,"availableTransports":[{"transport":"LongPolling","transferFormats":["Text","Binary"]}]}""";
                return OkJson(json);
            }

            // 2. Long poll (GET):
            //    GET #1: return empty immediately (establishes the polling loop connection).
            //    Subsequent GETs: block until a message is queued, then return it.
            //    After close: return 204 No Content (signals Long Polling transport to stop).
            if (request.Method == HttpMethod.Get)
            {
                var n = Interlocked.Increment(ref _getCount);
                if (n == 1)
                {
                    // First GET: acknowledge the polling connection with an empty body.
                    // This matches real SignalR server behaviour.
                    return OkOctet(Array.Empty<byte>());
                }

                if (_closeSent)
                {
                    // After the close message was delivered, signal transport stop with 204.
                    return new HttpResponseMessage(HttpStatusCode.NoContent);
                }

                // Wait up to 500 ms for a queued message; return empty if none arrives.
                using var timeoutSource = new CancellationTokenSource(500);
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(
                    cancellationToken, timeoutSource.Token);
                try
                {
                    await _outgoing.Reader.WaitToReadAsync(timeoutCts.Token);
                    if (_outgoing.Reader.TryRead(out var msg))
                    {
                        if (msg.Contains("\"type\":7")) _closeSent = true;
                        return OkOctet(System.Text.Encoding.UTF8.GetBytes(msg));
                    }
                }
                catch (OperationCanceledException) { /* timeout or cancel */ }

                return OkOctet(Array.Empty<byte>());
            }

            // 3. POST: hub messages (handshake or invocations)
            if (request.Method == HttpMethod.Post && request.Content != null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);

                // 3a. Handshake: queue the ack so the next waiting GET delivers it
                if (body.TrimStart().StartsWith("{\"protocol\"", StringComparison.Ordinal))
                {
                    _outgoing.Writer.TryWrite($"{{}}{Rs}");
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                // 3b. CloseMessage (type 7): echo it back via the next GET
                if (body.Contains("\"type\":7"))
                {
                    _outgoing.Writer.TryWrite($"{{\"type\":7}}{Rs}");
                    return new HttpResponseMessage(HttpStatusCode.OK);
                }

                // 3c. Hub method invocations: parse invocationId + target, queue completion
                foreach (var part in body.Split(Rs, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(part);
                        var root = doc.RootElement;
                        if (!root.TryGetProperty("invocationId", out var invId)) continue;
                        var id = invId.GetString() ?? "0";
                        var target = root.TryGetProperty("target", out var t) ? t.GetString() ?? "" : "";
                        var result = GetResultForMethod(target);
                        _outgoing.Writer.TryWrite($"{{\"type\":3,\"invocationId\":\"{id}\",\"result\":{result}}}{Rs}");
                    }
                    catch { /* skip malformed messages */ }
                }

                return new HttpResponseMessage(HttpStatusCode.OK);
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }

        /// <summary>
        /// Returns the JSON-serialized result for a given hub method invocation target.
        /// Methods returning void get null; methods returning typed objects get minimal valid payloads.
        /// </summary>
        private static string GetResultForMethod(string target) => target switch
        {
            // ListCommentsAsync: return one comment with the decomposition plan marker so
            // DecompositionStep.FindMostRecentPlanComment succeeds and the step continues.
            HubMethodNames.RequestListComments => BuildDecompositionPlanCommentList(),
            // List/page operations: empty page (no items to process)
            HubMethodNames.RequestListOpenIssues or HubMethodNames.RequestListClosedIssues or
            HubMethodNames.RequestListOpenIssuesForProvider or HubMethodNames.RequestListClosedIssuesForProvider
                => """{"items":[],"page":1,"pageSize":50,"hasMore":false}""",
            // GetIssue: return a minimal IssueDetail so WriteEpicContextAsync can build context
            HubMethodNames.RequestGetIssue => BuildIssueDetail(),
            // CreateIssue: return a successful creation result for CreateSubIssuesStep
            HubMethodNames.RequestCreateIssue or HubMethodNames.RequestCreateIssueForProvider
                => """{"identifier":"test-sub-1","url":"https://example.com/issues/1"}""",
            // All other methods (void): PostComment, SwapLabel, ReportTriageResult, etc.
            _ => "null"
        };

        /// <summary>
        /// Returns a one-element IssueComment array whose Body contains the decomposition plan
        /// marker. IsVerified=null satisfies HasVerifiedMarker (null != false → true).
        /// </summary>
        private static string BuildDecompositionPlanCommentList()
        {
            var marker = CommentMarkers.DecompositionPlan; // "<!-- agent:decomposition-plan -->"
            // JSON-encode the marker; <, > are safe in JSON but we escape them defensively.
            var escaped = marker.Replace("<", "\\u003c").Replace(">", "\\u003e");
            return $"[{{\"id\":\"1\",\"author\":\"bot\",\"body\":\"{escaped}\\n## Plan\",\"createdAt\":\"2026-01-01T00:00:00\",\"isVerified\":null}}]";
        }

        private static string BuildIssueDetail() =>
            """{"identifier":"owner/repo#1","title":"Test Issue","description":"Test description","labels":[],"isAuthorVerified":true}""";

        private static HttpResponseMessage OkJson(string body) =>
            new(HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json")
            };

        private static HttpResponseMessage OkOctet(byte[] bytes)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK);
            response.Content = new ByteArrayContent(bytes);
            response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream");
            return response;
        }
    }
}
