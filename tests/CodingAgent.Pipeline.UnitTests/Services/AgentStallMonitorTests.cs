using AwesomeAssertions;
using Microsoft.Extensions.Time.Testing;
using Moq;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.UnitTests.Helpers;
using CodingAgent.Web.TestUtilities;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Unit tests for <see cref="AgentStallMonitor"/>.
///
/// All timing-sensitive tests inject <see cref="FakeTimeProvider"/> so they are
/// deterministic — no wall-clock waits, no CI flakiness.
///
/// Pattern: create a <see cref="SignalingFakeTimeProvider"/>, await its
/// <c>FirstTimerRegistered</c> task to know when the monitor has registered its
/// first <c>Task.Delay</c> callback with FakeTimeProvider, then call
/// <c>fakeTime.Advance()</c> to unblock it. This is fully race-free because the
/// timer registration happens synchronously inside <c>Task.Delay</c>'s call to
/// <c>CreateTimer</c> — so by the time the signal fires, the timer is guaranteed
/// to be queued.
/// </summary>
public class AgentStallMonitorTests
{
    private readonly Mock<IAgentProvider> _mockAgent;
    private readonly Mock<Serilog.ILogger> _mockLogger;
    private readonly PipelineRun _run;

    public AgentStallMonitorTests()
    {
        _mockAgent = new Mock<IAgentProvider>();
        _mockLogger = new Mock<Serilog.ILogger>();
        _run = new PipelineRun
        {
            RunId = "test-run",
            IssueIdentifier = "42",
            IssueTitle = "Test Issue",
            IssueProviderConfigId = "ip",
            RepoProviderConfigId = "rp"
        };
    }

