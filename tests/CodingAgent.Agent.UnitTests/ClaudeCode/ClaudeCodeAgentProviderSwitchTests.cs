using System.Text.Json;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using CodingAgent.Agent.ClaudeCode;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using Moq;

namespace CodingAgent.Agent.UnitTests.ClaudeCode;

public class ClaudeCodeAgentProviderSwitchTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _workspace;
    private readonly string _mcpConfigPath;
    private readonly FakeClaudeProcessLauncher _launcher = new();
    private readonly Dictionary<string, string?> _env = new();

    public ClaudeCodeAgentProviderSwitchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"claude-switch-{Guid.NewGuid():N}");
        _workspace = Path.Combine(_tempDir, "workspace");
        Directory.CreateDirectory(_workspace);
        _mcpConfigPath = Path.Combine(_tempDir, "pipeline-mcp.json");
        _env[AgentDefaults.EnvClaudeOAuthToken] = "oauth-test";
        _env[AgentDefaults.EnvClaudeApiKey] = "test-key";
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempDir))
            Directory.Delete(_tempDir, recursive: true);
        GC.SuppressFinalize(this);
    }

    private ClaudeCodeAgentProvider CreateProvider(
        string? authMode = ClaudeCodeAuthModes.Subscription,
        string? model = "claude-opus-5-5",
        AgentEffortLevel effort = AgentEffortLevel.High,
        ClaudeExitTimings? timings = null,
        Serilog.ILogger? logger = null,
        string? lightModel = null,
        AgentEffortLevel? lightEffort = null)
    {
        var providerLogger = logger ?? new Mock<Serilog.ILogger>().Object;
        var settings = new ClaudeCodeSettings(model, "/opt/claude", effort, authMode, _mcpConfigPath, lightModel, lightEffort);
        return new ClaudeCodeAgentProvider(
            providerLogger, settings, _launcher, name => _env.GetValueOrDefault(name), timings);
    }

    private AgentRequest Request(
        string prompt = "do it",
        bool useResume = false,
        string? resumeSessionId = null,
        bool useLightTier = false,
        AgentEffortLevel? effortOverride = null) => new()
        {
            Prompt = prompt,
            WorkspacePath = _workspace,
            UseLightTier = useLightTier,
            UseResume = useResume,
            ResumeSessionId = resumeSessionId,
            EffortOverride = effortOverride,
            Timeout = TimeSpan.FromMinutes(1)
        };

    private static string Init(string sessionId) =>
        $$"""{"type":"system","subtype":"init","session_id":"{{sessionId}}","model":"claude-opus-5-5"}""";

    private static string Result(
        string sessionId,
        long input,
        long output,
        long thinking,
        decimal cost,
        int turns,
        bool isError = false,
        int? apiErrorStatus = null,
        long cacheRead = 0,
        long cacheWrite = 0,
        long? apiDurationMs = null)
    {
        var modelUsage = new JsonObject
        {
            ["inputTokens"] = input,
            ["outputTokens"] = output,
            ["thinkingTokens"] = thinking,
            ["cacheReadInputTokens"] = cacheRead,
            ["cacheCreationInputTokens"] = cacheWrite,
            ["webSearchRequests"] = 1,
            ["costUSD"] = cost
        };
        var root = new JsonObject
        {
            ["type"] = "result",
            ["subtype"] = isError ? "error_during_execution" : "success",
            ["is_error"] = isError,
            ["session_id"] = sessionId,
            ["result"] = isError ? "boom" : "ok",
            ["total_cost_usd"] = cost,
            ["num_turns"] = turns,
            ["duration_api_ms"] = apiDurationMs is { } duration ? JsonValue.Create(duration) : JsonValue.Create(turns * 1000L),
            ["api_error_status"] = apiErrorStatus is { } status ? JsonValue.Create(status) : null,
            ["modelUsage"] = new JsonObject { ["claude-opus-5-5"] = modelUsage }
        };
        return root.ToJsonString();
    }

    private static ProviderConfig FallbackConfig(
        string? model = "claude-sonnet-5-5",
        string? effort = "low",
        string? authMode = ClaudeCodeAuthModes.ApiKey,
        string? lightModel = null,
        string? lightEffort = null)
    {
        var settings = new Dictionary<string, string>();
        if (model is not null)
            settings[ProviderSettingKeys.Model] = model;
        if (effort is not null)
            settings[ProviderSettingKeys.Effort] = effort;
        if (authMode is not null)
            settings[ProviderSettingKeys.AuthMode] = authMode;
        if (lightModel is not null)
            settings[ProviderSettingKeys.LightModel] = lightModel;
        if (lightEffort is not null)
            settings[ProviderSettingKeys.LightEffort] = lightEffort;
        return new ProviderConfig
        {
            DisplayName = "fallback",
            Kind = ProviderKind.Agent,
            ProviderType = ProviderTypes.ClaudeCode,
            Settings = settings
        };
    }

    [Fact]
    public async Task SwitchTo_TheNextResumedCall_RunsTheFallbacksModelEffortAndCredential_InTheSameSession_Spec061Req4_3()
    {
        var provider = CreateProvider(
            authMode: ClaudeCodeAuthModes.Subscription, model: "claude-opus-5-5", effort: AgentEffortLevel.High);
        _launcher.Enqueue(Init("s1"), Result("s1", 10, 5, 0, 0.01m, 1));
        await provider.ExecuteAsync(Request(), CancellationToken.None);

        provider.SwitchTo(FallbackConfig());

        _launcher.Enqueue(Init("s1"), Result("s1", 20, 10, 0, 0.02m, 2));
        await provider.ExecuteAsync(Request(useResume: true), CancellationToken.None);

        var start = _launcher.Started[1];
        start.ArgumentList.Should().ContainInOrder(
            "--model", "claude-sonnet-5-5", "--effort", "low", "--resume", "s1", "--allow-account-switch");
        start.Environment["ANTHROPIC_API_KEY"].Should().Be("test-key");
        start.Environment.Should().NotContainKey("CLAUDE_CODE_OAUTH_TOKEN");
        provider.Model.Should().Be("claude-sonnet-5-5");
        provider.AuthMode.Should().Be(ClaudeCodeAuthModes.ApiKey);
        provider.Effort.Should().Be(AgentEffortLevel.Low);
    }

    [Fact]
    public async Task SwitchTo_KeepsTheSessionTotals_SoTheResumedCallReportsOnlyItsOwnShare_Spec061Req4_8()
    {
        var provider = CreateProvider();
        _launcher.Enqueue(Init("s1"), Result("s1", input: 100, output: 50, thinking: 0, cost: 0.10m, turns: 2));
        _launcher.Enqueue(Init("s1"), Result("s1", input: 160, output: 80, thinking: 0, cost: 0.25m, turns: 5));

        await provider.ExecuteAsync(Request(), CancellationToken.None);
        provider.SwitchTo(FallbackConfig());
        var second = await provider.ExecuteAsync(Request(useResume: true), CancellationToken.None);

        second.Usage!.InputTokens.Should().Be(60);
        second.Cost.Should().Be(0.15m);
        _launcher.Started[1].ArgumentList.Should().ContainInOrder("--model", "claude-sonnet-5-5");
    }

    [Fact]
    public async Task SwitchTo_KeepsTheExecutableAndTheMcpConfigPath_Spec061DD8()
    {
        await File.WriteAllTextAsync(_mcpConfigPath, """{"mcpServers":{}}""");
        var provider = CreateProvider();
        _launcher.Enqueue(Init("s1"), Result("s1", 1, 1, 0, 0.01m, 1));
        await provider.ExecuteAsync(Request(), CancellationToken.None);
        provider.SwitchTo(FallbackConfig());
        _launcher.Enqueue(Init("s2"), Result("s2", 2, 2, 0, 0.01m, 1));

        await provider.ExecuteAsync(Request(), CancellationToken.None);

        provider.McpConfigPath.Should().Be(_mcpConfigPath);
        _launcher.Started[0].FileName.Should().Be("/opt/claude");
        _launcher.Started[1].FileName.Should().Be("/opt/claude");
        _launcher.Started[1].ArgumentList.Should().ContainInOrder("--model", "claude-sonnet-5-5");
        _launcher.Started[1].ArgumentList.Should().EndWith(["--mcp-config", _mcpConfigPath]);
    }

    [Fact]
    public async Task SwitchTo_FallbackWithoutLightModel_ALightCallRunsTheFallbacksModel_Spec061Req4_2()
    {
        var provider = CreateProvider(lightModel: "claude-haiku-4-5");
        provider.SwitchTo(FallbackConfig());
        _launcher.Enqueue(Init("s1"), Result("s1", 1, 1, 0, 0.01m, 1));

        await provider.ExecuteAsync(Request(useLightTier: true), CancellationToken.None);

        _launcher.Started.Should().ContainSingle();
        _launcher.Started[0].ArgumentList.Should().ContainInOrder("--model", "claude-sonnet-5-5");
    }

    [Fact]
    public async Task SwitchTo_FallbackWithLightModel_ALightCallRunsIt_Spec061Req4_2()
    {
        var provider = CreateProvider(lightModel: "claude-haiku-4-5");
        provider.SwitchTo(FallbackConfig(lightModel: "claude-haiku-5-5", lightEffort: "medium"));
        _launcher.Enqueue(Init("s1"), Result("s1", 1, 1, 0, 0.01m, 1));

        await provider.ExecuteAsync(Request(useLightTier: true), CancellationToken.None);

        _launcher.Started[0].ArgumentList.Should().ContainInOrder("--model", "claude-haiku-5-5", "--effort", "medium");
    }

    [Fact]
    public void SwitchTo_UnknownAuthMode_IsTheSubscription_Spec061DD8()
    {
        var provider = CreateProvider(authMode: ClaudeCodeAuthModes.ApiKey);

        provider.SwitchTo(FallbackConfig(authMode: "something"));

        provider.AuthMode.Should().Be(ClaudeCodeAuthModes.Subscription);
    }

    [Fact]
    public void SwitchTo_Null_Throws()
    {
        var provider = CreateProvider();

        var act = () => provider.SwitchTo(null!);

        act.Should().Throw<ArgumentNullException>();
    }
}
