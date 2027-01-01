using AwesomeAssertions;
using CodingAgent.Scheduler.Services;
using Serilog.Events;
using Xunit;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.UnitTests;

/// <summary>
/// Unit tests for the loop of <see cref="PeriodicSweepService"/>. What the two sweep services show of it is tested
/// with them.
/// </summary>
[Collection("Metrics")]
public sealed class PeriodicSweepServiceTests
{
    private static readonly TimeSpan ConstructorInterval = TimeSpan.FromMinutes(7);

    private readonly CaptureSink _log = new();
    private readonly RecordingTimeProvider _time = new();

    /// <summary>A sweep service whose sweep and interval read are given by the test.</summary>
    private sealed class TestSweepService(
        ILogger logger,
        TimeProvider? time = null,
        string sweepName = "Test sweep",
        Func<Task>? sweep = null,
        Func<Task<TimeSpan>>? interval = null)
        : PeriodicSweepService(sweepName, logger, TimeSpan.FromSeconds(1), ConstructorInterval, time)
    {
        protected override Task SweepAsync(CancellationToken ct) => sweep?.Invoke() ?? Task.CompletedTask;

        protected override Task<TimeSpan> LoadSweepIntervalAsync(CancellationToken ct) =>
            interval?.Invoke() ?? base.LoadSweepIntervalAsync(ct);
    }

    [Fact]
    public void Constructor_WithoutSweepNameOrLogger_Throws()
    {
        var withoutName = () => new TestSweepService(_log.CreateLogger(), sweepName: null!);
        var withoutLogger = () => new TestSweepService(null!);

        withoutName.Should().Throw<ArgumentNullException>().WithParameterName("sweepName");
        withoutLogger.Should().Throw<ArgumentNullException>().WithParameterName("logger");
    }

    [Theory]
    [InlineData(1)]   // the initial sweep
    [InlineData(2)]   // a sweep started by the timer
    public async Task SweepThrows_LogsAWarningAndSweepsAgain(int failingSweep)
    {
        var warning = await RunOneFailingSweepAsync(failingSweep, new InvalidOperationException("boom"));

        warning.Level.Should().Be(LogEventLevel.Warning);
        warning.MessageTemplate.Text.Should().Contain("sweep failed");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task SweepCancelledWhileHostRuns_IsLoggedAsInterrupted(int cancelledSweep)
    {
        var interrupted = await RunOneFailingSweepAsync(cancelledSweep, new TaskCanceledException("timeout"));

        interrupted.Level.Should().Be(LogEventLevel.Information);
        interrupted.MessageTemplate.Text.Should().Contain("sweep interrupted");
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(TaskCanceledException))]
    public async Task IntervalReadThrows_UsesTheConstructorIntervalAndKeepsRunning(Type exceptionType)
    {
        var exception = (Exception)Activator.CreateInstance(exceptionType)!;
        using var service = new TestSweepService(
            _log.CreateLogger(), _time, interval: () => Task.FromException<TimeSpan>(exception));
        await service.StartAsync(CancellationToken.None);

        (await _time.PassGracePeriodAsync(service)).Should().Be(ConstructorInterval);

        var warning = _log.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Subject;
        warning.MessageTemplate.Text.Should().Contain("failed to read the sweep interval");
        warning.Exception.Should().BeSameAs(exception);
        service.ExecuteTask!.IsCompleted.Should().BeFalse();
        await service.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task StoppingTheHost_DuringTheGracePeriod_EndsTheServiceWithoutAFault()
    {
        var sweeps = 0;
        using var service = new TestSweepService(
            _log.CreateLogger(), _time, sweep: () => { sweeps++; return Task.CompletedTask; });

        await BackgroundServiceRunner.StopHostAtAsync(service, _time.TimerCreated, _log);

        sweeps.Should().Be(0);
    }

    /// <summary>
    /// Runs a service whose given sweep throws until the sweep after it has started, and returns the one event that
    /// carries the exception.
    /// </summary>
    private async Task<LogEvent> RunOneFailingSweepAsync(int failingSweep, Exception exception)
    {
        var sweepStarted = new SemaphoreSlim(0);
        var sweeps = 0;
        using var service = new TestSweepService(_log.CreateLogger(), _time, sweep: () =>
        {
            sweepStarted.Release();
            return Interlocked.Increment(ref sweeps) == failingSweep
                ? Task.FromException(exception)
                : Task.CompletedTask;
        });

        await _time.StartAndTickAsync(service, sweepStarted, ticks: failingSweep);

        service.ExecuteTask!.IsCompleted.Should().BeFalse();
        await service.StopAsync(CancellationToken.None);
        return _log.Events.Should().ContainSingle(e => e.Exception == exception).Subject;
    }
}
