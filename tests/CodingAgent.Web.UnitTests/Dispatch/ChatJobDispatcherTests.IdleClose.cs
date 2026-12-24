using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using AwesomeAssertions;
using CodingAgent.Orchestration.Dispatch;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Telemetry;
using k8s.Autorest;
using k8s.Models;
using Moq;
using Serilog;

namespace CodingAgent.Web.UnitTests.Dispatch;

/// <summary>
/// The idle close: what happens once a chat session has been idle for too long. These tests drive a real watcher
/// past the idle timeout on the fake clock, with a grace period that has not passed yet.
/// </summary>
public partial class ChatJobDispatcherTests
{
    // The production default. The idle close may only use all of it when the job does not end.
    private const int IdleCloseGraceSeconds = 120;

    // Real time: how long a test waits for work that must finish without the fake clock moving again.
    private static readonly TimeSpan IdleCloseRealTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task IdleClose_JobEndsAfterCancelChat_ClosesTheSessionWithoutWaitingForTheGracePeriod()
    {
        await using var session = await IdleSession.StartAsync(_ => Task.FromResult(CompletedJob()));

        await session.GoIdleAsync();
        await session.WatcherTask.WaitAsync(IdleCloseRealTimeout);

        session.Dispatcher.HasActiveSession(session.AgentId).Should().BeFalse();
        // The chat pod only stops on a CancelChat that names the session ID it was started with.
        session.CancelChatSessionIds.Should().Equal(session.PodSessionId);
        session.VerifyDeletes(Times.Never());
        session.ForceTerminations.Should().Be(0);
        session.SessionOutcomes.Should().Equal("completed");
        session.TerminateOutcomes.Should().Equal("clean");
        session.TerminateSpans[0].GetTagItem("job_name").Should().Be(session.AgentId);
    }

