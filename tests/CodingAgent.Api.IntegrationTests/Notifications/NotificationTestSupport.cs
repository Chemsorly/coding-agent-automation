using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Http;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.Notifications;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class NotificationTelemetryCollection
{
    public const string Name = "NotificationTelemetryCollection";
}

internal sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name)
    {
        if (name != ApiNotificationServiceExtensions.HttpClientName)
            throw new InvalidOperationException($"Unexpected notification HttpClient name '{name}'.");
        return new(handler, disposeHandler: false);
    }
}

/// <summary>
/// Fake clock that knows its pending timers, so a test can jump exactly to the next one. A timer is listed only
/// once it is armed and until it fires or is disposed.
/// </summary>
internal sealed class TimerTrackingTimeProvider(DateTimeOffset start) : FakeTimeProvider(start)
{
    private static readonly TimeSpan SmallestStep = TimeSpan.FromMilliseconds(1);
    private readonly object _gate = new();
    private readonly List<TrackedTimer> _pending = [];

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        ArgumentNullException.ThrowIfNull(callback);
        TrackedTimer? timer = null;
        var inner = base.CreateTimer(
            s =>
            {
                timer!.Untrack();
                callback(s);
            },
            state,
            Timeout.InfiniteTimeSpan, // armed by Change below, once the callback can reach the tracked timer
            Timeout.InfiniteTimeSpan);
        timer = new TrackedTimer(this, inner);
        timer.Change(dueTime, period);
        return timer;
    }

    /// <summary>
    /// Moves the clock to the moment the next pending timer is due and fires it. Returns false, with the clock
    /// unchanged, when no timer (created with a wait below <paramref name="shorterThan"/>, if given) is pending.
    /// </summary>
    public bool AdvanceToNextTimer(TimeSpan? shorterThan = null)
    {
        DateTimeOffset? next;
        lock (_gate)
        {
            next = _pending
                .Where(t => shorterThan is null || t.Wait < shorterThan)
                .Min(t => (DateTimeOffset?)t.DueAt);
        }
        if (next is null)
            return false;

        // The minimum step covers a timer armed on another thread while the clock moved: it can be listed a bit early.
        var step = next.Value - GetUtcNow();
        Advance(step > SmallestStep ? step : SmallestStep);
        return true;
    }

    private sealed class TrackedTimer(TimerTrackingTimeProvider clock, ITimer inner) : ITimer
    {
        private bool _armed;

        public TimeSpan Wait { get; private set; }
        public DateTimeOffset DueAt { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Untrack();
            lock (clock._gate)
            {
                Wait = dueTime;
                DueAt = clock.GetUtcNow() + dueTime;
                _armed = dueTime != Timeout.InfiniteTimeSpan;
            }
            var changed = inner.Change(dueTime, period);
            lock (clock._gate)
            {
                if (_armed) // false when it already fired inside inner.Change
                    clock._pending.Add(this);
            }
            return changed;
        }

        public void Untrack()
        {
            lock (clock._gate)
            {
                _armed = false;
                clock._pending.Remove(this);
            }
        }

        public void Dispose()
        {
            Untrack();
            inner.Dispose();
        }

        public ValueTask DisposeAsync()
        {
            Untrack();
            return inner.DisposeAsync();
        }
    }
}

/// <summary>
/// Runs code that waits on a <see cref="TimerTrackingTimeProvider"/>. The clock moves only when that code waits on a
/// timer, and then exactly to its due time, so request times do not depend on how fast the test host is.
/// A request timeout is never elapsed here: a pending one only shows that a request is running, not that it hangs.
/// A test about the timeout elapses it itself with <see cref="TimerTrackingTimeProvider.AdvanceToNextTimer"/>.
/// </summary>
internal static class FakeTimeDriver
{
    /// <summary>Real time; only a hang detector.</summary>
    private static readonly TimeSpan HangLimit = TimeSpan.FromSeconds(30);

