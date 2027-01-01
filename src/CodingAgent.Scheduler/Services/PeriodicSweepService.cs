using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.Services;

/// <summary>
/// Base class of the Scheduler's periodic sweeps: waits a grace period, sweeps once, then sweeps on a timer.
/// </summary>
/// <remarks>
/// Only a cancelled stopping token ends the loop. An exception that leaves <see cref="ExecuteAsync"/> stops the
/// whole Scheduler host (the default <c>BackgroundServiceExceptionBehavior.StopHost</c>), so every other exception
/// from a sweep or from reading the interval is logged and the loop goes on. That includes a cancellation while the
/// host is running: a sweep's token is also cancelled when the leader lease is lost, and a call can throw a
/// <see cref="TaskCanceledException"/> of its own.
/// </remarks>
public abstract class PeriodicSweepService : BackgroundService
{
    private static readonly TimeSpan DefaultGracePeriod = TimeSpan.FromSeconds(60);

    private readonly string _sweepName;
    private readonly TimeSpan _gracePeriod;
    private readonly TimeSpan _sweepInterval;
    private readonly TimeProvider _timeProvider;

    /// <param name="sweepName">Names the sweep in the log messages.</param>
    /// <param name="logger">The logger of the derived service.</param>
    /// <param name="gracePeriod">The wait before the first sweep; <c>default</c> means 60 seconds.</param>
    /// <param name="sweepInterval">
    /// The time between sweeps, unless <see cref="LoadSweepIntervalAsync"/> is overridden. Also used when that throws.
    /// </param>
    /// <param name="timeProvider">The clock of the grace period and the timer; null means the system clock.</param>
    protected PeriodicSweepService(
        string sweepName, ILogger logger, TimeSpan gracePeriod, TimeSpan sweepInterval, TimeProvider? timeProvider)
    {
        ArgumentNullException.ThrowIfNull(sweepName);
        ArgumentNullException.ThrowIfNull(logger);
        _sweepName = sweepName;
        Logger = logger;
        _gracePeriod = gracePeriod == default ? DefaultGracePeriod : gracePeriod;
        _sweepInterval = sweepInterval;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>The logger passed to the constructor.</summary>
    protected ILogger Logger { get; }

    /// <summary>Runs one sweep. The derived service gates it on leadership.</summary>
    protected abstract Task SweepAsync(CancellationToken ct);

    /// <summary>The time between sweeps. Read once, after the first sweep.</summary>
    protected virtual Task<TimeSpan> LoadSweepIntervalAsync(CancellationToken ct) => Task.FromResult(_sweepInterval);

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            Logger.Information("{SweepName:l}: waiting {GracePeriod} grace period before first sweep", _sweepName, _gracePeriod);
            await Task.Delay(_gracePeriod, _timeProvider, stoppingToken);

            await RunSweepAsync(stoppingToken);

            using var timer = new PeriodicTimer(await ReadSweepIntervalAsync(stoppingToken), _timeProvider);
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunSweepAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Expected on shutdown.
        }

        Logger.Information("{SweepName:l} service stopping", _sweepName);
    }

    // Neither catch takes the shutdown's own cancellation: that one ends the loop.
    private async Task RunSweepAsync(CancellationToken stoppingToken)
    {
        try
        {
            await SweepAsync(stoppingToken);
        }
        catch (OperationCanceledException ex) when (!stoppingToken.IsCancellationRequested)
        {
            Logger.Information(ex, "{SweepName:l}: sweep interrupted — will retry next interval", _sweepName);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Logger.Warning(ex, "{SweepName:l}: sweep failed — will retry next interval", _sweepName);
        }
    }

    private async Task<TimeSpan> ReadSweepIntervalAsync(CancellationToken stoppingToken)
    {
        try
        {
            return await LoadSweepIntervalAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
        {
            Logger.Warning(ex, "{SweepName:l}: failed to read the sweep interval — using {Interval}", _sweepName, _sweepInterval);
            return _sweepInterval;
        }
    }
}
