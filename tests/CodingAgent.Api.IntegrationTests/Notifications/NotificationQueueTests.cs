using System.Diagnostics.Metrics;
using System.Net;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.Notifications;

[Collection(NotificationTelemetryCollection.Name)]
public sealed class NotificationQueueTests
{
    private static NotificationQueue Queue(List<LogEvent> logs)
    {
        var logger = AgentRoutingTestSupport.Logger(logs);
        return new NotificationQueue(new NotificationDeliveryHarness().Service, logger);
    }

    private static NotificationEvent Event(string title = "First") =>
        NotificationTestSupport.RunFailed(issueTitle: title);

    [Fact]
    public void Publish_WhenQueueIsFull_DropsTheNewEvent_CountsQueueFull()
    {
        var logs = new List<LogEvent>();
        var queue = Queue(logs);
        using var metrics = new NotificationMetricCapture();

        for (var i = 0; i < NotificationQueue.Capacity + 1; i++)
            queue.Publish(Event());

        var dropped = metrics.Measurements
            .Should().ContainSingle(m => m.Name == "pipeline.notifications.dropped").Which;
        dropped.Tags["reason"].Should().Be("queue_full");
        dropped.Tags["event"].Should().Be(NotificationEventKinds.RunFailed);
        var warning = logs.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Which;
        warning.RenderMessage().Should().Contain("run.failed");
        warning.RenderMessage().Should().Contain("queue_full");
    }

    [Fact]
    public void StopAndCountUnsent_CountsQueuedEventsAsShutdown_LogsOneWarning()
    {
        var logs = new List<LogEvent>();
        var queue = Queue(logs);
        for (var i = 0; i < 3; i++)
            queue.Publish(Event());
        using var metrics = new NotificationMetricCapture();

        var count = queue.StopAndCountUnsent(null);

        count.Should().Be(3);
        metrics.Measurements
            .Where(m => m.Name == "pipeline.notifications.dropped")
            .Should().HaveCount(3)
            .And.OnlyContain(m => m.Tags["reason"] == "shutdown" && m.Tags["event"] == NotificationEventKinds.RunFailed);
        var warning = logs.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Which;
        warning.Properties["Count"].ToString().Should().Be("3");
        warning.RenderMessage().Should().Contain("3 unsent notifications");
    }

    [Fact]
    public void StopAndCountUnsent_NothingQueued_LogsNothing()
    {
        var logs = new List<LogEvent>();
        var queue = Queue(logs);

        var count = queue.StopAndCountUnsent(null);

        count.Should().Be(0);
        logs.Should().BeEmpty();
    }

    [Fact]
    public void Publish_AfterStop_CountsShutdown()
    {
        var logs = new List<LogEvent>();
        var queue = Queue(logs);
        queue.StopAndCountUnsent(null);
        using var metrics = new NotificationMetricCapture();

        queue.Publish(Event());

        var dropped = metrics.Measurements
            .Should().ContainSingle(m => m.Name == "pipeline.notifications.dropped").Which;
        dropped.Tags["reason"].Should().Be("shutdown");
        logs.Should().ContainSingle(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("shutdown", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ExecuteAsync_DeliversEventsInOrder()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations =
            [
                new GlobalDestinationOptions
                {
                    Name = "ops",
                    Type = NotificationTargets.Teams,
                    Url = NotificationTestSupport.TeamsUrl,
                    Events = [],
                },
            ],
        });
        var time = h.Time;
        var log = h.Log;
        var queue = new NotificationQueue(h.Service, h.Logger);

        await queue.StartAsync(CancellationToken.None);
        try
        {
            queue.Publish(Event("First issue"));
            queue.Publish(Event("Second issue"));
            await FakeTimeDriver.UntilAsync(time, () => log.Requests.Count == 2);

            log.Requests.Should().HaveCount(2);
            log.Requests[0].Body.Should().Contain("Run failed: First issue");
            log.Requests[1].Body.Should().Contain("Run failed: Second issue");
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
            queue.Dispose();
        }
    }

    [Fact]
    public async Task ExecuteAsync_ShutdownDuringDelivery_CountsInFlightEventAsShutdown()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations =
            [
                new GlobalDestinationOptions
                {
                    Name = "ops",
                    Type = NotificationTargets.Teams,
                    Url = NotificationTestSupport.TeamsUrl,
                    Events = [],
                },
            ],
        });
        var time = h.Time;
        var log = h.Log;
        log.Responder = async (_, _, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        };
        var queue = new NotificationQueue(h.Service, h.Logger);
        using var metrics = new NotificationMetricCapture();

        await queue.StartAsync(CancellationToken.None);
        try
        {
            queue.Publish(Event("In flight issue"));
            await FakeTimeDriver.UntilAsync(time, () => log.Requests.Count == 1);

            await queue.StopAsync(CancellationToken.None);
        }
        finally
        {
            queue.Dispose();
        }

        log.Requests.Should().ContainSingle();
        var dropped = metrics.Measurements
            .Should().ContainSingle(m => m.Name == "pipeline.notifications.dropped").Which;
        dropped.Tags["reason"].Should().Be("shutdown");
        dropped.Tags["event"].Should().Be(NotificationEventKinds.RunFailed);
        var warning = h.Logs.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Which;
        warning.Properties["Count"].ToString().Should().Be("1");
        warning.RenderMessage().Should().Contain("1 unsent notifications");
    }
}