    /// <summary>
    /// Wraps <see cref="FakeTimeProvider"/> and signals <see cref="FirstTimerRegistered"/>
    /// the first time <see cref="CreateTimer"/> is called. This lets tests wait until the
    /// monitor has registered its polling timer before advancing fake time, eliminating the
    /// race that existed when a fixed-duration <c>Task.Delay</c> was used for synchronisation.
    /// </summary>
    private sealed class SignalingFakeTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private readonly TaskCompletionSource _firstTimer =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when the first <c>CreateTimer</c> call has been made.</summary>
        public Task FirstTimerRegistered => _firstTimer.Task;

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = inner.CreateTimer(callback, state, dueTime, period);
            _firstTimer.TrySetResult();
            return timer;
        }
    }

    // ── DetectsProcessDeath ────────────────────────────────────────────────────

    [Fact]
    public async Task DetectsProcessDeath_LogsErrorWithPhaseContext()
    {
        var fakeTime = new FakeTimeProvider();
        var signalingTime = new SignalingFakeTimeProvider(fakeTime);

        // Large intervals so the kill/warning paths never fire — only process death matters here
        var config = new PipelineConfiguration
        {
            StallPollInterval = TimeSpan.FromMinutes(1),
            StallWarningInterval = TimeSpan.FromHours(1),
            AgentTimeout = TimeSpan.FromHours(1)
        };

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 42, IsProcessAlive = false });

        var tcs = new TaskCompletionSource<AgentResult>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns(tcs.Task);

        var task = AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(_mockAgent.Object, _run, config, "Test phase", null, _mockLogger.Object),
            new AgentRequest { Prompt = "test", WorkspacePath = "/ws" },
            timeProvider: signalingTime,
            ct: CancellationToken.None);

        // Wait until the monitor has registered its timer with FakeTimeProvider, then advance
        await signalingTime.FirstTimerRegistered;
        fakeTime.Advance(TimeSpan.FromMinutes(1)); // trigger one poll tick

        // Wait for the monitor to enqueue the death message
        await WaitForChatHistoryAsync(_run, fakeTime, TimeSpan.FromMinutes(1));

        tcs.SetResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
        await task;

        _run.ChatHistory.Should().Contain(c =>
            c.Role == ChatRole.System &&
            c.Content.Contains("Test phase") &&
            c.Content.Contains("agent process is no longer alive") &&
            c.Content.Contains("42"));
    }

    // ── DetectsSilence ─────────────────────────────────────────────────────────

    [Fact]
    public async Task DetectsSilence_LogsWarningWithPhaseContext()
    {
        var fakeTime = new FakeTimeProvider();
        var signalingTime = new SignalingFakeTimeProvider(fakeTime);

        // LastOutputTime 3 minutes before fake "now" — already silent
        var config = new PipelineConfiguration
        {
            StallPollInterval = TimeSpan.FromMinutes(1),
            StallWarningInterval = TimeSpan.FromMinutes(2), // silence threshold: 2m
            AgentTimeout = TimeSpan.FromHours(1)            // kill threshold way out
        };

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus
            {
                IsExecuting = true,
                ProcessId = 1,
                IsProcessAlive = true,
                // Already 3 minutes silent relative to fake "now"
                LastOutputTime = fakeTime.GetUtcNow().UtcDateTime.AddMinutes(-3)
            });

        var tcs = new TaskCompletionSource<AgentResult>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns(tcs.Task);

        var task = AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(_mockAgent.Object, _run, config, "Code review agent 'Correctness'", null, _mockLogger.Object),
            new AgentRequest { Prompt = "test", WorkspacePath = "/ws" },
            timeProvider: signalingTime,
            ct: CancellationToken.None);

        // After one poll tick: silence=3m > StallWarningInterval=2m.
        // lastWarnTime is initialised to fake-now, so timeSinceLastWarn = 1m after advancing.
        // We need timeSinceLastWarn >= StallWarningInterval=2m, so advance 2m total.
        await signalingTime.FirstTimerRegistered;
        fakeTime.Advance(TimeSpan.FromMinutes(2)); // poll tick + satisfies timeSinceLastWarn check
        await WaitForChatHistoryAsync(_run, fakeTime, TimeSpan.FromMinutes(1));

        tcs.SetResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
        await task;

        _run.ChatHistory.Should().Contain(c =>
            c.Role == ChatRole.System &&
            c.Content.Contains("Code review agent 'Correctness'") &&
            c.Content.Contains("no output for"));
    }

    // ── KillsAfterHardTimeout ──────────────────────────────────────────────────

    [Fact]
    public async Task KillsAfterHardTimeout_CallsKillAsync()
    {
        var fakeTime = new FakeTimeProvider();
        var signalingTime = new SignalingFakeTimeProvider(fakeTime);

        var config = new PipelineConfiguration
        {
            StallPollInterval = TimeSpan.FromMinutes(1),
            StallWarningInterval = TimeSpan.FromHours(1), // suppress warnings
            AgentTimeout = TimeSpan.FromMinutes(5)        // kill after 5m silence
        };

        // Agent has been silent for 10 minutes relative to fake "now" — already past kill threshold
        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus
            {
                IsExecuting = true,
                ProcessId = 1,
                IsProcessAlive = true,
                LastOutputTime = fakeTime.GetUtcNow().UtcDateTime.AddMinutes(-10)
            });

        var tcs = new TaskCompletionSource<AgentResult>();
        var killCalled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns(tcs.Task);
        _mockAgent.Setup(a => a.KillAsync())
            .Callback(() => killCalled.TrySetResult(true))
            .Returns(Task.CompletedTask);

        var task = AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(_mockAgent.Object, _run, config, "Stuck agent", null, _mockLogger.Object),
            new AgentRequest { Prompt = "test", WorkspacePath = "/ws" },
            timeProvider: signalingTime,
            ct: CancellationToken.None);

        // Wait until the monitor has registered its timer with FakeTimeProvider, then advance
        await signalingTime.FirstTimerRegistered;

        // Advance 1 minute → poll tick fires, silence = 10m+1m = 11m > AgentTimeout=5m → KillAsync called
        fakeTime.Advance(TimeSpan.FromMinutes(1));

        // KillAsync must be called promptly — no wall-clock dependency. The bound is a hang
        // detector only: the fake-time Advance unblocks the monitor, which then needs a thread-pool hop.
        await BackgroundWait.SignalledAsync(killCalled.Task, "KillAsync must be called once silence exceeds AgentTimeout");

        tcs.SetResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
        await task;

        _mockAgent.Verify(a => a.KillAsync(), Times.Once);
        _run.ChatHistory.Should().Contain(c =>
            c.Role == ChatRole.System &&
            c.Content.Contains("Forcefully terminating agent process"));
    }

    // ── CancelsCleanlyOnNormalCompletion ───────────────────────────────────────

    [Fact]
    public async Task CancelsCleanlyOnNormalCompletion()
    {
        var fakeTime = new FakeTimeProvider();

        var config = new PipelineConfiguration
        {
            StallPollInterval = TimeSpan.FromMinutes(1),
            StallWarningInterval = TimeSpan.FromHours(1),
            AgentTimeout = TimeSpan.FromHours(1)
        };

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus
            {
                IsExecuting = true,
                ProcessId = 1,
                IsProcessAlive = true,
                LastOutputTime = fakeTime.GetUtcNow().UtcDateTime
            });

        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ReturnsAsync(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });

        var result = await AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(_mockAgent.Object, _run, config, "Fast agent", null, _mockLogger.Object),
            new AgentRequest { Prompt = "test", WorkspacePath = "/ws" },
            timeProvider: fakeTime,
            ct: CancellationToken.None);

        result.ExitCode.Should().Be(0);
        _mockAgent.Verify(a => a.KillAsync(), Times.Never);
    }

    // ── MonitorAsync ───────────────────────────────────────────────────────────

    [Fact]
    public async Task MonitorAsync_WrapsVoidAgentCall()
    {
        var fakeTime = new FakeTimeProvider();
        var signalingTime = new SignalingFakeTimeProvider(fakeTime);

        var config = new PipelineConfiguration
        {
            StallPollInterval = TimeSpan.FromMinutes(1),
            StallWarningInterval = TimeSpan.FromHours(1),
            AgentTimeout = TimeSpan.FromHours(1)
        };

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 1, IsProcessAlive = false });

        var called = false;
        var tcs = new TaskCompletionSource();
        _mockAgent.Setup(a => a.EnsureSessionAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Returns(() => { called = true; return tcs.Task; });

        var task = AgentStallMonitor.MonitorAsync(
            new AgentMonitorContext(_mockAgent.Object, _run, config, "Session warm-up", null, _mockLogger.Object),
            () => _mockAgent.Object.EnsureSessionAsync("/ws", CancellationToken.None),
            timeProvider: signalingTime,
            ct: CancellationToken.None);

        await signalingTime.FirstTimerRegistered;
        fakeTime.Advance(TimeSpan.FromMinutes(1));
        await WaitForChatHistoryAsync(_run, fakeTime, TimeSpan.FromMinutes(1));

        tcs.SetResult();
        await task;

        called.Should().BeTrue();
        _run.ChatHistory.Should().Contain(c =>
            c.Role == ChatRole.System &&
            c.Content.Contains("Session warm-up") &&
            c.Content.Contains("agent process is no longer alive"));
    }

    // ── Stall reporting to the API ─────────────────────────────────────────────

    [Fact]
    public async Task HandleKillTimeoutAsync_ReportsStallKillWithDescriptionPhase()
    {
        var fakeTime = new FakeTimeProvider();
        var signalingTime = new SignalingFakeTimeProvider(fakeTime);
        var reported = new System.Collections.Concurrent.ConcurrentQueue<(string Phase, string Kind)>();

        var config = new PipelineConfiguration
        {
            StallPollInterval = TimeSpan.FromMinutes(1),
            StallWarningInterval = TimeSpan.FromHours(1),
            AgentTimeout = TimeSpan.FromMinutes(5)
        };

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus
            {
                IsExecuting = true,
                ProcessId = 1,
                IsProcessAlive = true,
                LastOutputTime = fakeTime.GetUtcNow().UtcDateTime.AddMinutes(-10)
            });

        var tcs = new TaskCompletionSource<AgentResult>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns(tcs.Task);
        _mockAgent.Setup(a => a.KillAsync()).Returns(Task.CompletedTask);

        // No phase key: the reported phase comes from the description.
        var task = AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(_mockAgent.Object, _run, config, "Quality gate retry agent (attempt 2)", null, _mockLogger.Object),
            new AgentRequest { Prompt = "test", WorkspacePath = "/ws" },
            reportStallEvent: (phase, kind) => reported.Enqueue((phase, kind)),
            timeProvider: signalingTime,
            ct: CancellationToken.None);

        await signalingTime.FirstTimerRegistered;
        fakeTime.Advance(TimeSpan.FromMinutes(1));
        await WaitForAsync(() => !reported.IsEmpty, fakeTime, TimeSpan.FromMinutes(1));

        tcs.SetResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
        await task;

        reported.Should().ContainSingle().Which.Should().Be(
            (PipelineTelemetry.RunPhases.QualityGate, PipelineTelemetry.AgentStallKinds.StallKill));
    }

    [Fact]
    public async Task HandleProcessDeath_ReportsProcessDeathWithNormalizedPhaseKey()
    {
        var fakeTime = new FakeTimeProvider();
        var signalingTime = new SignalingFakeTimeProvider(fakeTime);
        var reported = new System.Collections.Concurrent.ConcurrentQueue<(string Phase, string Kind)>();

        var config = new PipelineConfiguration
        {
            StallPollInterval = TimeSpan.FromMinutes(1),
            StallWarningInterval = TimeSpan.FromHours(1),
            AgentTimeout = TimeSpan.FromHours(1)
        };

        _mockAgent.Setup(a => a.GetHealthStatus())
            .Returns(new AgentHealthStatus { IsExecuting = true, ProcessId = 99, IsProcessAlive = false });

        var tcs = new TaskCompletionSource<AgentResult>();
        _mockAgent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns(tcs.Task);

        // A per-reviewer phase key is reported as the normalized "review" phase.
        var task = AgentStallMonitor.ExecuteWithMonitoringAsync(
            new AgentMonitorContext(_mockAgent.Object, _run, config, "Code review agent", null, _mockLogger.Object),
            new AgentRequest { Prompt = "test", WorkspacePath = "/ws" },
            reportStallEvent: (phase, kind) => reported.Enqueue((phase, kind)),
            timeProvider: signalingTime, phase: "review_correctness",
            ct: CancellationToken.None);

        await signalingTime.FirstTimerRegistered;
        fakeTime.Advance(TimeSpan.FromMinutes(1));
        await WaitForAsync(() => !reported.IsEmpty, fakeTime, TimeSpan.FromMinutes(1));

        tcs.SetResult(new AgentResult { ExitCode = 0, OutputLines = Array.Empty<string>() });
        await task;

        reported.Should().ContainSingle().Which.Should().Be(
            (PipelineTelemetry.RunPhases.Review, PipelineTelemetry.AgentStallKinds.ProcessDeath));
    }

    // ── Polling helpers ────────────────────────────────────────────────────────

    /// <summary>
    /// Waits up to BackgroundWait.Timeout for the monitor to enqueue a ChatHistory entry.
    /// The wait is cheap because the monitor fires immediately after <c>fakeTime.Advance</c>
    /// unblocks its <c>Delay</c> — this loop typically exits on the first or second iteration.
    /// The cap (BackgroundWait.Timeout) guards against ThreadPool scheduling delays on loaded CI runners.
    /// <para>
    /// When <paramref name="fakeTime"/> and <paramref name="advancePerTick"/> are provided,
    /// the clock is periodically re-advanced while waiting — recovering from the race where
    /// the initial <c>fakeTime.Advance</c> fired before the monitor's Task.Run loop had
    /// registered its first <c>timeProvider.Delay</c>. Mirrors the pattern in
    /// <see cref="WaitForAsync"/>.
    /// </para>
    /// </summary>
    private static async Task WaitForChatHistoryAsync(
        PipelineRun run,
        FakeTimeProvider? fakeTime = null,
        TimeSpan? advancePerTick = null)
    {
        var deadline = DateTime.UtcNow + BackgroundWait.Timeout;
        while (run.ChatHistory.IsEmpty && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            if (run.ChatHistory.IsEmpty && fakeTime is not null && advancePerTick is not null)
                fakeTime.Advance(advancePerTick.Value);
        }
    }

    /// <summary>
    /// Waits up to BackgroundWait.Timeout for <paramref name="condition"/> to hold.
    /// Periodically re-advances the fake clock by <paramref name="advancePerTick"/> to
    /// recover from the race where the initial <c>fakeTime.Advance</c> fired before the
    /// monitor's Task.Run loop had registered its first <c>timeProvider.Delay</c>. Without
    /// re-advancing, a single missed advance means the event never fires and the test
    /// spins to the deadline — a flaky failure. (test quality review CRITICAL)
    /// </summary>
    private static async Task WaitForAsync(
        Func<bool> condition,
        FakeTimeProvider fakeTime,
        TimeSpan advancePerTick)
    {
        var deadline = DateTime.UtcNow + BackgroundWait.Timeout;
        while (!condition() && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
            if (!condition())
                fakeTime.Advance(advancePerTick);
        }
    }
}