    public static async Task<T> RunAsync<T>(TimerTrackingTimeProvider time, Task<T> task)
    {
        await UntilAsync(time, () => task.IsCompleted);
        return await task;
    }

    public static async Task RunAsync(TimerTrackingTimeProvider time, Task task)
    {
        await UntilAsync(time, () => task.IsCompleted);
        await task;
    }

    public static async Task UntilAsync(TimerTrackingTimeProvider time, Func<bool> condition)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.Elapsed > HangLimit)
                throw new TimeoutException($"Not done after {HangLimit.TotalSeconds} s; the fake clock is at {time.GetUtcNow():O}.");
            if (!time.AdvanceToNextTimer(shorterThan: NotificationSender.RequestTimeout))
                await Task.Delay(1); // the code under test is still running on another thread
        }
    }
}

internal static class NotificationTestSupport
{
    public const string DiscordUrl = "https://discord.com/api/webhooks/123456789012345678/CANARYTOKEN-d1sc0rd_x9";
    public const string TeamsUrl = "https://prod-00.westeurope.environment.api.powerplatform.com:443/powerautomate/automations/direct/workflows/0a1b2c3d/triggers/manual/paths/invoke?api-version=1&sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=CANARYSIG123";
    public const string DiscordToken = "CANARYTOKEN-d1sc0rd_x9";
    public const string TeamsSecret = "CANARYSIG123";

    public static NotificationEvent RunFailed(Guid? projectId = null, string issueTitle = "Add dark mode toggle", string? cockpitPath = "/runs/1f0c2b9e-0000-4000-8000-000000000001", Guid? triageId = null, string? runId = "run-1", string? credential = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["event"] = "Run failed",
            ["project"] = "frontend",
            ["time"] = "2026-12-16 13:52 UTC",
            ["issue.title"] = issueTitle,
            ["issue.id"] = "acme/frontend#812",
            ["issue.url"] = "https://github.com/acme/frontend/issues/812",
            ["run.type"] = "Implementation",
            ["run.outcome"] = "Draft PR",
            ["run.url"] = "",
            ["pr.url"] = "https://github.com/acme/frontend/pull/813",
            ["failure"] = "Quality gates failed after 3 attempts",
            ["agent"] = "opencode",
            ["model"] = "deepseek",
        };
        return new NotificationEvent
        {
            Kind = NotificationEventKinds.RunFailed,
            ProjectId = projectId,
            Values = values,
            CockpitPath = cockpitPath,
            OccurredAt = new DateTimeOffset(2026, 12, 16, 13, 52, 0, TimeSpan.Zero),
            RunId = runId,
            TriageId = triageId,
            Credential = credential,
        };
    }

    public static NotificationEvent CredentialPaused(Guid? projectId = null)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["event"] = "Credential paused",
            ["project"] = "",
            ["time"] = "2026-12-16 13:52 UTC",
            ["credential"] = "claude-subscription",
            ["reason"] = "quota used up",
            ["source"] = "auto",
            ["until"] = "2026-12-16 18:00 UTC",
            ["detail"] = "You have reached your usage limit.",
        };
        return new NotificationEvent
        {
            Kind = NotificationEventKinds.CredentialPaused,
            ProjectId = projectId,
            Values = values,
            CockpitPath = "/settings?section=agent-credentials",
            OccurredAt = new DateTimeOffset(2026, 12, 16, 13, 52, 0, TimeSpan.Zero),
            Credential = "claude-subscription",
        };
    }
}

internal sealed class NotificationMetricCapture : IDisposable
{
    private readonly MeterListener _listener = new();

    public NotificationMetricCapture()
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == PipelineTelemetry.SourceName
                && instrument.Name.StartsWith("pipeline.notifications.", StringComparison.Ordinal))
                listener.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            lock (Measurements)
            {
                Measurements.Add((
                    instrument.Name,
                    tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString())));
            }
        });
        _listener.Start();
    }

    public List<(string Name, Dictionary<string, string?> Tags)> Measurements { get; } = [];

    public void Dispose()
    {
        _listener.Dispose();
        GC.SuppressFinalize(this);
    }
}

