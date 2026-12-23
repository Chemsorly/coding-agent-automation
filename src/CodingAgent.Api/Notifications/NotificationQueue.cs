using System.Threading.Channels;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Api.Notifications;

/// <summary>Spec 059: an in-memory queue per API replica that delivers notifications on one background loop.</summary>
internal sealed class NotificationQueue(NotificationDeliveryService delivery, Serilog.ILogger logger)
    : BackgroundService, INotificationPublisher
{
    internal const int Capacity = 500;

    private readonly Serilog.ILogger _log = logger.ForContext<NotificationQueue>();

    private readonly Channel<NotificationEvent> _queue = Channel.CreateBounded<NotificationEvent>(
        new BoundedChannelOptions(Capacity) { FullMode = BoundedChannelFullMode.Wait, SingleReader = true });

    private volatile bool _stopped;

    public void Publish(NotificationEvent notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        if (_queue.Writer.TryWrite(notification))
            return;
        var reason = _stopped ? "shutdown" : "queue_full";
        PipelineTelemetry.RecordNotificationDropped(notification.Kind, reason);
        _log.Warning("Notification {NotificationEvent} dropped: {DropReason}", notification.Kind, reason);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        NotificationEvent? inFlight = null;
        try
        {
            await foreach (var notification in _queue.Reader.ReadAllAsync(stoppingToken))
            {
                inFlight = notification;
                try
                {
                    await delivery.DeliverAsync(notification, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _log.Warning( // NOSONAR S6667 — the exception text can contain the webhook URL, a secret; only its type is logged
                        "Notification {NotificationEvent} could not be delivered: {ErrorType}",
                        notification.Kind,
                        ex.GetType().Name);
                }
                inFlight = null;
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
        StopAndCountUnsent(inFlight);
    }

    /// <summary>Closes the queue and counts every event not sent (the one being delivered, if any, and the queued ones) as dropped "shutdown".</summary>
    internal int StopAndCountUnsent(NotificationEvent? inFlight)
    {
        _stopped = true;
        _queue.Writer.TryComplete();
        var unsent = new List<NotificationEvent>();
        if (inFlight is not null)
            unsent.Add(inFlight);
        while (_queue.Reader.TryRead(out var queued))
            unsent.Add(queued);
        foreach (var notification in unsent)
            PipelineTelemetry.RecordNotificationDropped(notification.Kind, "shutdown");
        if (unsent.Count > 0)
            _log.Warning("Notification queue stopped with {Count} unsent notifications", unsent.Count);
        return unsent.Count;
    }
}
