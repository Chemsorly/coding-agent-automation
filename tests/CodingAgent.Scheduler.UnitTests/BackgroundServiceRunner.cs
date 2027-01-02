using System.Threading.Channels;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Serilog.Events;

namespace CodingAgent.Scheduler.UnitTests;

/// <summary>
/// Runs a timer-driven <see cref="BackgroundService"/> until a mock signals the call a test asserts on.
/// </summary>
/// <remarks>
/// Running the service for a fixed window and then asserting fails when the test host stalls past
/// the window before the first tick (loaded CI runners, resource-limited agent pods): the stop
/// cancels the service before it has done anything. Waiting on the signal only lengthens the run;
/// the 30s bound is a hang detector.
/// </remarks>
internal static class BackgroundServiceRunner
{
    /// <summary>
    /// Waits for <paramref name="signal"/> from a started service. Fails when <c>ExecuteTask</c> ends first, or after 30s.
    /// </summary>
    public static async Task WaitForAsync(BackgroundService service, Task signal, string because)
    {
        var completed = await Task.WhenAny(signal, service.ExecuteTask!, Task.Delay(TimeSpan.FromSeconds(30)));
        completed.Should().BeSameAs(signal, because);
    }

    /// <summary>
    /// Runs the service in a host, stops the host once <paramref name="signal"/> has fired, and asserts that the
    /// service ended cleanly. <paramref name="log"/> must hold the events of the service's logger.
    /// Returns the "service stopping" event.
    /// </summary>
    public static async Task<LogEvent> StopHostAtAsync(BackgroundService service, Task signal, CaptureSink log)
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddSingleton<IHostedService>(service))
            .Build();
        await host.StartAsync();
        await WaitForAsync(service, signal, "the service must get to where the host is stopped");

        await host.StopAsync();

        // An escaped cancellation leaves ExecuteTask Canceled, not Faulted.
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue("stopping the host must end the service without a fault");
        // A catch that also takes the shutdown's cancellation still lets the task complete: only the log shows it.
        log.Events.Should().NotContain(e => e.Level >= LogEventLevel.Warning);
        log.Events.Should().NotContain(e => e.MessageTemplate.Text.Contains("sweep interrupted"));
        return log.Events.Should().ContainSingle(e => e.MessageTemplate.Text.Contains("service stopping")).Subject;
    }

    /// <summary>
    /// Like <see cref="StopHostAtAsync"/> for services that do not log a "service stopping" event: starts the
    /// service, stops the host once <paramref name="signal"/> fires, and asserts that it ended cleanly without warnings.
    /// </summary>
    public static Task StopHostAsync(BackgroundService service, Task signal, CaptureSink log) =>
        StopHostAsync(service, log, () =>
            WaitForAsync(service, signal, "the service must get to where the host is stopped"));

    /// <summary>Starts the service in a host, waits for <paramref name="waitBeforeStop"/>, then stops the host.</summary>
    public static async Task StopHostAsync(BackgroundService service, CaptureSink log, Func<Task> waitBeforeStop)
    {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddSingleton<IHostedService>(service))
            .Build();
        await host.StartAsync();
        await waitBeforeStop();

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await host.StopAsync(timeout.Token);

        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue("stopping the host must end the service without a fault");
        log.Events.Should().NotContain(e => e.Level >= LogEventLevel.Warning);
        log.Events.Should().NotContain(e => e.MessageTemplate.Text.Contains("interrupted"),
            "stopping the host must not be logged as a lost lease");
    }

    /// <summary>Stops a started service with a 5s timeout, ignoring a timeout or cancellation.</summary>
    public static async Task StopServiceAsync(BackgroundService service)
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await service.StopAsync(stop.Token); } catch { /* timeout or cancellation — ignore */ }
    }

    /// <summary>
    /// Starts <paramref name="service"/>, waits for the interrupted first tick, lets the gate regain leadership,
    /// and asserts that the service keeps running, logs the interruption as information with no warnings, and runs again.
    /// </summary>
    public static async Task AssertInterruptedTickKeepsRunningAndRunsAgainAsync(
        BackgroundService service,
        ScriptedLeaderGate gate,
        Task interruptedTick,
        Task secondTick,
        CaptureSink log,
        string interruptedLogText,
        Action afterFirstTick)
    {
        await service.StartAsync(CancellationToken.None);
        try
        {
            await WaitForAsync(service, interruptedTick, "the first tick must run");
            afterFirstTick();
            gate.RegainLease();
            await WaitForAsync(service, secondTick, "a later tick must run once the replica leads again");

            service.ExecuteTask!.IsCompleted.Should().BeFalse("losing leadership must not end the service");
            log.Events.Should().NotContain(e => e.Level >= LogEventLevel.Warning);
            await WaitForLogAsync(log,
                e => e.Level == LogEventLevel.Information && e.MessageTemplate.Text.Contains(interruptedLogText),
                "losing leadership during a tick must be logged as information");
        }
        finally
        {
            await StopServiceAsync(service);
        }
    }

    /// <summary>Returns a call that completes once <paramref name="started"/> has fired, then blocks until cancelled.</summary>
    public static Func<CancellationToken, Task<T>> BlockUntilCancelled<T>(CallSignal started, T result) =>
        ct => BlockUntilCancelledAsync(ct, started, result);

    /// <summary>Completes once <paramref name="started"/> has fired, then blocks until <paramref name="ct"/> is cancelled.</summary>
    public static async Task<T> BlockUntilCancelledAsync<T>(CancellationToken ct, CallSignal started, T result)
    {
        started.Hit();
        await Task.Delay(Timeout.Infinite, ct);
        return result;
    }

    /// <summary>Waits until the sink holds an event matching <paramref name="predicate"/>.</summary>
    public static async Task<LogEvent> WaitForLogAsync(CaptureSink log, Func<LogEvent, bool> predicate, string because)
    {
        for (var attempt = 0; attempt < 3000; attempt++)
        {
            var match = log.Events.FirstOrDefault(predicate);
            if (match is not null)
                return match;
            await Task.Delay(TimeSpan.FromMilliseconds(10));
        }

        log.Events.Should().Contain(e => predicate(e), because);
        return log.Events.First(predicate);
    }

    public static async Task RunUntilAsync(BackgroundService service, Task signal, string because)
    {
        await service.StartAsync(CancellationToken.None);
        try
        {
            var completed = await Task.WhenAny(signal, Task.Delay(TimeSpan.FromSeconds(30)));
            completed.Should().BeSameAs(signal, because);
        }
        finally
        {
            // Stop with a timeout — BackgroundService.StopAsync can hang if ExecuteAsync doesn't respond
            using var stopCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await service.StopAsync(stopCts.Token); } catch { /* timeout or cancellation — ignore */ }
            service.Dispose();
        }
    }
}

