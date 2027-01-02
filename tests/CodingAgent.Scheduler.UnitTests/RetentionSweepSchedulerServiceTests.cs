using AwesomeAssertions;
using CodingAgent.Api.Client;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Scheduler.Services;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.UnitTests;

/// <summary>
/// Tests for <see cref="RetentionSweepSchedulerService"/>.
/// Uses a fast tick interval (1ms) and runs the service until a mock signals the call each test
/// asserts on (see <see cref="BackgroundServiceRunner"/>).
/// </summary>
[Collection("Metrics")]
public sealed class RetentionSweepSchedulerServiceTests
{
    private readonly Mock<ISchedulerApiClient> _mockClient;
    private readonly Mock<ILeaderGate> _mockLeaderGate;
    private readonly Mock<ILogger> _mockLogger;

    public RetentionSweepSchedulerServiceTests()
    {
        _mockClient = new Mock<ISchedulerApiClient>();
        _mockLeaderGate = new Mock<ILeaderGate>();
        _mockLogger = new Mock<ILogger>();
        _mockLogger.Setup(l => l.ForContext<RetentionSweepSchedulerService>())
            .Returns(_mockLogger.Object);
        _mockLogger.Setup(l => l.ForContext(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<bool>()))
            .Returns(_mockLogger.Object);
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

    private RetentionSweepSchedulerService CreateService()
        => new RetentionSweepSchedulerService(
            CreateScopeFactory(),
            _mockLeaderGate.Object,
            _mockLogger.Object,
            interval: TimeSpan.FromMilliseconds(1));

    [Fact]
    public async Task WhenLeaderAndApiReturns200_ShouldCallApiAndNotLogError()
    {
        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        // The second sweep call proves the first tick, including its logging, ran to completion.
        var secondSweep = new CallSignal(2);
        _mockClient.Setup(c => c.TriggerRetentionSweepAsync(It.IsAny<CancellationToken>()))
            .Callback(() => secondSweep.Hit())
            .ReturnsAsync(new RetentionSweepResultDto(5, 3, 2, 4));

        await BackgroundServiceRunner.RunUntilAsync(CreateService(), secondSweep.Reached,
            "the leader must trigger the retention sweep on every tick");

        _mockClient.Verify(c => c.TriggerRetentionSweepAsync(It.IsAny<CancellationToken>()),
            Times.AtLeastOnce(), "leader should trigger the retention sweep");

        _mockLogger.Verify(l => l.Error(It.IsAny<Exception>(), It.IsAny<string>()),
            Times.Never(), "successful sweep must not log Error");
        // TODO [WARNING]: This test does not assert that the log message contains the correct field values from
        // RetentionSweepResultDto. If the log format string in RetentionSweepSchedulerService were accidentally
        // left referencing a removed named property (e.g. staleConsolidation=), a FormatException or missing
        // structured-log property would go undetected here. Consider asserting on the Information log message
        // content (e.g. verify _mockLogger.Information was called with a string containing "retentionRuns=").
    }

    [Fact]
    public async Task WhenLeaderAndNetworkError_ShouldLogWarningAndNotThrow()
    {
        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        // The second sweep call proves the first failed tick, including its Warning, ran to completion.
        var secondSweep = new CallSignal(2);
        _mockClient.Setup(c => c.TriggerRetentionSweepAsync(It.IsAny<CancellationToken>()))
            .Callback(() => secondSweep.Hit())
            .ThrowsAsync(new HttpRequestException("connection refused"));

        await BackgroundServiceRunner.RunUntilAsync(CreateService(), secondSweep.Reached,
            "a network error must not stop the sweep loop");

        _mockLogger.Verify(l => l.Warning(It.IsAny<Exception>(), It.IsAny<string>()),
            Times.AtLeastOnce(), "network error should log Warning");
        _mockLogger.Verify(l => l.Error(It.IsAny<Exception>(), It.IsAny<string>()),
            Times.Never(), "network error should not log Error");
    }

    [Fact]
    public async Task WhenNotLeader_ShouldNotCallApi()
    {
        // The second leader check proves the first skipped tick ran to completion.
        var secondCheck = new CallSignal(2);
        _mockLeaderGate.SetupGet(g => g.IsLeader).Callback(() => secondCheck.Hit()).Returns(false);

        await BackgroundServiceRunner.RunUntilAsync(CreateService(), secondCheck.Reached,
            "the service must keep checking leadership on every tick");

        _mockClient.Verify(c => c.TriggerRetentionSweepAsync(It.IsAny<CancellationToken>()),
            Times.Never(), "non-leader should not trigger the sweep");
    }

    [Theory]
    [InlineData(SweepInterruption.LeaseLost)]
    [InlineData(SweepInterruption.CallTimeout)]
    public async Task WhenTickInterrupted_LogsInformationKeepsRunningAndRunsAgainAfterRegain(SweepInterruption interruption)
    {
        var gate = new ScriptedLeaderGate();
        var log = new CaptureSink();
        var interrupted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTick = new CallSignal();
        var calls = 0;
        var interruptedCallToken = CancellationToken.None;

        _mockClient.Setup(c => c.TriggerRetentionSweepAsync(It.IsAny<CancellationToken>()))
            .Returns((CancellationToken ct) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    interruptedCallToken = ct;
                    if (interruption == SweepInterruption.LeaseLost)
                    {
                        gate.LoseLease();
                        interrupted.TrySetResult();
                        return Task.FromCanceled<RetentionSweepResultDto>(ct);
                    }

                    interrupted.TrySetResult();
                    return Task.FromException<RetentionSweepResultDto>(new TaskCanceledException("The request timed out"));
                }

                secondTick.Hit();
                return Task.FromResult(new RetentionSweepResultDto(0, 0, 0, 0));
            });

        using var service = new RetentionSweepSchedulerService(
            CreateScopeFactory(), gate, log.CreateLogger(), interval: TimeSpan.FromMilliseconds(1));
        await BackgroundServiceRunner.AssertInterruptedTickKeepsRunningAndRunsAgainAsync(
            service, gate, interrupted.Task, secondTick.Reached, log, "Retention sweep interrupted",
            () => interruptedCallToken.IsCancellationRequested.Should().Be(
                interruption == SweepInterruption.LeaseLost,
                "the sweep call's token must be linked to the leader token"));
    }

    [Fact]
    public async Task WhenNullGateAndHostStops_CancelsInFlightSweepAndEndsService()
    {
        var log = new CaptureSink();
        var started = new CallSignal();

        _mockClient.Setup(c => c.TriggerRetentionSweepAsync(It.IsAny<CancellationToken>()))
            .Returns(BackgroundServiceRunner.BlockUntilCancelled(started, new RetentionSweepResultDto(0, 0, 0, 0)));

        using var service = new RetentionSweepSchedulerService(
            CreateScopeFactory(), null, log.CreateLogger(), interval: TimeSpan.FromMilliseconds(1));

        await BackgroundServiceRunner.StopHostAsync(service, started.Reached, log);

        started.Calls.Should().Be(1);
    }
}
