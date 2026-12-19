using System.Net;
using System.Text;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.Notifications;

[Collection(NotificationTelemetryCollection.Name)]
public sealed class NotificationSecretLeakTests
{
    [Fact]
    public async Task Delivery_NoSpanTagMetricTagLogEventOrStoredError_ContainsTheWebhookUrlOrToken()
    {
        var projectId = Guid.NewGuid();
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations =
            [
                new GlobalDestinationOptions
                {
                    Name = "ops",
                    Type = NotificationTargets.Discord,
                    Url = NotificationTestSupport.DiscordUrl,
                    Events = [],
                },
            ],
        });
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PipelineProject
            {
                Id = projectId.ToString("D"),
                Name = "frontend",
                Notifications = new ProjectNotifications
                {
                    Destinations =
                    [
                        new NotificationDestination
                        {
                            Id = Guid.NewGuid(),
                            Name = "team",
                            Type = NotificationTargets.Teams,
                            Url = NotificationTestSupport.TeamsUrl,
                            Events = [NotificationEventKinds.RunFailed],
                            Enabled = true,
                        },
                    ],
                },
            });
        var time = h.Time;
        var log = h.Log;
        var logs = h.Logs;
        var statuses = h.Statuses;
        var service = h.Service;
        log.Responder = (request, _, _) =>
        {
            if (request.RequestUri!.Host == "discord.com")
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent(
                        "{\"message\": \"Unknown Webhook\", \"code\": 10015}", Encoding.UTF8, "application/json"),
                });
            }
            throw new HttpRequestException("Connection refused (" + request.RequestUri + ")");
        };

        using var metrics = new NotificationMetricCapture();
        using var spans = new NotificationSpanCapture();
        await FakeTimeDriver.RunAsync(
            time,
            service.DeliverAsync(NotificationTestSupport.RunFailed(projectId), CancellationToken.None));

        var captured = new List<string>();
        foreach (var span in spans.Spans)
        {
            foreach (var tag in span.TagObjects)
                captured.Add(tag.Value?.ToString() ?? "");
            foreach (var tag in span.Tags)
                captured.Add(tag.Value ?? "");
            captured.Add(span.StatusDescription ?? "");
        }
        foreach (var measurement in metrics.Measurements)
        {
            foreach (var value in measurement.Tags.Values)
                captured.Add(value ?? "");
        }
        foreach (var logEvent in logs)
        {
            captured.Add(logEvent.RenderMessage());
            foreach (var property in logEvent.Properties.Values)
                captured.Add(property.ToString());
            captured.Add(logEvent.Exception?.ToString() ?? "");
        }
        foreach (var stored in statuses.Upserts)
            captured.Add(stored.ToString());

        string[] forbidden = [NotificationTestSupport.DiscordToken, NotificationTestSupport.TeamsSecret, "/webhooks/", "powerautomate"];
        captured.Any(text => forbidden.Any(secret => text.Contains(secret, StringComparison.OrdinalIgnoreCase)))
            .Should().BeFalse();

        log.Requests.Should().HaveCountGreaterThanOrEqualTo(2);
        log.Requests.Any(r => r.Uri.ToString().Contains(NotificationTestSupport.DiscordToken, StringComparison.Ordinal))
            .Should().BeTrue();
        log.Requests.Any(r => r.Uri.ToString().Contains(NotificationTestSupport.TeamsSecret, StringComparison.Ordinal))
            .Should().BeTrue();

        spans.Spans.Should().NotBeEmpty();
        metrics.Measurements.Should().NotBeEmpty();
        logs.Should().NotBeEmpty();
        statuses.Upserts.Should().NotBeEmpty();
    }
}