/// <summary>What cancels a call during a sweep while the host keeps running.</summary>
public enum SweepInterruption
{
    /// <summary>The leader token is cancelled during the call.</summary>
    LeaseLost,

    /// <summary>The call throws a <see cref="TaskCanceledException"/> of its own, as an HTTP timeout does.</summary>
    CallTimeout
}

/// <summary>
/// A leader gate that stays leader, and whose lease can be lost: the current term's token is cancelled and a new
/// term starts, so that the next sweep runs again.
/// </summary>
/// <summary>
/// A controllable leader gate for tests: leadership can be lost (moving to not-leader and cancelling the
/// current term's token) and regained (returning to leader with a fresh uncancelled term token).
/// </summary>
internal sealed class ScriptedLeaderGate : ILeaderGate
{
    private readonly Lock _sync = new();
    private CancellationTokenSource _term;
    private bool _isLeader;

    public ScriptedLeaderGate(bool isLeader = true)
    {
        _isLeader = isLeader;
        _term = new CancellationTokenSource();
        if (!isLeader)
            _term.Cancel();
    }

    public bool IsLeader
    {
        get
        {
            lock (_sync)
                return _isLeader;
        }
    }

    public CancellationToken LeaderToken
    {
        get
        {
            lock (_sync)
                return _term.Token;
        }
    }

    public void LoseLease()
    {
        CancellationTokenSource term;
        lock (_sync)
        {
            _isLeader = false;
            term = _term;
        }

        term.Cancel();
    }

    public void RegainLease()
    {
        lock (_sync)
        {
            _isLeader = true;
            if (_term.IsCancellationRequested)
                _term = new CancellationTokenSource();
        }
    }
}

