using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Reflection;
using AwesomeAssertions;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Infrastructure.UnitTests.Telemetry;

/// <summary>
/// Pins the names, units and tag keys of the spec 059 notification instruments and span attributes. Dashboards and
/// docs/observability.md use these names (spec 059 requirements 10.1, 10.2): a rename must fail here first.
/// </summary>
[Collection("Metrics")]
public sealed class NotificationTelemetryTests : IDisposable
{
    // Other [Collection("Metrics")] classes may record on the same static meter in parallel: assert with Contain().
    private readonly ConcurrentBag<(string Instrument, string TagKeys, string TagValues)> _recordings = [];
    private readonly MeterListener _listener = new();

    public NotificationTelemetryTests()
    {
        _listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == PipelineTelemetry.SourceName
                && instrument.Name.StartsWith("pipeline.notifications.", StringComparison.Ordinal))
                l.EnableMeasurementEvents(instrument);
        };
        _listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            var pairs = tags.ToArray().OrderBy(t => t.Key, StringComparer.Ordinal).ToList();
            _recordings.Add((instrument.Name,
                string.Join(",", pairs.Select(t => t.Key)),
                string.Join(",", pairs.Select(t => t.Value?.ToString() ?? ""))));
        });
        // Start() before any act, so InstrumentPublished fires for the existing static instruments.
        _listener.Start();
    }

    public void Dispose() { _listener.Dispose(); GC.SuppressFinalize(this); }

    [Fact]
    public void NotificationDeliveries_HasPinnedNameUnitAndMeter()
    {
        PipelineTelemetry.NotificationDeliveries.Name.Should().Be("pipeline.notifications.deliveries");
        PipelineTelemetry.NotificationDeliveries.Unit.Should().Be("{delivery}");
        PipelineTelemetry.NotificationDeliveries.Meter.Name.Should().Be("CodingAgent.Pipeline");
    }

    [Fact]
    public void NotificationsDropped_HasPinnedNameUnitAndMeter()
    {
        PipelineTelemetry.NotificationsDropped.Name.Should().Be("pipeline.notifications.dropped");
        PipelineTelemetry.NotificationsDropped.Unit.Should().Be("{event}");
        PipelineTelemetry.NotificationsDropped.Meter.Name.Should().Be("CodingAgent.Pipeline");
    }

    [Fact]
    public void RecordNotificationDelivery_EmitsExactlyEventTargetScopeAndOutcome()
    {
        PipelineTelemetry.RecordNotificationDelivery("credential.resumed", "teams", "global", "rate_limited");

        _recordings.Should().Contain(("pipeline.notifications.deliveries", "event,outcome,scope,target",
            "credential.resumed,rate_limited,global,teams"));
    }

    [Fact]
    public void RecordNotificationDropped_EmitsExactlyEventAndReason()
    {
        PipelineTelemetry.RecordNotificationDropped("plan.ready", "shutdown");

        _recordings.Should().Contain(("pipeline.notifications.dropped", "event,reason", "plan.ready,shutdown"));
    }

    [Fact]
    public void NotificationAttributes_ContainThePinnedSpanAttributeNames()
    {
        var names = typeof(PipelineTelemetry.NotificationAttributes)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        names.Should().Contain(["notification.event", "notification.target", "notification.scope",
            "notification.destination", "notification.outcome", "notification.attempts"]);
    }
}
