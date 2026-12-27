using AwesomeAssertions;
using CodingAgent.Agent.ClaudeCode;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Agent.UnitTests.OpenCode;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using KiroCliLib.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.Hosting;
using Moq;
using Serilog;

namespace CodingAgent.Agent.UnitTests;

/// <summary>An MCP server with a credential in a header, one with a credential in its environment, and an error text that repeats both.</summary>
internal static class McpCredentials
{
    public const string ErrorText = "rejected header-canary-1 and env-canary-2";
    public const string MaskedErrorText = "rejected *** and ***";

    public static readonly IReadOnlyList<McpServerConfig> Servers =
    [
        new()
        {
            Name = "sonarqube", Type = "http", Url = "https://mcp.example.test",
            Headers = new Dictionary<string, string> { ["Authorization"] = "Bearer header-canary-1" }
        },
        new() { Name = "local", Command = "tool", Env = new Dictionary<string, string> { ["API_KEY"] = "env-canary-2" } }
    ];

    public static IReadOnlyDictionary<string, string> Secrets => TriageSecretMasking.McpSecrets(Servers);
}

/// <summary>
/// The credentials of a job's MCP servers reach the masking of the logged MCP errors (through the agent provider) and
/// of the output lines, for pipeline runs, consolidation runs and chats. The masking itself is tested with each provider.
/// </summary>
[Collection("EnvironmentVariables")]
public sealed class McpCredentialMaskingTests : IDisposable
{
    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"mcp-masking-{Guid.NewGuid():N}");
    private readonly string? _openCodePassword = Environment.GetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword);
    private readonly CaptureSink _sink = new();
    private readonly ILogger _logger;

    public McpCredentialMaskingTests()
    {
        Directory.CreateDirectory(_tempDir);
        Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, "test-password-32-chars-long-enough");
        _logger = new LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(_sink).CreateLogger();
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(AgentDefaults.EnvOpenCodeServerPassword, _openCodePassword);
        foreach (var dir in new[] { _tempDir, AgentDefaults.ChatWorkspacesRoot })
        {
            try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* best effort */ }
        }
    }

    [Fact]
    public async Task PipelineJob_BothProvidersGetTheMcpCredentials()
    {
        var executor = new LocalPipelineExecutor(new LocalPipelineExecutorDependencies(
            Mock.Of<IKiroCliOrchestrator>(), new MockOpenCodeClientFactory(new MockOpenCodeHandler()), new PipelineConfiguration(),
            Mock.Of<IQualityGateValidator>(), _logger, AgentIdentity: new AgentId("test-agent")));
        await using var connection = CreateDisconnectedHubConnection();
        using var proxy = new OrchestratorProxy(() => connection, "job-1");

        var factory = executor.CreateProviderFactory(CreatePipelineJob(), new PipelineConfiguration(), proxy);

        await using var claude = factory.CreateAgentProvider(Config(ProviderKind.Agent, ProviderTypes.ClaudeCode));
        await using var openCode = factory.CreateAgentProvider(Config(ProviderKind.Agent, AgentDefaults.OpenCodeHttpClientName));
        claude.Should().BeOfType<ClaudeCodeAgentProvider>().Which.McpSecrets.Should().BeEquivalentTo(McpCredentials.Secrets);
        openCode.Should().BeOfType<OpenCodeAgentProvider>().Which.McpSecrets.Should().BeEquivalentTo(McpCredentials.Secrets);
    }

    [Fact]
    public async Task ConsolidationJob_ProviderGetsTheMcpCredentials()
    {
        var handler = new MockOpenCodeHandler();
        OpenCodeTestHelpers.EnqueueHealthy(handler);
        var resolver = new ConsolidationProviderResolver(
            Mock.Of<IKiroCliOrchestrator>(), new MockOpenCodeClientFactory(handler), _logger);

        // The harness providers need only the agent; every consolidation type creates its providers the same way.
        var result = await resolver.ResolveHarnessProvidersAsync(
            CreateConsolidationJob(Config(ProviderKind.Agent, AgentDefaults.OpenCodeHttpClientName)), CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        await using var providers = result.Providers!;
        providers.AgentProvider.Should().BeOfType<OpenCodeAgentProvider>()
            .Which.McpSecrets.Should().BeEquivalentTo(McpCredentials.Secrets);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConsolidationRun_McpCredentialsInAnOutputLine_AreMasked(bool withOutputBatcher)
    {
        var agent = new Mock<IAgentProvider>();
        agent.SetupGet(a => a.McpConfigPath).Returns(Path.Combine(_tempDir, "mcp.json"));
        agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns((AgentRequest _, CancellationToken _, Action<string>? onLine) =>
            {
                onLine!("✖ sonarqube_get_issues: " + McpCredentials.ErrorText);
                return Task.FromResult(new AgentResult { ExitCode = 1, OutputLines = [] });
            });
        var noIssues = new PagedResult<IssueSummary> { Items = [], Page = 1, PageSize = 50, HasMore = false };
        var issues = new Mock<IIssueProvider>();
        issues.Setup(i => i.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(noIssues);
        issues.Setup(i => i.ListClosedIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(noIssues);
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(agent.Object);
        factory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(Mock.Of<IRepositoryProvider>());
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(issues.Object);
        var executor = new LocalConsolidationExecutor(
            Mock.Of<IKiroCliOrchestrator>(), Mock.Of<IHttpClientFactory>(), _logger, providerFactoryOverride: factory.Object);
        await using var connection = CreateDisconnectedHubConnection();
        await using var batcher = new OutputBatcher();

        var result = await executor.ExecuteAsync(
            CreateConsolidationJob(
                Config(ProviderKind.Repository, ProviderTypes.GitHub), Config(ProviderKind.Agent, ProviderTypes.KiroCli),
                Config(ProviderKind.Issue, ProviderTypes.GitHub)),
            () => connection, withOutputBatcher ? batcher : null, null, CancellationToken.None);

        result.ErrorMessage.Should().Be("Agent exited with code 1", "the run must have reached its first agent call");
        LoggedLine("sonarqube_get_issues").Should().Be("✖ sonarqube_get_issues: " + McpCredentials.MaskedErrorText);
    }

    [Fact]
    public async Task OpenCodeChat_McpCredentialsInTheErrorOfAFailedCall_AreMasked()
    {
        var server = new FakeOpenCodeServer { McpServers = [("sonarqube", "connected")] };
        server.EnqueueRun(new FakeRun
        {
            Events = s => FakeEvents.Tool(s, "c1", "sonarqube_get_issues", new { }, error: McpCredentials.ErrorText)
        });
        var lifetime = Mock.Of<IHostApplicationLifetime>();
        var executor = new ChatJobExecutor(new ChatJobExecutorDependencies(
            new AgentConnectionLifecycle(
                TestAgentWorkerServiceFactory.CreateTestHubManager(_logger),
                TestAgentWorkerServiceFactory.CreateTestHubManagerFactory(_logger),
                new AgentId("test-chat"), lifetime, _logger),
            new ChatSlotManager(), Mock.Of<IKiroCliOrchestrator>(), server, lifetime,
            SignalAgentReady: () => Task.CompletedTask, IsOpenCodeProvider: true, IsChatMode: true, Logger: _logger)
        {
            OpenCodeSteeringDirectory = Path.Combine(_tempDir, "opencode")
        });
        await using var batcher = new OutputBatcher();

        await executor.ExecuteChatWithOutputAsync(new ChatPromptMessage
        {
            SessionId = "session",
            Prompt = "hi",
            ChatWindowId = $"mcp-masking-{Guid.NewGuid():N}",
            McpServers = McpCredentials.Servers,
            McpConfigPath = Path.Combine(_tempDir, "opencode.json")
        }, batcher, CancellationToken.None);

        _sink.Events.Single(e => e.MessageTemplate.Text.Contains("MCP call failed"))
            .Properties["McpError"].ToString().Trim('"').Should().Be(McpCredentials.MaskedErrorText);
    }

    private string LoggedLine(string containing) =>
        _sink.Events.Where(e => e.Properties.ContainsKey("Line"))
            .Select(e => e.Properties["Line"].ToString().Trim('"'))
            .First(line => line.Contains(containing));

    private static JobAssignmentMessage CreatePipelineJob() => new()
    {
        JobId = "job-1",
        IssueIdentifier = "test/repo#1",
        RepoProviderConfigId = "repo",
        AgentProviderConfigId = "agent",
        InitiatedBy = "test",
        IssueDetail = new IssueDetail { IsAuthorVerified = true, Identifier = "test/repo#1", Title = "Test", Description = "", Labels = [] },
        ParsedIssue = new ParsedIssue { RequirementsSection = "", AcceptanceCriteria = [] },
        PipelineConfiguration = new PipelineConfiguration(),
        ProviderConfigs = [],
        ReviewerConfigs = [],
        QualityGateConfigs = [],
        IssueComments = [],
        McpServers = McpCredentials.Servers
    };

    private ConsolidationJobMessage CreateConsolidationJob(params ProviderConfig[] configs) => new()
    {
        JobId = Guid.NewGuid().ToString(),
        Type = ConsolidationRunType.RefactoringDetection,
        ProviderConfigs = configs,
        PipelineConfiguration = new PipelineConfiguration { WorkspaceBaseDirectory = _tempDir, TransientRetryDelay = TimeSpan.Zero },
        McpServers = McpCredentials.Servers
    };

    private static ProviderConfig Config(ProviderKind kind, string providerType) => new()
    {
        Id = $"{kind}-1",
        Kind = kind,
        ProviderType = providerType,
        DisplayName = $"Test {kind}",
        RepositoryRole = RepositoryRole.Work,
        Settings = new Dictionary<string, string>()
    };

    private static HubConnection CreateDisconnectedHubConnection() =>
        new HubConnectionBuilder().WithUrl($"http://localhost{HubRoutes.Agent}").Build();
}