internal sealed class TermLeaderGate : ILeaderGate
{
    private CancellationTokenSource _term = new();

    public bool IsLeader => true;

    public CancellationToken LeaderToken => Volatile.Read(ref _term).Token;

    public void LoseAndRegainLease() => Interlocked.Exchange(ref _term, new CancellationTokenSource()).Cancel();

    /// <summary>
    /// Whether losing the lease cancelled the token of the interrupted call; null until a lease is lost in
    /// <see cref="Interrupt"/>. A test asserts it: an assertion that fails inside the call is only caught and logged
    /// by the sweep loop.
    /// </summary>
    public bool? LeaseLossCancelledCall { get; private set; }

    /// <summary>
    /// The result of a call that is interrupted in the given way. For a lost lease, <paramref name="callToken"/> must
    /// be linked to <see cref="LeaderToken"/>: see <see cref="LeaseLossCancelledCall"/>.
    /// </summary>
    public Task<T> Interrupt<T>(SweepInterruption interruption, CancellationToken callToken)
    {
        if (interruption == SweepInterruption.CallTimeout)
            return Task.FromException<T>(new TaskCanceledException("The request timed out"));

        LoseAndRegainLease();
        LeaseLossCancelledCall = callToken.IsCancellationRequested;
        return Task.FromCanceled<T>(callToken);
    }
}

/// <summary>
/// A fake clock that records each timer it creates. A started service runs on another thread, so a test waits for
/// the timer before it advances the clock: an earlier advance would be lost.
/// </summary>
internal sealed class RecordingTimeProvider : FakeTimeProvider
{
    private readonly Channel<(TimeSpan DueTime, TimeSpan Period)> _timers =
        Channel.CreateUnbounded<(TimeSpan DueTime, TimeSpan Period)>();

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        var timer = base.CreateTimer(callback, state, dueTime, period);
        _timers.Writer.TryWrite((dueTime, period));
        return timer;
    }

    /// <summary>The next timer the service creates. Fails when <c>ExecuteTask</c> ends first, or after 30s.</summary>
    public async Task<(TimeSpan DueTime, TimeSpan Period)> NextTimerAsync(BackgroundService service)
    {
        var next = _timers.Reader.ReadAsync().AsTask();
        await BackgroundServiceRunner.WaitForAsync(service, next, "the service must create its next timer");
        return await next;
    }

    /// <summary>
    /// Lets the grace period of a started sweep service pass and returns the period of its sweep timer. The initial
    /// sweep has ended by then.
    /// </summary>
    public async Task<TimeSpan> PassGracePeriodAsync(BackgroundService service)
    {
        var grace = await NextTimerAsync(service);
        Advance(grace.DueTime);
        return (await NextTimerAsync(service)).Period;
    }

    /// <summary>Completes once a timer is recorded and not yet read: the first one shows that the service runs.</summary>
    public Task TimerCreated => _timers.Reader.WaitToReadAsync().AsTask();

    /// <summary>
    /// Starts a sweep service and lets it sweep: the initial sweep, then one more for each of the
    /// <paramref name="ticks"/>. Each sweep releases <paramref name="sweepStarted"/> once.
    /// </summary>
    public async Task StartAndTickAsync(BackgroundService service, SemaphoreSlim sweepStarted, int ticks)
    {
        await service.StartAsync(CancellationToken.None);
        var interval = await PassGracePeriodAsync(service);
        await BackgroundServiceRunner.WaitForAsync(service, sweepStarted.WaitAsync(), "the initial sweep must start");

        for (var tick = 1; tick <= ticks; tick++)
        {
            Advance(interval);
            await BackgroundServiceRunner.WaitForAsync(service, sweepStarted.WaitAsync(), "the next sweep must start");
        }
    }
}

/// <summary>
/// Completes <see cref="Reached"/> once <see cref="Hit"/> has been called <c>count</c> times.
/// Hook <see cref="Hit"/> into a mock callback; waiting for the second call of a once-per-tick
/// mock proves the first tick ran to completion. Thread-safe.
/// </summary>
internal sealed class CallSignal(int count = 1)
{
    private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _calls;

    public Task Reached => _reached.Task;

    public int Calls => Volatile.Read(ref _calls);

    public void Hit()
    {
        if (Interlocked.Increment(ref _calls) >= count)
            _reached.TrySetResult();
    }
}
