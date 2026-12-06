using AwesomeAssertions;
using System.Reflection;
using CodingAgent.Api.Client;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Scheduler.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.UnitTests;

/// <summary>
/// Unit tests for WorkItemCountsService — validates leader gating and error handling.
/// Uses a fast tick interval (1ms) so the service fires within the test window.
/// </summary>
[Collection("Metrics")]
public sealed class WorkItemCountsServiceTests : IDisposable
{
    private readonly Mock<ISchedulerApiClient> _mockClient;
    private readonly Mock<ILeaderGate> _mockLeaderGate;
    private readonly Mock<ILogger> _mockLogger;

    // Reflection handles to reset the agent gauge callback fields after each test.
    // WorkItemCountsService.ctor registers these via PipelineTelemetry.RegisterAgentGaugeCallbacks,
    // which uses Interlocked.CompareExchange (first-wins). Without teardown, stale callbacks
    // from this class's service instances block subsequent tests in [Collection("Metrics")].
    private static readonly FieldInfo ActiveJobsCallbackField =
        typeof(PipelineTelemetry)
            .GetField("_activeJobsCallback", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException(
            "_activeJobsCallback field not found on PipelineTelemetry — was it renamed?");

    private static readonly FieldInfo TotalConnectionsCallbackField =
        typeof(PipelineTelemetry)
            .GetField("_totalConnectionsCallback", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException(
            "_totalConnectionsCallback field not found on PipelineTelemetry — was it renamed?");

    public WorkItemCountsServiceTests()
    {
        _mockClient = new Mock<ISchedulerApiClient>();
        _mockLeaderGate = new Mock<ILeaderGate>();
        _mockLogger = new Mock<ILogger>();
        _mockLogger.Setup(l => l.ForContext<WorkItemCountsService>())
            .Returns(_mockLogger.Object);
        _mockLogger.Setup(l => l.ForContext(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<bool>()))
            .Returns(_mockLogger.Object);
    }

    /// <summary>
    /// Resets the agent gauge callback fields so the CAS guard in
    /// <see cref="PipelineTelemetry.RegisterAgentGaugeCallbacks"/> does not block subsequent
    /// tests in <c>[Collection("Metrics")]</c> from registering their own callbacks.
    /// </summary>
    public void Dispose()
    {
        ActiveJobsCallbackField.SetValue(null, null);
        TotalConnectionsCallbackField.SetValue(null, null);
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// Builds an <see cref="IServiceScopeFactory"/> backed by a minimal ServiceCollection that
    /// returns the test mock when <see cref="ISchedulerApiClient"/> is resolved inside a scope.
    /// </summary>
    /// <remarks>
    /// TODO [WARNING]: Singleton registration means a cached-scope regression would not be detected.
    /// See the same TODO in <c>LoopWatchdogServiceTests.CreateScopeFactory</c> for details.
    /// </remarks>
    private IServiceScopeFactory CreateScopeFactory()
    {
        var services = new ServiceCollection();
        services.AddSingleton(_mockClient.Object);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private WorkItemCountsService CreatePoller()
        => new WorkItemCountsService(
            CreateScopeFactory(),
            _mockLeaderGate.Object,
            _mockLogger.Object,
            interval: TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task WhenLeader_CallsGetWorkItemCountsAsync()
    {
        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        var polled = new CallSignal();
        _mockClient
            .Setup(c => c.GetWorkItemCountsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => polled.Hit())
            .ReturnsAsync(new WorkItemCountsResponseDto([], null));

        await BackgroundServiceRunner.RunUntilAsync(CreatePoller(), polled.Reached,
            "the leader must poll work item counts");

        _mockClient.Verify(c => c.GetWorkItemCountsAsync(It.IsAny<CancellationToken>()),
            Times.AtLeastOnce(), "leader must poll work item counts");
    }

    [Fact]
    public async Task WhenNotLeader_DoesNotCallApi()
    {
        var secondCheck = new CallSignal(2);
        _mockLeaderGate.SetupGet(g => g.IsLeader).Callback(() => secondCheck.Hit()).Returns(false);

        await BackgroundServiceRunner.RunUntilAsync(CreatePoller(), secondCheck.Reached,
            "the poller must keep checking leadership on every tick");

        _mockClient.Verify(c => c.GetWorkItemCountsAsync(It.IsAny<CancellationToken>()),
            Times.Never(), "non-leader must not poll");
    }

    [Fact]
    public async Task WhenApiThrows_LogsWarningAndDoesNotCrash()
    {
        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        var secondCall = new CallSignal(2);
        _mockClient
            .Setup(c => c.GetWorkItemCountsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => secondCall.Hit())
            .ThrowsAsync(new HttpRequestException("connection refused"));

        await BackgroundServiceRunner.RunUntilAsync(CreatePoller(), secondCall.Reached,
            "the poller must keep polling after an API failure");

        _mockLogger.Verify(l => l.Warning(It.IsAny<Exception>(), It.IsAny<string>()),
            Times.AtLeastOnce(), "API failure must log a warning");
        _mockLogger.Verify(l => l.Error(It.IsAny<Exception>(), It.IsAny<string>()),
            Times.Never(), "API failure must not log an error");
    }

    [Fact]
    public async Task WhenNullGate_PollsUnconditionally()
    {
        // null gate = dev / single-replica mode
        // Set up the mock before constructing the service so the background task never sees
        // an unconfigured mock on the first poll (which fires immediately in ExecuteAsync).
        var polled = new CallSignal();
        _mockClient
            .Setup(c => c.GetWorkItemCountsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => polled.Hit())
            .ReturnsAsync(new WorkItemCountsResponseDto([], null));

        var poller = new WorkItemCountsService(
            CreateScopeFactory(),
            leaderGate: null,
            _mockLogger.Object,
            interval: TimeSpan.FromMilliseconds(1));

        await BackgroundServiceRunner.RunUntilAsync(poller, polled.Reached,
            "null gate = dev mode — the poller must poll unconditionally");

        _mockClient.Verify(c => c.GetWorkItemCountsAsync(It.IsAny<CancellationToken>()),
            Times.AtLeastOnce(), "null gate must not suppress polling");
    }
}
