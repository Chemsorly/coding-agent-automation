using AwesomeAssertions;
using CodingAgent.Api.Client;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Scheduler.Services;
using Moq;
using Serilog.Events;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Threading.RateLimiting;
using Xunit;
using ILogger = Serilog.ILogger;

namespace CodingAgent.Scheduler.UnitTests;

/// <summary>
/// Unit tests for <see cref="WorkItemDispatchLoop"/>.
/// Most tests call PollAndDispatchAsync directly; loop tests use a fast tick interval (1ms) and run
/// the service until a mock signals the call they assert on (see <see cref="BackgroundServiceRunner"/>).
/// All tests are in the SchedulerTiming collection to serialize against other PeriodicTimer tests.
/// </summary>
[Collection("Metrics")]
public sealed class WorkItemDispatchLoopTests : IDisposable
{
    private readonly Mock<IPipelineApiWorkItemClient> _mockClient;
    private readonly Mock<ILeaderGate> _mockLeaderGate;
    private readonly Mock<ILogger> _mockLogger;

    // Class-level ActivityListener: captures all Dispatch.Attempt spans across test methods.
    // Class-level (not per-method) avoids listener accumulation when multiple tests run within
    // the same class — inline 'using var' listeners register globally and can bleed across methods.
    // The [Collection("SchedulerTiming")] attribute serialises this class against all other
    // timing-sensitive scheduler tests, preventing cross-class ActivitySource races.
    private readonly ActivityListener _activityListener;
    private readonly ConcurrentBag<Activity> _capturedActivities = [];

