using AwesomeAssertions;
using CodingAgent.Agent;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Services.Steps;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Unit tests for <see cref="WriteMcpConfigStep"/>.
/// Tests ExecuteAsync behavior with zero/non-zero MCP servers, graceful degradation on IOException,
/// and default mcpConfigPath resolution.
/// Requirements: 3.1, 3.2, 3.3, 3.4
/// </summary>
public class WriteMcpConfigStepTests : IDisposable
{
    private readonly string _tempDir;
    private readonly Mock<IPipelineCallbacks> _mockCallbacks = new();
    private readonly Mock<Serilog.ILogger> _mockLogger = new();

    public WriteMcpConfigStepTests()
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

    // ── ExecuteAsync with zero MCP servers ───────────────────────────────

    [Fact]
    public async Task ExecuteAsync_ZeroMcpServers_ReturnsContinueWithoutWritingFile()
    {
        // Arrange
        var job = CreateJobWithMcpServers([]);
        var step = new WriteMcpConfigStep(job);
        var context = CreateTestContext(_tempDir);

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);
        _mockCallbacks.Verify(c => c.EmitOutputLine(It.IsAny<string>()), Times.Never);

        // Verify no file was written
        var mcpConfigPath = Path.Combine(_tempDir, ".kiro", "settings", "mcp.json");
        File.Exists(mcpConfigPath).Should().BeFalse();
    }

    // ── ExecuteAsync with MCP servers ────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_WithMcpServers_ReturnsContinueAndEmitsOutputLine()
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
        var job = CreateJobWithMcpServers(servers);
        var step = new WriteMcpConfigStep(job);
        var context = CreateTestContext(_tempDir);

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("1 server(s)"))),
            Times.Once);

        // Verify file was written
        var mcpConfigPath = Path.Combine(_tempDir, ".kiro", "settings", "mcp.json");
        File.Exists(mcpConfigPath).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_WithMultipleMcpServers_EmitsCorrectServerCount()
    {
        // Arrange
        var servers = new List<McpServerConfig>
        {
            new() { Name = "server-1", Type = "stdio", Command = "node" },
            new() { Name = "server-2", Type = "http", Url = "https://example.com/mcp" },
            new() { Name = "server-3", Type = "stdio", Command = "python" }
        };
        var job = CreateJobWithMcpServers(servers);
        var step = new WriteMcpConfigStep(job);
        var context = CreateTestContext(_tempDir);

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert
        result.Should().Be(StepResult.Continue);
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("3 server(s)"))),
            Times.Once);
    }

    // ── Graceful degradation on IOException ──────────────────────────────

    [Fact]
    public async Task ExecuteAsync_IoExceptionDuringWrite_ReturnsContinue()
    {
        // Arrange — use a workspace path that will cause an IOException
        // Create a file where the directory should be, causing IOException when trying to create subdirectory
        var blockingFilePath = Path.Combine(_tempDir, ".kiro");
        File.WriteAllText(blockingFilePath, "blocking file");

        var servers = new List<McpServerConfig>
        {
            new() { Name = "test-server", Type = "stdio", Command = "node" }
        };
        var job = CreateJobWithMcpServers(servers);
        var step = new WriteMcpConfigStep(job, _mockLogger.Object);
        var context = CreateTestContext(_tempDir);

        // Act
        var result = await step.ExecuteAsync(context, CancellationToken.None);

        // Assert — graceful degradation: returns Continue despite IOException
        result.Should().Be(StepResult.Continue);
        _mockLogger.Verify(
            l => l.Warning(It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<string>()),
            Times.Once);
    }

    // ── Default mcpConfigPath ────────────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_NoExplicitMcpConfigPath_UsesDefaultPath()
    {
        // Arrange — path comes from the agent provider's McpConfigPath property (absolute)
        var servers = new List<McpServerConfig>
        {
            new() { Name = "test-server", Type = "stdio", Command = "node" }
        };
        var job = CreateJobWithMcpServers(servers);
        var step = new WriteMcpConfigStep(job);
        var context = CreateTestContext(_tempDir);

        // Act
        await step.ExecuteAsync(context, CancellationToken.None);

        // Assert — absolute path from IAgentProvider.McpConfigPath is used
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("mcp.json"))),
            Times.Once);

        var expectedPath = Path.Combine(_tempDir, ".kiro", "settings", "mcp.json");
        File.Exists(expectedPath).Should().BeTrue();
    }

    [Fact]
    public async Task ExecuteAsync_ExplicitMcpConfigPath_UsesConfiguredPath()
    {
        // Arrange — agent provider returns a custom absolute path
        var servers = new List<McpServerConfig>
        {
            new() { Name = "test-server", Type = "stdio", Command = "node" }
        };
        var job = CreateJobWithMcpServers(servers);
        var step = new WriteMcpConfigStep(job);

        // Create context with a custom absolute McpConfigPath on the agent provider
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "issue-config-1",
            RepoProviderConfigId = "repo-config-1",
            WorkspacePath = _tempDir,
            StartedAt = DateTime.UtcNow
        };

        var customPath = Path.Combine(_tempDir, "custom", "path", "mcp-config.json");
        var mockAgentProvider = new Mock<IAgentProvider>();
        mockAgentProvider.Setup(p => p.McpConfigPath).Returns(customPath);

        var context = new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration(),
            RepoProvider = new Mock<IRepositoryProvider>().Object,
            AgentProvider = mockAgentProvider.Object,
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = new Mock<IConfigurationStore>().Object,
            Callbacks = _mockCallbacks.Object,
            IssueOps = new Mock<IAgentIssueOperations>().Object,
            AgentExecution = new Mock<IAgentPhaseExecutor>().Object,
            QualityGates = new Mock<IQualityGateExecutor>().Object,
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_mockLogger.Object),
            Logger = _mockLogger.Object
        };

        // Act
        await step.ExecuteAsync(context, CancellationToken.None);

        // Assert — custom absolute path is used
        _mockCallbacks.Verify(
            c => c.EmitOutputLine(It.Is<string>(s => s.Contains("mcp-config.json"))),
            Times.Once);

        File.Exists(customPath).Should().BeTrue();
    }

    // ── Helpers ──────────────────────────────────────────────────────────

    private PipelineStepContext CreateTestContext(string workspacePath)
    {
        var run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "owner/repo#1",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "issue-config-1",
            RepoProviderConfigId = "repo-config-1",
            WorkspacePath = workspacePath,
            StartedAt = DateTime.UtcNow
        };

        var mockAgentProvider = new Mock<IAgentProvider>();
        mockAgentProvider.Setup(p => p.McpConfigPath).Returns(Path.Combine(_tempDir, ".kiro", "settings", "mcp.json"));

        return new PipelineStepContext
        {
            Run = run,
            Config = new PipelineConfiguration(),
            RepoProvider = new Mock<IRepositoryProvider>().Object,
            AgentProvider = mockAgentProvider.Object,
            BrainProvider = null,
            PipelineProvider = null,
            Cts = null,
            ConfigStore = new Mock<IConfigurationStore>().Object,
            Callbacks = _mockCallbacks.Object,
            IssueOps = new Mock<IAgentIssueOperations>().Object,
            AgentExecution = new Mock<IAgentPhaseExecutor>().Object,
            QualityGates = new Mock<IQualityGateExecutor>().Object,
            BrainSync = null,
            PrOrchestrator = new PullRequestOrchestrator(_mockLogger.Object),
            Logger = _mockLogger.Object
        };
    }

    private static JobAssignmentMessage CreateJobWithMcpServers(
        IReadOnlyList<McpServerConfig> mcpServers,
        string agentProviderConfigId = "agent-1")
    {
        return new JobAssignmentMessage
        {
            JobId = "test-job",
            IssueIdentifier = "owner/repo#1",
            IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "owner/repo#1", Title = "Test", Description = "", Labels = [] },
            ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
            RepoProviderConfigId = "repo-1",
            AgentProviderConfigId = agentProviderConfigId,
            PipelineConfiguration = new PipelineConfiguration(),
            ProviderConfigs = [],
            ReviewerConfigs = [],
            QualityGateConfigs = [],
            IssueComments = [],
            McpServers = mcpServers,
            InitiatedBy = "test-user"
        };
    }

    // ── McpServers populated on run ───────────────────────────────────────

    [Fact]
    public async Task ExecuteAsync_WithDisabledServers_McpServersContainsOnlyEnabledNames()
    {
        // Arrange — three servers, one disabled
        var servers = new List<McpServerConfig>
        {
            new() { Name = "sonarqube", Type = "stdio", Command = "node", Disabled = false },
            new() { Name = "disabled-server", Type = "stdio", Command = "node", Disabled = true },
            new() { Name = "github", Type = "http", Url = "https://github.local/mcp" }
        };
        var job = CreateJobWithMcpServers(servers);
        var step = new WriteMcpConfigStep(job);
        var context = CreateTestContext(_tempDir);

        // Act
        await step.ExecuteAsync(context, CancellationToken.None);

        // Assert — only enabled server names are stored on the run
        context.Run.McpServers.Should().NotBeNull();
        context.Run.McpServers.Should().BeEquivalentTo(new[] { "sonarqube", "github" },
            "disabled servers must be excluded from McpServers");
        context.Run.McpServers.Should().NotContain("disabled-server");
    }

    [Fact]
    public async Task ExecuteAsync_AllServersDisabled_McpServersIsEmpty()
    {
        // When all servers are disabled the count > 0 check is still reached (job has servers),
        // but the filter produces an empty list. This documents the behaviour explicitly:
        // run.McpServers is [] (empty list), not null — callers that distinguish null from empty
        // should treat both as "no usable servers", as the summary field comment specifies.
        var servers = new List<McpServerConfig>
        {
            new() { Name = "server-a", Type = "stdio", Command = "node", Disabled = true },
            new() { Name = "server-b", Type = "stdio", Command = "node", Disabled = true }
        };
        var job = CreateJobWithMcpServers(servers);
        var step = new WriteMcpConfigStep(job);
        var context = CreateTestContext(_tempDir);

        // Act
        await step.ExecuteAsync(context, CancellationToken.None);

        // Assert — assignment runs (count = 2, not 0), but filter yields empty list
        context.Run.McpServers.Should().NotBeNull(
            "the assignment runs even when all servers are disabled (count > 0 bypasses early return)");
        context.Run.McpServers.Should().BeEmpty(
            "all servers are disabled so the filtered list is empty");
    }
}