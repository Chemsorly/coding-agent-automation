using System.Text.Json;
using CodingAgent.Agent.OpenCode;
using CodingAgent.Pipeline.Models;
using Moq;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// Helper methods and factory methods for OpenCode provider tests.
/// Provides common setup patterns to reduce boilerplate across test classes.
/// </summary>
public static class OpenCodeTestHelpers
{
    /// <summary>
    /// Creates a provider against a fresh <see cref="FakeOpenCodeServer"/> with short test timings.
    /// </summary>
    public static FakeContext CreateFake(
        string? model = null, string? lightModel = null, string? variant = null, string? lightEffort = null)
    {
        var server = new FakeOpenCodeServer();
        var logger = new Mock<ILogger>();
        var provider = new OpenCodeAgentProvider(server, logger.Object, model, lightModel: lightModel, variant: variant, lightEffort: lightEffort)
        {
            SseDrainWindow = TimeSpan.FromMilliseconds(100),
            SettlePollInterval = TimeSpan.FromMilliseconds(40),
            McpConfigPathOverride = Path.Combine(Path.GetTempPath(), $"opencode-test-{Guid.NewGuid():N}.json"),
        };
        return new FakeContext(server, logger, provider);
    }

    /// <summary>
    /// Creates a fully wired FIFO-mock context: mock handler, factory, and provider. For the routes that do not depend
    /// on a run (validation, health); flows use <see cref="CreateFake"/>.
    /// </summary>
    public static OpenCodeTestContext CreateTestContext(
        string? model = null, string? lightModel = null, string? variant = null, string? lightEffort = null)
    {
        var handler = new MockOpenCodeHandler();
        var factory = new MockOpenCodeClientFactory(handler);
        var logger = new Mock<ILogger>();
        var provider = new OpenCodeAgentProvider(factory, logger.Object, model, lightModel: lightModel, variant: variant, lightEffort: lightEffort);
        return new OpenCodeTestContext(handler, factory, logger, provider);
    }

    /// <summary>
    /// Enqueues a successful <c>/api/info</c> response.
    /// </summary>
    public static void EnqueueHealthy(MockOpenCodeHandler handler, string version = "2.5.1")
    {
        handler.EnqueueOk(JsonSerializer.Serialize(new { version, pid = 1, urls = new[] { "http://127.0.0.1:4096" } }));
    }

    /// <summary>
    /// Creates a minimal <see cref="AgentRequest"/> for testing.
    /// </summary>
    public static AgentRequest CreateRequest(
        string prompt = "test prompt",
        string? workspacePath = null,
        bool useResume = false,
        string? resumeSessionId = null,
        TimeSpan? timeout = null,
        bool useLightTier = false,
        IReadOnlyList<string>? imagePaths = null)
    {
        return new AgentRequest
        {
            Prompt = prompt,
            WorkspacePath = workspacePath ?? Path.GetTempPath(),
            UseResume = useResume,
            ResumeSessionId = resumeSessionId,
            UseLightTier = useLightTier,
            Timeout = timeout ?? TimeSpan.FromMinutes(5),
            ImagePaths = imagePaths
        };
    }

    /// <summary>The JSON body of the first request to a path ending with <paramref name="pathSuffix"/>.</summary>
    public static JsonElement BodyOf(IEnumerable<RecordedRequest> requests, string method, string pathSuffix)
    {
        var request = requests.First(r => r.Method.Method == method && r.Path.EndsWith(pathSuffix, StringComparison.Ordinal));
        return JsonDocument.Parse(request.Body!).RootElement;
    }
}

/// <summary>A provider wired to a <see cref="FakeOpenCodeServer"/>.</summary>
public sealed record FakeContext(FakeOpenCodeServer Server, Mock<ILogger> LoggerMock, OpenCodeAgentProvider Provider);

/// <summary>
/// Bundles all test dependencies for an OpenCode provider test.
/// Provides convenient access to the handler, factory, logger mock, and provider.
/// </summary>
public sealed class OpenCodeTestContext
{
    public MockOpenCodeHandler Handler { get; }
    public MockOpenCodeClientFactory Factory { get; }
    public Mock<ILogger> LoggerMock { get; }
    public OpenCodeAgentProvider Provider { get; }

    public OpenCodeTestContext(
        MockOpenCodeHandler handler,
        MockOpenCodeClientFactory factory,
        Mock<ILogger> loggerMock,
        OpenCodeAgentProvider provider)
    {
        Handler = handler;
        Factory = factory;
        LoggerMock = loggerMock;
        Provider = provider;
    }
}
