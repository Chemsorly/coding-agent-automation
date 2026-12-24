using CodingAgent.Agent;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.Hosting;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Shared factory for creating <see cref="AgentWorkerService"/> instances in tests.
/// Encapsulates the construction of <see cref="AgentConnectionLifecycle"/>,
/// <see cref="ChatSlotManager"/>, <see cref="ChatJobExecutor"/>, and the coordinator service.
/// </summary>
internal static class TestAgentWorkerServiceFactory
{
    /// <summary>
    /// Creates an <see cref="AgentWorkerService"/> with default mocks suitable for unit tests.
    /// Returns the service along with its slot manager, connection lifecycle, and chat executor for test manipulation.
    /// </summary>
    public static (AgentWorkerService Service, ChatSlotManager SlotManager, AgentConnectionLifecycle Lifecycle, ChatJobExecutor ChatHandler)
        CreateWithComponents(
            IHostApplicationLifetime? hostLifetime = null,
            KiroCliLib.Core.IKiroCliOrchestrator? orchestrator = null,
            Serilog.ILogger? logger = null,
            IHubConnectionManager? hubManager = null,
            IHubConnectionManagerFactory? hubManagerFactory = null,
            TimeSpan? chatGracePeriod = null)
    {
        var mockLogger = logger ?? new Mock<Serilog.ILogger>().Object;
        var mockOrchestrator = orchestrator ?? new Mock<KiroCliLib.Core.IKiroCliOrchestrator>().Object;
        var lifetime = hostLifetime ?? Mock.Of<IHostApplicationLifetime>();

        var hm = hubManager ?? CreateTestHubManager(mockLogger);
        var hmFactory = hubManagerFactory ?? CreateTestHubManagerFactory(mockLogger);

        var slotManager = new ChatSlotManager();
        var lifecycle = new AgentConnectionLifecycle(
            hm, hmFactory,
            new AgentId("test-agent"),
            lifetime, mockLogger);

        var chatHandler = CreateChatJobExecutor(
            lifecycle, slotManager, mockOrchestrator, lifetime, mockLogger,
            isOpenCodeProvider: (Environment.GetEnvironmentVariable(AgentDefaults.EnvAgentProviderType) ?? "")
                .Equals(AgentDefaults.OpenCodeHttpClientName, StringComparison.OrdinalIgnoreCase),
            isChatMode: string.Equals(
                Environment.GetEnvironmentVariable(AgentDefaults.EnvChatMode), "true", StringComparison.OrdinalIgnoreCase),
            chatGracePeriod: chatGracePeriod);

        var service = new AgentWorkerService(new AgentWorkerServiceDependencies(
            lifecycle, slotManager,
            chatHandler,
            mockLogger));

        return (service, slotManager, lifecycle, chatHandler);
    }

    /// <summary>
    /// Creates an <see cref="AgentWorkerService"/> with default mocks (simple usage).
    /// </summary>
    public static AgentWorkerService Create(
        IHostApplicationLifetime? hostLifetime = null,
        KiroCliLib.Core.IKiroCliOrchestrator? orchestrator = null,
        Serilog.ILogger? logger = null,
        TimeSpan? chatGracePeriod = null)
    {
        return CreateWithComponents(hostLifetime, orchestrator, logger,
            chatGracePeriod: chatGracePeriod).Service;
    }

    /// <summary>
    /// Creates a standalone <see cref="ChatJobExecutor"/> for direct unit testing.
    /// </summary>
    public static ChatJobExecutor CreateChatJobExecutor(
        AgentConnectionLifecycle connectionLifecycle,
        ChatSlotManager slotManager,
        KiroCliLib.Core.IKiroCliOrchestrator? orchestrator = null,
        IHostApplicationLifetime? hostLifetime = null,
        Serilog.ILogger? logger = null,
        Func<Task>? signalAgentReady = null,
        bool isOpenCodeProvider = false,
        bool isChatMode = false,
        TimeSpan? chatGracePeriod = null,
        string? chatSessionId = null)
    {
        var mockLogger = logger ?? new Mock<Serilog.ILogger>().Object;
        var mockOrchestrator = orchestrator ?? new Mock<KiroCliLib.Core.IKiroCliOrchestrator>().Object;
        var lifetime = hostLifetime ?? Mock.Of<IHostApplicationLifetime>();
        return new ChatJobExecutor(new ChatJobExecutorDependencies(
            connectionLifecycle,
            slotManager,
            mockOrchestrator,
            Mock.Of<IHttpClientFactory>(),
            lifetime,
            SignalAgentReady: signalAgentReady ?? (() => Task.CompletedTask),
            IsOpenCodeProvider: isOpenCodeProvider,
            IsChatMode: isChatMode,
            Logger: mockLogger)
        {
            // Defaults to the production 10s. Only "times out when the chat task hangs" tests pass a
            // small value; "waits for the chat task" tests keep the default so the handler stays in
            // its wait when they assert on it.
            ChatTaskCompletionGracePeriod = chatGracePeriod ?? TimeSpan.FromSeconds(10),
            ChatSessionId = chatSessionId
        });
    }

    public static HubConnectionManager CreateTestHubManager(Serilog.ILogger? logger = null)
    {
        var l = logger ?? new Mock<Serilog.ILogger>().Object;
        return new HubConnectionManager("http://localhost:9999", "test-agent", "test-api-key", l);
    }

    public static HubConnectionManagerFactory CreateTestHubManagerFactory(Serilog.ILogger? logger = null)
    {
        var l = logger ?? new Mock<Serilog.ILogger>().Object;
        return new HubConnectionManagerFactory("http://localhost:9999", "test-agent", "test-api-key", l);
    }
}