    public WorkItemDispatchLoopTests()
    {
        _mockClient = new Mock<IPipelineApiWorkItemClient>();
        _mockLeaderGate = new Mock<ILeaderGate>();
        _mockLogger = new Mock<ILogger>();
        _mockLogger.Setup(l => l.ForContext<WorkItemDispatchLoop>())
            .Returns(_mockLogger.Object);
        _mockLogger.Setup(l => l.ForContext(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<bool>()))
            .Returns(_mockLogger.Object);

        _activityListener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            // SampleUsingParentId required for activities created without an explicit parent context
            // (common in unit tests where Activity.Current is null). Without it, StartActivity can
            // return null even when a listener is registered. (Brain: Entry 1 — lessons-learned.md)
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            // Use ActivityStopped (not ActivityStarted) — tags set after StartActivity are only
            // visible at stop time. (Brain: Entry 1 — lessons-learned.md)
            ActivityStopped = a => _capturedActivities.Add(a)
        };
        ActivitySource.AddActivityListener(_activityListener);
    }

    public void Dispose() { _activityListener.Dispose(); GC.SuppressFinalize(this); }

    private WorkItemDispatchLoop CreatePoller()
        => new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100,   // high limit so rate limiting never blocks in tests
            interval: TimeSpan.FromMilliseconds(1));

    private static PendingWorkItemDto MakeItem(Guid? id = null, string agentSelector = "kiro")
        => new PendingWorkItemDto
        {
            Id = id ?? Guid.NewGuid(),
            IssueIdentifier = "owner/repo#1",
            IssueProviderConfigId = "github",
            TaskType = WorkItemTaskType.Implementation,
            CreatedAt = DateTimeOffset.UtcNow,
            AgentSelector = agentSelector,
            RetryCount = 0,
            TimeoutSeconds = 3600
        };

    private static long QueuedRateLimitRequests(WorkItemDispatchLoop poller)
    {
        var limiter = (TokenBucketRateLimiter)typeof(WorkItemDispatchLoop)
            .GetField("_rateLimiter", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(poller)!;
        return limiter.GetStatistics()!.CurrentQueuedCount;
    }

    private static async Task WaitForQueuedRateLimitPermitAsync(WorkItemDispatchLoop poller)
    {
        for (var attempt = 0; attempt < 500; attempt++)
        {
            if (QueuedRateLimitRequests(poller) > 0)
                return;
            poller.ExecuteTask!.IsCompleted.Should().BeFalse(
                "the service must stay running while a dispatch waits for a rate-limit permit");
            await Task.Delay(TimeSpan.FromMilliseconds(5));
        }

        QueuedRateLimitRequests(poller).Should().BeGreaterThan(0,
            "the next item must be waiting for a rate-limit permit");
    }

    private void SetupTwoPendingItemsThenEmpty(
        PendingWorkItemDto first, PendingWorkItemDto second, CallSignal? laterTick = null)
    {
        var pendingReads = 0;
        _mockClient.Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((int _, CancellationToken _) =>
            {
                if (Interlocked.Increment(ref pendingReads) == 1)
                    return Task.FromResult<IReadOnlyList<PendingWorkItemDto>>([first, second]);
                laterTick?.Hit();
                return Task.FromResult<IReadOnlyList<PendingWorkItemDto>>([]);
            });
        _mockClient.Setup(c => c.DispatchPendingAsync(second.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.Dispatched);
    }

    // ── Leader gating ─────────────────────────────────────────────────────

    [Fact]
    public async Task WhenLeaderAndPendingExists_ShouldCallDispatchEndpoint()
    {
        var itemId = Guid.NewGuid();
        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeItem(itemId)]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.Dispatched);

        // Use PollAndDispatchAsync directly instead of the BackgroundService loop to avoid
        // wall-clock timing flakiness: a loop-based approach that runs for a fixed duration
        // depends on the service starting and firing a tick within a fixed window, which can
        // fail under CI load. PollAndDispatchAsync executes exactly one poll cycle deterministically.
        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);
        await poller.PollAndDispatchAsync(CancellationToken.None);
        poller.Dispose();

        _mockClient.Verify(c => c.DispatchPendingAsync(itemId, It.IsAny<CancellationToken>()),
            Times.AtLeastOnce(), "leader loop must dispatch the pending item");
    }

    [Fact]
    public async Task WhenNotLeader_ShouldNotCallApi()
    {
        // The second leader check proves the first skipped tick ran to completion.
        var secondCheck = new CallSignal(2);
        _mockLeaderGate.SetupGet(g => g.IsLeader).Callback(() => secondCheck.Hit()).Returns(false);

        await BackgroundServiceRunner.RunUntilAsync(CreatePoller(), secondCheck.Reached,
            "the loop must keep checking leadership on every tick");

        _mockClient.Verify(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.Never(), "non-leader must not poll the work item endpoint");
    }

    [Fact]
    public async Task WhenNullGate_ShouldPollUnconditionally()
    {
        // null gate = dev / single-replica mode
        // Set up mock before constructing loop to avoid unconfigured mock on first poll.
        // Runs the BackgroundService loop (not PollAndDispatchAsync) because the gate check lives in ExecuteAsync.
        var polled = new CallSignal();
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Callback(() => polled.Hit())
            .ReturnsAsync([]);

        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            leaderGate: null,
            _mockLogger.Object,
            rateLimitPerSecond: 100,
            interval: TimeSpan.FromMilliseconds(1));

        await BackgroundServiceRunner.RunUntilAsync(poller, polled.Reached, "null gate must not suppress polling");

        _mockClient.Verify(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()),
            Times.AtLeastOnce(), "null gate must not suppress polling");
    }

    // ── Sequential dispatch ───────────────────────────────────────────────

    [Fact]
    public async Task WhenMultiplePendingItems_ShouldDispatchAllSequentially()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeItem(id1), MakeItem(id2), MakeItem(id3)]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.Dispatched);

        // Trigger a single poll cycle directly (not via BackgroundService loop) — deterministic
        // regardless of how long the test host takes to schedule a timer tick.
        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);
        await poller.PollAndDispatchAsync(CancellationToken.None);
        poller.Dispose();

        _mockClient.Verify(c => c.DispatchPendingAsync(id1, It.IsAny<CancellationToken>()),
            Times.Once());
        _mockClient.Verify(c => c.DispatchPendingAsync(id2, It.IsAny<CancellationToken>()),
            Times.Once());
        _mockClient.Verify(c => c.DispatchPendingAsync(id3, It.IsAny<CancellationToken>()),
            Times.Once());
    }

    // ── Per-selector stop-on-409 ──────────────────────────────────────────

    [Fact]
    public async Task WhenPermanentRejection_ShouldStopDispatchingForThatSelectorOnly()
    {
        // Two selectors: "kiro" and "opencode".
        // Item 1: kiro → PermanentRejection (409)
        // Item 2: kiro → should be SKIPPED (same selector blocked)
        // Item 3: opencode → should still be dispatched
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                MakeItem(id1, "kiro"),
                MakeItem(id2, "kiro"),
                MakeItem(id3, "opencode")
            ]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(id1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.PermanentRejection);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(id3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.Dispatched);

        // Trigger a single poll cycle directly (not via BackgroundService loop)
        // so we can make deterministic assertions about call counts.
        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);

        await poller.PollAndDispatchAsync(CancellationToken.None);

        // id1: dispatched (then blocked selector)
        _mockClient.Verify(c => c.DispatchPendingAsync(id1, It.IsAny<CancellationToken>()), Times.Once());
        // id2: same selector "kiro" — must NOT be dispatched
        _mockClient.Verify(c => c.DispatchPendingAsync(id2, It.IsAny<CancellationToken>()), Times.Never());
        // id3: different selector "opencode" — must still be dispatched
        _mockClient.Verify(c => c.DispatchPendingAsync(id3, It.IsAny<CancellationToken>()), Times.Once());

        poller.Dispose();
    }

    // The queue label check: a removed item frees its turn, and a tracker that cannot be read says nothing about the job
    // template. An answer with a reason this loop does not know (an API of a later release) stops nothing either.
    [Theory]
    [InlineData("queue_label_removed")]
    [InlineData("tracker_unavailable")]
    [InlineData("a_reason_of_a_later_release")]
    public async Task WhenTheAnswerNamesNoTemplateOrCredentialToStop_ShouldStartTheNextItemOfTheSameTemplateInTheSameCycle(string reason)
    {
        var removed = Guid.NewGuid();
        var next = Guid.NewGuid();
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeItem(removed, "kiro"), MakeItem(next, "kiro")]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(removed, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DispatchPendingOutcome(DispatchPendingResult.PermanentRejection, reason, "kiro", "kiro", null));
        _mockClient
            .Setup(c => c.DispatchPendingAsync(next, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.Dispatched);
        using var poller = new WorkItemDispatchLoop(_mockClient.Object, null, _mockLogger.Object, rateLimitPerSecond: 100);

        await poller.PollAndDispatchAsync(CancellationToken.None);

        _mockClient.Verify(c => c.DispatchPendingAsync(next, It.IsAny<CancellationToken>()), Times.Once());
    }

    // Spec 057 req 3.5: the all-agents limit ends the cycle — no item of any selector can start — without a warning.
    [Fact]
    public async Task WhenGlobalLimitReached_ShouldEndTheCycleWithoutAWarning()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();

        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeItem(id1, "kiro"), MakeItem(id2, "kiro"), MakeItem(id3, "opencode")]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(id1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.GlobalLimitReached);

        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);

        await poller.PollAndDispatchAsync(CancellationToken.None);

        _mockClient.Verify(c => c.DispatchPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Once(),
            "the first answer ends the cycle: the other selector's item is not tried either");
        _mockLogger.Verify(l => l.Warning(It.IsAny<string>(), It.IsAny<Guid>()), Times.Never());
        _capturedActivities.Should().Contain(a => a.OperationName == "Dispatch.Attempt"
            && (string?)a.GetTagItem("result") == nameof(DispatchPendingResult.GlobalLimitReached));

        poller.Dispose();
    }

    [Fact]
    public async Task WhenTransient503_ShouldAbortCycleAndNotDispatchRemainingItems()
    {
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();

        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeItem(id1), MakeItem(id2)]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(id1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.Transient);

        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);

        await poller.PollAndDispatchAsync(CancellationToken.None);

        // id1 dispatched (transient failure)
        _mockClient.Verify(c => c.DispatchPendingAsync(id1, It.IsAny<CancellationToken>()), Times.Once());
        // id2 must NOT be dispatched — cycle aborted
        _mockClient.Verify(c => c.DispatchPendingAsync(id2, It.IsAny<CancellationToken>()), Times.Never());
        // Verify Warning was logged for the transient failure.
        // Serilog uses generic template overloads; the actual call is ILogger.Warning<Guid>(messageTemplate, workItemId).
        _mockLogger.Verify(
            l => l.Warning(It.IsAny<string>(), It.IsAny<Guid>()),
            Times.AtLeastOnce(), "transient failure should log a warning");

        poller.Dispose();
    }

    // ── Error handling ────────────────────────────────────────────────────

    [Fact]
    public async Task WhenGetPendingThrows_ShouldLogWarningAndNotCrash()
    {
        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("connection refused"));

        // Call PollAndDispatchAsync directly to avoid wall-clock timing flakiness.
        // The BackgroundService loop path is tested by WhenLeaderAndPendingExists_ShouldCallDispatchEndpoint;
        // here we only need to verify the exception-handling branch.
        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);
        await poller.PollAndDispatchAsync(CancellationToken.None);

        // Production code calls _logger.Warning(ex, messageTemplate) — the two-argument
        // Warning(Exception, string) Serilog overload (no template args).
        _mockLogger.Verify(l => l.Warning(It.IsAny<Exception>(), It.IsAny<string>()),
            Times.Once(), "GetPendingAsync failure must log a Warning");
        _mockLogger.Verify(l => l.Error(It.IsAny<Exception>(), It.IsAny<string>()),
            Times.Never(), "GetPendingAsync failure must not log Error");

        poller.Dispose();
    }

    [Fact]
    public async Task WhenDispatchPendingThrows_ShouldLogWarningAndNotCrash()
    {
        var itemId = Guid.NewGuid();
        _mockLeaderGate.SetupGet(g => g.IsLeader).Returns(true);
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([MakeItem(itemId)]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("server error"));

        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);

        await poller.PollAndDispatchAsync(CancellationToken.None);

        // Serilog uses generic template overloads; the actual call is Warning<Guid>(Exception, string, Guid).
        _mockLogger.Verify(l => l.Warning(It.IsAny<Exception>(), It.IsAny<string>(), It.IsAny<Guid>()),
            Times.AtLeastOnce(), "DispatchPendingAsync exception must log a Warning");
    }

    // ── Dispatch.Attempt span emission (issue #2977) ──────────────────────────

    /// <summary>
    /// AC: For each work item dispatched, a Dispatch.Attempt activity is emitted with the
    /// work_item_id, agent_selector, and result tags.
    /// </summary>
    [Fact]
    public async Task PollAndDispatch_WhenItemsDispatched_EmitsDispatchAttemptSpanPerItem()
    {
        var item1 = MakeItem(agentSelector: "kiro,dotnet");
        var item2 = MakeItem(agentSelector: "kiro,python");

        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item1, item2]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.Dispatched);

        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);

        _capturedActivities.Clear();
        await poller.PollAndDispatchAsync(CancellationToken.None);

        // Two items dispatched → two Dispatch.Attempt spans
        var dispatches = _capturedActivities
            .Where(a => a.OperationName == "Dispatch.Attempt")
            .ToList();
        dispatches.Should().HaveCount(2, "one Dispatch.Attempt span per dispatched item");

        // Verify tags on first span
        var span1 = dispatches.First(a => a.GetTagItem("work_item_id")?.ToString() == item1.Id.ToString());
        span1.GetTagItem("work_item_id").Should().Be(item1.Id);
        span1.GetTagItem("agent_selector").Should().Be("kiro,dotnet");
        span1.GetTagItem("result").Should().Be("Dispatched");

        // Verify tags on second span
        var span2 = dispatches.First(a => a.GetTagItem("work_item_id")?.ToString() == item2.Id.ToString());
        span2.GetTagItem("work_item_id").Should().Be(item2.Id);
        span2.GetTagItem("agent_selector").Should().Be("kiro,python");
        span2.GetTagItem("result").Should().Be("Dispatched");
    }

    /// <summary>
    /// AC: When the pending queue is empty (idle tick), no Dispatch.Attempt span is emitted.
    /// Spans appear only for actual work — idle cycles must not produce spans.
    /// </summary>
    [Fact]
    public async Task PollAndDispatch_WhenQueueEmpty_DoesNotEmitDispatchAttemptSpan()
    {
        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<PendingWorkItemDto>());

        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);

        _capturedActivities.Clear();
        await poller.PollAndDispatchAsync(CancellationToken.None);

        _capturedActivities
            .Where(a => a.OperationName == "Dispatch.Attempt")
            .Should().BeEmpty("idle ticks must not emit Dispatch.Attempt spans");
    }

    /// <summary>
    /// AC: A permanent rejection (409) still emits a Dispatch.Attempt span with result=PermanentRejection.
    /// </summary>
    [Fact]
    public async Task PollAndDispatch_WhenPermanentRejection_EmitsDispatchAttemptSpanWithRejectionResult()
    {
        var item = MakeItem(agentSelector: "kiro,dotnet");

        _mockClient
            .Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([item]);
        _mockClient
            .Setup(c => c.DispatchPendingAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(DispatchPendingResult.PermanentRejection);

        var poller = new WorkItemDispatchLoop(
            _mockClient.Object,
            _mockLeaderGate.Object,
            _mockLogger.Object,
            rateLimitPerSecond: 100);

        _capturedActivities.Clear();
        await poller.PollAndDispatchAsync(CancellationToken.None);

        var span = _capturedActivities.FirstOrDefault(a => a.OperationName == "Dispatch.Attempt");
        span.Should().NotBeNull("a Dispatch.Attempt span must be emitted even for permanent rejections");
        span!.GetTagItem("result").Should().Be("PermanentRejection");
    }

    // TODO: Missing test coverage for the Dispatch.Attempt span when DispatchPendingAsync throws an exception
    // (the `catch (Exception ex)` path in WorkItemDispatchLoop.PollAndDispatchAsync). In that path, the span
    // is started but `dispatchActivity?.SetTag("result", ...)` is never reached (break exits before it).
    // Add a test: PollAndDispatch_WhenDispatchThrowsException_SpanIsEmittedWithoutResultTag (or with a
    // "Exception" result tag once the TODO in WorkItemDispatchLoop.cs is resolved).

    // ── Leadership loss mid-cycle ─────────────────────────────────────────

    [Fact]
    public async Task WhenLeadershipLostDuringFirstDispatch_ShouldNotDispatchRemainingItemsAndKeepRunning()
    {
        var first = MakeItem();
        var second = MakeItem();
        var gate = new ScriptedLeaderGate();
        var log = new CaptureSink();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTick = new CallSignal();
        var lostCallToken = CancellationToken.None;

        SetupTwoPendingItemsThenEmpty(first, second, secondTick);
        _mockClient.Setup(c => c.DispatchPendingAsync(first.Id, It.IsAny<CancellationToken>()))
            .Returns((Guid _, CancellationToken ct) =>
            {
                lostCallToken = ct;
                gate.LoseLease();
                lost.TrySetResult();
                return Task.FromException<DispatchPendingOutcome>(new OperationCanceledException("lease lost", ct));
            });

        using var poller = new WorkItemDispatchLoop(
            _mockClient.Object, gate, log.CreateLogger(), rateLimitPerSecond: 100, interval: TimeSpan.FromMilliseconds(1));
        await BackgroundServiceRunner.AssertInterruptedTickKeepsRunningAndRunsAgainAsync(
            poller, gate, lost.Task, secondTick.Reached, log, "tick interrupted",
            () => lostCallToken.IsCancellationRequested.Should().BeTrue(
                "the dispatch call's token must be linked to the leader token"));

        _mockClient.Verify(c => c.DispatchPendingAsync(second.Id, It.IsAny<CancellationToken>()),
            Times.Never(), "no further pending item may be dispatched after leadership is lost");
    }

    [Fact]
    public async Task WhenDispatchCallTimesOut_LogsWarningKeepsRunningAndStopsRemainingItems()
    {
        var first = MakeItem();
        var second = MakeItem();
        var gate = new ScriptedLeaderGate();
        var log = new CaptureSink();
        var timedOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondTick = new CallSignal();
        var timedOutCallToken = CancellationToken.None;

        SetupTwoPendingItemsThenEmpty(first, second, secondTick);
        _mockClient.Setup(c => c.DispatchPendingAsync(first.Id, It.IsAny<CancellationToken>()))
            .Returns((Guid _, CancellationToken ct) =>
            {
                timedOutCallToken = ct;
                timedOut.TrySetResult();
                return Task.FromException<DispatchPendingOutcome>(new TaskCanceledException("The request timed out"));
            });

        using var poller = new WorkItemDispatchLoop(
            _mockClient.Object, gate, log.CreateLogger(), rateLimitPerSecond: 100, interval: TimeSpan.FromMilliseconds(1));
        await poller.StartAsync(CancellationToken.None);
        try
        {
            await BackgroundServiceRunner.WaitForAsync(poller, timedOut.Task, "the first dispatch must run");
            timedOutCallToken.IsCancellationRequested.Should().BeFalse(
                "a call timeout must not be reported as lost leadership");
            await BackgroundServiceRunner.WaitForAsync(poller, secondTick.Reached,
                "a later tick must run after the timed-out dispatch");

            poller.ExecuteTask!.IsCompleted.Should().BeFalse("a call timeout must not end the service");
            _mockClient.Verify(c => c.DispatchPendingAsync(second.Id, It.IsAny<CancellationToken>()),
                Times.Never(), "no further pending item may be dispatched after the timed-out dispatch aborted the cycle");
            await BackgroundServiceRunner.WaitForLogAsync(log,
                e => e.Level == LogEventLevel.Warning && e.MessageTemplate.Text.Contains("unexpected error dispatching"),
                "a call timeout during dispatch must be logged as a warning");
            log.Events.Should().NotContain(e => e.Level == LogEventLevel.Information
                && e.MessageTemplate.Text.Contains("tick interrupted"));
        }
        finally
        {
            await BackgroundServiceRunner.StopServiceAsync(poller);
        }
    }

    [Fact]
    public async Task WhenLeadershipLostAfterFirstDispatch_ShouldNotDispatchRemainingItems()
    {
        var first = MakeItem();
        var second = MakeItem();
        var gate = new ScriptedLeaderGate();
        var log = new CaptureSink();
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        SetupTwoPendingItemsThenEmpty(first, second);
        _mockClient.Setup(c => c.DispatchPendingAsync(first.Id, It.IsAny<CancellationToken>()))
            .Returns((Guid _, CancellationToken _) =>
            {
                gate.LoseLease();
                lost.TrySetResult();
                return Task.FromResult<DispatchPendingOutcome>(DispatchPendingResult.Dispatched);
            });

        using var poller = new WorkItemDispatchLoop(
            _mockClient.Object, gate, log.CreateLogger(), rateLimitPerSecond: 100, interval: TimeSpan.FromMilliseconds(1));
        await poller.StartAsync(CancellationToken.None);
        try
        {
            await BackgroundServiceRunner.WaitForAsync(poller, lost.Task, "the first dispatch must run");
            await BackgroundServiceRunner.WaitForLogAsync(log,
                e => e.Level == LogEventLevel.Information && e.MessageTemplate.Text.Contains("tick interrupted"),
                "the rest of the cycle must stop once leadership is lost");

            _mockClient.Verify(c => c.DispatchPendingAsync(second.Id, It.IsAny<CancellationToken>()),
                Times.Never(), "no further pending item may be dispatched after leadership is lost");
            log.Events.Should().NotContain(e => e.Level >= LogEventLevel.Warning);
        }
        finally
        {
            await BackgroundServiceRunner.StopServiceAsync(poller);
        }
    }

    [Fact]
    public async Task WhenLeadershipLostWhileWaitingForRateLimitPermit_ServiceSurvivesAndLogsInformation()
    {
        var first = MakeItem();
        var second = MakeItem();
        var gate = new ScriptedLeaderGate();
        var log = new CaptureSink();
        var firstDispatched = new CallSignal();
        var secondTick = new CallSignal();

        SetupTwoPendingItemsThenEmpty(first, second, secondTick);
        _mockClient.Setup(c => c.DispatchPendingAsync(first.Id, It.IsAny<CancellationToken>()))
            .Returns((Guid _, CancellationToken _) =>
            {
                firstDispatched.Hit();
                return Task.FromResult<DispatchPendingOutcome>(DispatchPendingResult.Dispatched);
            });

        using var poller = new WorkItemDispatchLoop(
            _mockClient.Object, gate, log.CreateLogger(), rateLimitPerSecond: 1, interval: TimeSpan.FromMilliseconds(5));
        await poller.StartAsync(CancellationToken.None);
        try
        {
            await BackgroundServiceRunner.WaitForAsync(poller, firstDispatched.Reached, "the first dispatch must run");
            await WaitForQueuedRateLimitPermitAsync(poller);
            gate.LoseLease();
            await BackgroundServiceRunner.WaitForLogAsync(log,
                e => e.Level == LogEventLevel.Information && e.MessageTemplate.Text.Contains("tick interrupted"),
                "losing leadership while waiting for a rate-limit permit must be logged as information");

            poller.ExecuteTask!.IsCompleted.Should().BeFalse("losing leadership must not end the service");
            _mockClient.Verify(c => c.DispatchPendingAsync(second.Id, It.IsAny<CancellationToken>()),
                Times.Never(), "the queued item must not be dispatched after leadership is lost");
            log.Events.Should().NotContain(e => e.Level >= LogEventLevel.Warning);

            gate.RegainLease();
            await BackgroundServiceRunner.WaitForAsync(poller, secondTick.Reached,
                "a later tick must run once the replica leads again");
        }
        finally
        {
            await BackgroundServiceRunner.StopServiceAsync(poller);
        }
    }

    [Fact]
    public async Task WhenNullGateAndHostStops_CancelsInFlightPollAndEndsService()
    {
        var log = new CaptureSink();
        var started = new CallSignal();

        _mockClient.Setup(c => c.GetPendingAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((int _, CancellationToken ct) =>
                BackgroundServiceRunner.BlockUntilCancelledAsync<IReadOnlyList<PendingWorkItemDto>>(
                    ct, started, []));

        using var poller = new WorkItemDispatchLoop(
            _mockClient.Object, leaderGate: null, log.CreateLogger(), rateLimitPerSecond: 100, interval: TimeSpan.FromMilliseconds(1));

        await BackgroundServiceRunner.StopHostAsync(poller, started.Reached, log);

        started.Calls.Should().Be(1);
    }

    [Fact]
    public async Task WhenNullGateAndHostStops_WhileWaitingForRateLimitPermit_EndsService()
    {
        var first = MakeItem();
        var second = MakeItem();
        var log = new CaptureSink();
        var firstDispatched = new CallSignal();

        SetupTwoPendingItemsThenEmpty(first, second);
        _mockClient.Setup(c => c.DispatchPendingAsync(first.Id, It.IsAny<CancellationToken>()))
            .Returns((Guid _, CancellationToken _) =>
            {
                firstDispatched.Hit();
                return Task.FromResult<DispatchPendingOutcome>(DispatchPendingResult.Dispatched);
            });

        using var poller = new WorkItemDispatchLoop(
            _mockClient.Object, leaderGate: null, log.CreateLogger(), rateLimitPerSecond: 1, interval: TimeSpan.FromMilliseconds(5));

        await BackgroundServiceRunner.StopHostAsync(poller, log, () => WaitForQueuedRateLimitPermitAsync(poller));

        firstDispatched.Calls.Should().Be(1);
        _mockClient.Verify(c => c.DispatchPendingAsync(second.Id, It.IsAny<CancellationToken>()),
            Times.Never(), "stopping the host while waiting for a permit must not dispatch the queued item");
    }
}