internal sealed class NotificationSpanCapture : IDisposable
{
    private readonly ActivityListener _listener;

    public NotificationSpanCapture()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == PipelineTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (activity.OperationName == "Notification.Deliver")
                {
                    lock (Spans)
                        Spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public List<Activity> Spans { get; } = [];

    public void Dispose()
    {
        _listener.Dispose();
        GC.SuppressFinalize(this);
    }
}

internal sealed class TestTemplateStore : INotificationTemplateStore
{
    public Dictionary<string, NotificationTemplate> Templates { get; set; } = new(StringComparer.Ordinal);
    public int GetCalls { get; private set; }
    public bool ThrowOnGet { get; set; }
    public bool ThrowOnSave { get; set; }

    public Task<IReadOnlyDictionary<string, NotificationTemplate>> GetAsync(CancellationToken ct)
    {
        GetCalls++;
        if (ThrowOnGet)
            throw new InvalidOperationException("template store unavailable");
        return Task.FromResult<IReadOnlyDictionary<string, NotificationTemplate>>(
            new Dictionary<string, NotificationTemplate>(Templates, StringComparer.Ordinal));
    }

    public Task SaveAsync(IReadOnlyDictionary<string, NotificationTemplate> templates, CancellationToken ct)
    {
        if (ThrowOnSave)
            throw new InvalidOperationException("template store unavailable");
        Templates = new Dictionary<string, NotificationTemplate>(templates, StringComparer.Ordinal);
        return Task.CompletedTask;
    }
}

internal sealed class RecordingStatusStore : INotificationDeliveryStatusStore
{
    public List<NotificationDeliveryResult> Upserts { get; } = [];
    public bool ThrowOnUpsert { get; set; }

    public Task UpsertAsync(NotificationDeliveryResult result, CancellationToken ct)
    {
        if (ThrowOnUpsert)
            throw new InvalidOperationException("status store unavailable");
        Upserts.Add(result);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<NotificationDeliveryRecord>> GetAsync(
        IReadOnlyCollection<string> destinationKeys, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<NotificationDeliveryRecord>>([]);
}

internal sealed class NotificationDeliveryHarness
{
    public NotificationDeliveryHarness(NotificationOptions? options = null)
    {
        Time = new TimerTrackingTimeProvider(new DateTimeOffset(2026, 12, 16, 13, 52, 0, TimeSpan.Zero));
        Log = new NotificationRequestLog(Time);
        Logger = AgentRoutingTestSupport.Logger(Logs);
        var globals = new GlobalNotificationDestinations(options ?? new NotificationOptions(), Logger);
        var sender = new NotificationSender(
            new SingleClientFactory(new RecordingNotificationHandler(Log)),
            Time,
            (_, _) => TimeSpan.FromMilliseconds(50));
        Service = new NotificationDeliveryService(globals, Projects.Object, Templates, Statuses, sender, Time, Logger);
    }

    public TimerTrackingTimeProvider Time { get; }
    public NotificationRequestLog Log { get; }
    public Serilog.ILogger Logger { get; }
    public TestTemplateStore Templates { get; } = new();
    public RecordingStatusStore Statuses { get; } = new();
    public List<LogEvent> Logs { get; } = [];
    public Mock<IProjectStore> Projects { get; } = new();
    public NotificationDeliveryService Service { get; }

    public Task DeliverAsync(NotificationEvent notification) =>
        FakeTimeDriver.RunAsync(Time, Service.DeliverAsync(notification, CancellationToken.None));

    public Task<NotificationSendResult> SendTestAsync(
        NotificationDestination destination,
        string scope,
        Guid? projectId,
        string sentBy = "alice") =>
        FakeTimeDriver.RunAsync(
            Time,
            Service.SendTestAsync(destination, scope, projectId, sentBy, CancellationToken.None));
}
