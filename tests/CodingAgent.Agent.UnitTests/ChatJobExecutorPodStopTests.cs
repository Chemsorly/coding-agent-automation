using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.Hosting;
using Moq;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Which CancelChat stops a chat pod. The orchestrator names the session ID it started the pod with; a running
/// prompt holds the chat slot under its own ID.
/// </summary>
public class ChatJobExecutorPodStopTests
{
    private const string PodSessionId = "dispatch-session-id";
    private const string PromptSessionId = "prompt-session-id";

    private readonly Mock<IHostApplicationLifetime> _lifetime = new();
    private readonly ChatSlotManager _slot = new();
    private readonly AgentConnectionLifecycle _lifecycle;
    private int _agentReadySignals;

    public ChatJobExecutorPodStopTests()
    {
        _lifetime.Setup(l => l.ApplicationStopping).Returns(CancellationToken.None);
        _lifecycle = new AgentConnectionLifecycle(
            TestAgentWorkerServiceFactory.CreateTestHubManager(),
            TestAgentWorkerServiceFactory.CreateTestHubManagerFactory(),
            new AgentId("test-agent"),
            _lifetime.Object,
            Mock.Of<Serilog.ILogger>());
    }

    private ChatJobExecutor CreateExecutor(bool isChatMode = true, string podSessionId = PodSessionId) =>
        TestAgentWorkerServiceFactory.CreateChatJobExecutor(
            _lifecycle,
            _slot,
            hostLifetime: _lifetime.Object,
            signalAgentReady: () =>
            {
                _agentReadySignals++;
                return Task.CompletedTask;
            },
            isChatMode: isChatMode,
            chatSessionId: podSessionId);

    [Fact]
    public async Task CancelChatForThePodsSessionId_WithNoPromptRunning_StopsThePod()
    {
        await CreateExecutor().HandleCancelChatAsync(PodSessionId);

        _lifetime.Verify(l => l.StopApplication(), Times.Once);
        _lifecycle._chatEndSource.Task.IsCompleted.Should().BeTrue();
        _agentReadySignals.Should().Be(0);
    }

    [Fact]
    public async Task CancelChatForThePodsSessionId_WithAPromptRunning_CancelsThePromptAndStopsThePod()
    {
        _slot.TryAcquireChatSlot(PromptSessionId, out _).Should().BeTrue();
        var promptToken = _slot.ChatCancellationToken!.Value;

        await CreateExecutor().HandleCancelChatAsync(PodSessionId);

        promptToken.IsCancellationRequested.Should().BeTrue();
        _lifetime.Verify(l => l.StopApplication(), Times.Once);
    }

    [Fact]
    public async Task CancelChatForAnUnknownSessionId_IsIgnored()
    {
        _slot.TryAcquireChatSlot(PromptSessionId, out _).Should().BeTrue();
        var promptToken = _slot.ChatCancellationToken!.Value;

        await CreateExecutor().HandleCancelChatAsync("another-session-id");

        promptToken.IsCancellationRequested.Should().BeFalse();
        _lifetime.Verify(l => l.StopApplication(), Times.Never);
    }

    [Fact]
    public async Task EmptyCancelChat_ToAPodWithoutASessionId_IsIgnored()
    {
        await CreateExecutor(podSessionId: "").HandleCancelChatAsync("");

        _lifetime.Verify(l => l.StopApplication(), Times.Never);
    }

    [Fact]
    public async Task CancelChatForTheConfiguredSessionId_OutsideChatMode_IsIgnored()
    {
        await CreateExecutor(isChatMode: false).HandleCancelChatAsync(PodSessionId);

        _agentReadySignals.Should().Be(0);
    }
}