    [Fact]
    public async Task IdleClose_JobStillRunningAtTheFirstRead_ClosesCleanOnTheNextPoll()
    {
        var reads = 0;
        await using var session = await IdleSession.StartAsync(
            _ => Task.FromResult(Interlocked.Increment(ref reads) == 1 ? RunningJob() : CompletedJob()));

        await session.GoIdleAsync();
        await session.Clock.WatcherParkedAsync();
        session.WatcherTask.IsCompleted.Should().BeFalse("the job still runs");
        session.Clock.Advance(DefaultPollInterval);
        await session.WatcherTask.WaitAsync(IdleCloseRealTimeout);

        reads.Should().Be(2);
        session.VerifyDeletes(Times.Never());
        session.SessionOutcomes.Should().Equal("completed");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdleClose_JobIsGone_ClosesCleanWithoutDelete(bool answersNotFound)
    {
        await using var session = await IdleSession.StartAsync(_ => answersNotFound
            ? Task.FromException<V1Job>(JobNotFound())
            : Task.FromResult<V1Job>(null!));

        await session.GoIdleAsync();
        await session.WatcherTask.WaitAsync(IdleCloseRealTimeout);

        session.VerifyDeletes(Times.Never());
        session.SessionOutcomes.Should().Equal("completed");
        session.TerminateOutcomes.Should().Equal("clean");
    }

    [Theory]
    [InlineData(typeof(HttpRequestException))]
    // An HTTP timeout surfaces as a cancellation although nobody cancelled the watcher.
    [InlineData(typeof(OperationCanceledException))]
    public async Task IdleClose_ReadFails_CountsTheJobAsStillRunning(Type failure)
    {
        var reads = 0;
        await using var session = await IdleSession.StartAsync(_ => Interlocked.Increment(ref reads) == 1
            ? Task.FromException<V1Job>((Exception)Activator.CreateInstance(failure)!)
            : Task.FromResult(CompletedJob()));

        await session.GoIdleAsync();
        await session.Clock.WatcherParkedAsync();
        session.WatcherTask.IsCompleted.Should().BeFalse("a failed read says nothing about the job");
        session.Clock.Advance(DefaultPollInterval);
        await session.WatcherTask.WaitAsync(IdleCloseRealTimeout);

        session.VerifyDeletes(Times.Never());
        session.SessionOutcomes.Should().Equal("completed");
        session.TerminateOutcomes.Should().Equal("clean");
    }

    [Fact]
    public async Task IdleClose_JobNeverEnds_ForceDeletesItOnceAfterTheGracePeriod()
    {
        await using var session = await IdleSession.StartAsync(_ => Task.FromResult(RunningJob()));

        await session.GoIdleAsync();
        await session.Clock.WatcherParkedAsync();
        await session.Clock.ElapsePollsAsync(11); // 110s of the 120s grace period

        session.VerifyDeletes(Times.Never());
        session.ForceTerminations.Should().Be(0);

        session.Clock.Advance(DefaultPollInterval); // 120s
        await session.WatcherTask.WaitAsync(IdleCloseRealTimeout);

        session.VerifyDeletes(Times.Once());
        session.ForceTerminations.Should().Be(1);
        session.SessionOutcomes.Should().Equal("force_deleted");
        session.TerminateOutcomes.Should().Equal("force_delete");
    }

    [Fact]
    public async Task IdleClose_GracePeriodEndsBetweenTwoPolls_ForceDeletesAtTheGracePeriod()
    {
        await using var session = await IdleSession.StartAsync(
            _ => Task.FromResult(RunningJob()), gracePeriodSeconds: 15);

        await session.GoIdleAsync();
        await session.Clock.WatcherParkedAsync();
        session.Clock.LastPollDelay.Should().Be(DefaultPollInterval);
        await session.Clock.ElapsePollsAsync(1);
        session.Clock.LastPollDelay.Should().Be(TimeSpan.FromSeconds(5), "only 5s of the grace period are left");
        session.VerifyDeletes(Times.Never());

        session.Clock.Advance(TimeSpan.FromSeconds(5));
        await session.WatcherTask.WaitAsync(IdleCloseRealTimeout);

        session.VerifyDeletes(Times.Once());
    }

    [Fact]
    public async Task IdleClose_ReadsTheJobAtTheWatchersPollInterval()
    {
        // A 12s idle timeout gives a 4s poll interval, unlike the 10s of the default timeout.
        await using var session = await IdleSession.StartAsync(
            _ => Task.FromResult(RunningJob()), idleTimeoutSeconds: 12);

        await session.Clock.WatcherParkedAsync();
        session.Clock.Advance(TimeSpan.FromSeconds(13)); // past the idle timeout
        await session.Clock.WatcherParkedAsync();

        session.CancelChatSessionIds.Should().Equal([session.PodSessionId], "the idle close has started");
        session.Clock.LastPollDelay.Should().Be(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public async Task IdleClose_HostStopsDuringTheWait_EndsTheWaitAndCleansUp()
    {
        await using var session = await IdleSession.StartAsync(_ => Task.FromResult(RunningJob()));

        await session.GoIdleAsync();
        await session.Clock.WatcherParkedAsync();
        session.WatcherTask.IsCompleted.Should().BeFalse("the idle close waits for the job");

        await session.StopHostAsync(); // times out unless cancelling the watcher ends the wait

        session.Dispatcher.HasActiveSession(session.AgentId).Should().BeFalse();
        session.VerifyDeletes(Times.Never());
        session.SessionOutcomes.Should().Equal("shutdown");
        session.TerminateOutcomes.Should().Equal("cancelled");
    }

    [Theory]
    [InlineData(false)]
    // An aborted request does not have to surface as a cancellation.
    [InlineData(true)]
    public async Task IdleClose_HostStopsDuringARead_EndsTheReadAndCleansUp(bool readFailsWithIoError)
    {
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logEvents = new List<Serilog.Events.LogEvent>();
        var logger = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .WriteTo.Sink(new CapturingLogSink(logEvents))
            .CreateLogger();
        await using var session = await IdleSession.StartAsync(
            async ct =>
            {
                readStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.Infinite, ct);
                }
                catch (OperationCanceledException) when (readFailsWithIoError)
                {
                    throw new IOException("request aborted");
                }

                return RunningJob();
            },
            logger: logger);

        await session.GoIdleAsync();
        await readStarted.Task.WaitAsync(IdleCloseRealTimeout);
        session.WatcherTask.IsCompleted.Should().BeFalse("the read is still pending");

        await session.StopHostAsync(); // times out unless cancelling the watcher ends the read

        session.VerifyDeletes(Times.Never());
        session.TerminateOutcomes.Should().Equal("cancelled");
        logEvents.Where(e => e.Level == Serilog.Events.LogEventLevel.Error).Should().BeEmpty();
        // A cancellation propagates; any other failure is logged as a failed read, also while the host stops.
        logEvents
            .Count(e => e.MessageTemplate.Text.Contains("transient ReadJobAsync failure", StringComparison.Ordinal))
            .Should().Be(readFailsWithIoError ? 1 : 0);
    }

    [Fact]
    public async Task IdleClose_ExplicitTerminateGivesUpDuringTheWait_EndsTheWaitAndForceDeletesOnce()
    {
        await using var session = await IdleSession.StartAsync(_ => Task.FromResult(RunningJob()));

        await session.GoIdleAsync();
        await session.Clock.WatcherParkedAsync();
        session.WatcherTask.IsCompleted.Should().BeFalse("the idle close waits for the job");

        using var terminateCts = new CancellationTokenSource();
        var terminate = session.Dispatcher.TerminateChatSessionAsync(
            new AgentId(session.AgentId), terminateCts.Token);
        await terminateCts.CancelAsync();
        await terminate.WaitAsync(IdleCloseRealTimeout);
        await session.WatcherTask.WaitAsync(IdleCloseRealTimeout);

        session.VerifyDeletes(Times.Once());
        session.ForceTerminations.Should().Be(1);
        // One span for each of the two closes.
        session.TerminateOutcomes.Should().BeEquivalentTo("cancelled", "force_delete");
    }

    // ─── Idle close helpers ──────────────────────────────────────────────────

    private static V1Job RunningJob() => new() { Status = new V1JobStatus { Conditions = [] } };

    private static V1Job CompletedJob() => new()
    {
        Status = new V1JobStatus { Conditions = [new V1JobCondition { Type = "Complete", Status = "True" }] }
    };

    private static HttpOperationException JobNotFound()
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.NotFound);
        return new HttpOperationException("Job not found")
        {
            Response = new HttpResponseMessageWrapper(response, "")
        };
    }

    /// <summary>
    /// A dispatched chat session with its own agent selector, so its metrics can be told apart from those of
    /// sessions in parallel tests. The job runs until CancelChat is sent; from then on the test answers the reads.
    /// </summary>
    private sealed class IdleSession : IAsyncDisposable
    {
        private readonly ConcurrentQueue<Activity> _spans = new();
        private readonly ConcurrentQueue<string> _sessionOutcomes = new();
        private readonly ConcurrentQueue<string> _cancelChatSessionIds = new();
        private readonly string _selector = $"dotnet,kiro,idle-{Guid.NewGuid().ToString("N")[..12]}";
        private readonly ActivityListener _spanListener;
        private readonly MeterListener _meterListener;
        private long _forceTerminations;

        private IdleSession()
        {
            _spanListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == PipelineTelemetry.SourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = _spans.Enqueue
            };
            ActivitySource.AddActivityListener(_spanListener);

            // Initialise the instruments before the listener starts: publishing one from inside
            // InstrumentPublished would re-enter it.
            _ = ChatTelemetry.PodForceTerminations;
            var selectorTag = AgentJobSnapshot.SelectorLabelValue(JobTemplateStore.NormalizeLabels(_selector));
            _meterListener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Name is "workdistribution.chat.pod_force_terminations"
                        or "workdistribution.chat.session_duration_seconds")
                        listener.EnableMeasurementEvents(instrument);
                }
            };
            _meterListener.SetMeasurementEventCallback<long>((_, measurement, tags, _) =>
            {
                if (TagValue(tags, "agent_selector") == selectorTag)
                    Interlocked.Add(ref _forceTerminations, measurement);
            });
            _meterListener.SetMeasurementEventCallback<double>((_, _, tags, _) =>
            {
                if (TagValue(tags, "agent_selector") == selectorTag)
                    _sessionOutcomes.Enqueue(TagValue(tags, "outcome")!);
            });
            _meterListener.Start();
        }

        public WatcherClock Clock { get; } = new();
        public Mock<IKubernetesJobClient> JobClient { get; } = CreateJobClientMock();
        public ChatJobDispatcher Dispatcher { get; private set; } = null!;
        public string AgentId { get; private set; } = "";
        public Task WatcherTask { get; private set; } = Task.CompletedTask;
        /// <summary>The <c>AGENT_CHAT_SESSION_ID</c> the pod was started with.</summary>
        public string PodSessionId { get; private set; } = "";

        public IReadOnlyList<string> CancelChatSessionIds => [.. _cancelChatSessionIds];
        public long ForceTerminations => Interlocked.Read(ref _forceTerminations);
        public IReadOnlyList<string> SessionOutcomes => [.. _sessionOutcomes];

        public IReadOnlyList<Activity> TerminateSpans =>
        [
            .. _spans.Where(a => a.OperationName == "Chat.Terminate" && (string?)a.GetTagItem("agent_id") == AgentId)
        ];

        public IReadOnlyList<string?> TerminateOutcomes =>
            [.. TerminateSpans.Select(a => (string?)a.GetTagItem("outcome"))];

        public static async Task<IdleSession> StartAsync(
            Func<CancellationToken, Task<V1Job>> readAfterCancelChat,
            int gracePeriodSeconds = IdleCloseGraceSeconds,
            Serilog.ILogger? logger = null,
            int? idleTimeoutSeconds = null)
        {
            var session = new IdleSession();
            var registry = CreateRegistry();

            session.JobClient
                .Setup(c => c.CreateJobAsync(It.IsAny<V1Job>(), TestNamespace, It.IsAny<CancellationToken>()))
                .Callback<V1Job, string, CancellationToken>((job, _, _) =>
                {
                    session.PodSessionId = job.Spec.Template.Spec.Containers[0].Env
                        .Single(e => e.Name == AgentDefaults.EnvChatSessionId).Value;
                    // Like the real agent, which registers under the session ID from its environment.
                    RegisterChatAgent(registry, job.Metadata.Name, session.PodSessionId);
                })
                .Returns(Task.CompletedTask);
            session.JobClient
                .Setup(c => c.ReadJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()))
                .Returns<string, string, CancellationToken>((_, _, ct) =>
                    session._cancelChatSessionIds.IsEmpty ? Task.FromResult(RunningJob()) : readAfterCancelChat(ct));

            var hubContext = CreateHubContextMock();
            Mock.Get(hubContext.Object.Clients.Client("any"))
                .Setup(c => c.CancelChat(It.IsAny<string>()))
                .Callback<string>(session._cancelChatSessionIds.Enqueue)
                .Returns(Task.CompletedTask);

            var options = CreateOptions(gracePeriod: gracePeriodSeconds);
            options.ChatIdleTimeoutSeconds = idleTimeoutSeconds ?? options.ChatIdleTimeoutSeconds;

            session.Dispatcher = CreateDispatcher(
                jobClient: session.JobClient.Object,
                hubContext: hubContext.Object,
                templateStore: CreateTemplateStoreWithLabels(session._selector),
                registry: registry,
                options: options,
                logger: logger,
                timeProvider: session.Clock);

            session.AgentId = await session.Dispatcher.DispatchChatPodAsync(
                session._selector, null, null, CancellationToken.None);
            // Taken now: the entry, and with it the task, is gone once the session is cleaned up.
            session.WatcherTask = session.Dispatcher.TryGetWatcherTask(session.AgentId)!;
            return session;
        }

        /// <summary>Runs the clock past the idle timeout, so the watcher starts the idle close.</summary>
        public async Task GoIdleAsync()
        {
            await Clock.WatcherParkedAsync();
            await Clock.ElapsePollsAsync(PollsUpToIdleTimeout);
            Clock.Advance(DefaultPollInterval);
        }

        /// <summary>
        /// Stops the dispatcher and waits for the watcher. StopAsync alone shows nothing: it does not wait for a
        /// watcher that has already removed its session, and it cleans up the session of one that does not end.
        /// </summary>
        public async Task StopHostAsync()
        {
            await Dispatcher.StopAsync(CancellationToken.None);
            await WatcherTask.WaitAsync(IdleCloseRealTimeout);
        }

        public void VerifyDeletes(Times times) => JobClient.Verify(
            c => c.DeleteJobAsync(It.IsAny<string>(), TestNamespace, It.IsAny<CancellationToken>()), times);

        public async ValueTask DisposeAsync()
        {
            await Dispatcher.DisposeAsync();
            _spanListener.Dispose();
            _meterListener.Dispose();
        }

        private static string? TagValue(ReadOnlySpan<KeyValuePair<string, object?>> tags, string key)
        {
            foreach (var tag in tags)
            {
                if (tag.Key == key)
                    return tag.Value as string;
            }

            return null;
        }
    }
}
