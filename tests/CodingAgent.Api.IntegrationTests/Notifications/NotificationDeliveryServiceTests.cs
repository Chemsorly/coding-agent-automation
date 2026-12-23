using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Models.Notifications;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Web.TestUtilities;
using Microsoft.Extensions.Time.Testing;
using Moq;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.Notifications;

[Collection(NotificationTelemetryCollection.Name)]
public sealed class NotificationDeliveryServiceTests
{
    private static readonly DateTimeOffset FixedTime = new(2026, 12, 16, 13, 52, 0, TimeSpan.Zero);

    private static GlobalDestinationOptions GlobalEntry(string name, string type, string url, params string[] events) => new()
    {
        Name = name,
        Type = type,
        Url = url,
        Events = [.. events],
    };

    private static NotificationDestination ProjectDestination(
        string name,
        string type,
        string url,
        bool enabled = true,
        params string[] events) => new()
        {
            Id = Guid.NewGuid(),
            Name = name,
            Type = type,
            Url = url,
            Host = "",
            Events = [.. events],
            Enabled = enabled,
        };

    private static PipelineProject Project(Guid id, ProjectNotifications notifications) => new()
    {
        Id = id.ToString("D"),
        Name = "frontend",
        Notifications = notifications,
    };

    private static HttpResponseMessage TextResponse(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task DeliverAsync_ProjectEvent_GoesToMatchingGlobalAndProjectDestinations()
    {
        var projectId = Guid.NewGuid();
        var projectDestination = ProjectDestination("proj-yes", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl, events: [NotificationEventKinds.RunFailed]);
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations =
            [
                GlobalEntry("all", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl),
                GlobalEntry("cred", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl, NotificationEventKinds.CredentialPaused),
            ],
        });
        var notifications = new ProjectNotifications
        {
            Destinations =
            [
                projectDestination,
                ProjectDestination("proj-off", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, enabled: false, events: [NotificationEventKinds.RunFailed]),
                ProjectDestination("proj-pr", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl, events: [NotificationEventKinds.RunPrReady]),
            ],
        };
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Project(projectId, notifications));

        await h.DeliverAsync(NotificationTestSupport.RunFailed(projectId));

        h.Log.Requests.Should().HaveCount(2);
        h.Statuses.Upserts.Select(u => u.Key).Should().Equal(
            NotificationDeliveryKeys.Global("all"),
            NotificationDeliveryKeys.Project(projectId, projectDestination.Id));
    }

    [Fact]
    public async Task DeliverAsync_CredentialEvent_GoesOnlyToGlobalDestinations()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("cred", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl, NotificationEventKinds.CredentialPaused)],
        });
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("must not read the project"));

        await h.DeliverAsync(NotificationTestSupport.CredentialPaused(Guid.NewGuid()));

        h.Log.Requests.Should().ContainSingle();
        h.Statuses.Upserts.Should().ContainSingle(r => r.Key == NotificationDeliveryKeys.Global("cred"));
        h.Projects.Verify(
            p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task DeliverAsync_UnknownProject_GoesOnlyToGlobal()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("all", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineProject?)null);

        await h.DeliverAsync(NotificationTestSupport.RunFailed(Guid.NewGuid()));

        h.Log.Requests.Should().ContainSingle();
        h.Statuses.Upserts.Should().ContainSingle(r => r.Key == NotificationDeliveryKeys.Global("all"));
    }

    [Fact]
    public async Task DeliverAsync_ProjectReadThrows_StillGoesToGlobal()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("all", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("project store unavailable"));

        await h.DeliverAsync(NotificationTestSupport.RunFailed(Guid.NewGuid()));

        h.Log.Requests.Should().ContainSingle();
        h.Statuses.Upserts.Should().ContainSingle(r => r.Key == NotificationDeliveryKeys.Global("all"));
        h.Logs.Should().Contain(e => e.Level == LogEventLevel.Warning && e.Exception is InvalidOperationException
            && e.RenderMessage().Contains("could not be read; only global destinations get it", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeliverAsync_ProjectDestinationUsesProjectOverride_GlobalDestinationUsesGlobalOverride()
    {
        var projectId = Guid.NewGuid();
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("glob", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl)],
        });
        h.Templates.Templates[NotificationEventKinds.RunFailed] =
            new NotificationTemplate("Global override: {{issue.title}}", "global body");
        var projectDestination = ProjectDestination("proj", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl, events: [NotificationEventKinds.RunFailed]);
        var notifications = new ProjectNotifications
        {
            Destinations = [projectDestination],
            Templates = new Dictionary<string, NotificationTemplate>(StringComparer.Ordinal)
            {
                [NotificationEventKinds.RunFailed] = new("Project override: {{issue.title}}", "project body"),
            },
        };
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Project(projectId, notifications));

        await h.DeliverAsync(NotificationTestSupport.RunFailed(projectId));

        h.Log.Requests.Should().HaveCount(2);
        var globalRequest = h.Log.Requests.Single(r => r.Uri.Host == "discord.com");
        globalRequest.Body.Should().Contain("Global override: Add dark mode toggle");
        var projectRequest = h.Log.Requests.Single(r => r.Uri.Host.Contains("powerplatform.com", StringComparison.Ordinal));
        projectRequest.Body.Should().Contain("Project override: Add dark mode toggle");
    }

    [Fact]
    public async Task DeliverAsync_NoOverrides_UsesBuiltInDefault()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });

        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        var request = h.Log.Requests.Should().ContainSingle().Subject;
        request.Body.Should().Contain("Run failed: Add dark mode toggle");
    }

    [Fact]
    public async Task DeliverAsync_GlobalTemplatesAreCachedFor30Seconds()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });

        await h.DeliverAsync(NotificationTestSupport.RunFailed());
        await h.DeliverAsync(NotificationTestSupport.RunFailed());
        h.Templates.GetCalls.Should().Be(1);

        h.Time.Advance(NotificationDeliveryService.TemplateCacheDuration);
        await h.DeliverAsync(NotificationTestSupport.RunFailed());
        h.Templates.GetCalls.Should().Be(2);
    }

    [Fact]
    public async Task DeliverAsync_InvalidateTemplateCache_ReadsAgain()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });

        await h.DeliverAsync(NotificationTestSupport.RunFailed());
        h.Templates.GetCalls.Should().Be(1);

        h.Service.InvalidateTemplateCache();
        await h.DeliverAsync(NotificationTestSupport.RunFailed());
        h.Templates.GetCalls.Should().Be(2);
    }

    [Fact]
    public async Task DeliverAsync_WithPublicUrl_RunUrlValueAndOpenRunLink()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            PublicUrl = "https://caa.example.com/",
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Templates.Templates[NotificationEventKinds.RunFailed] =
            new NotificationTemplate("Run failed: {{issue.title}}", "Run: {{run.url}}");

        await h.DeliverAsync(NotificationTestSupport.RunFailed(cockpitPath: "/runs/123"));

        var request = h.Log.Requests.Should().ContainSingle().Subject;
        var root = JsonNode.Parse(request.Body)!;
        var card = root["attachments"]![0]!["content"]!;
        card["body"]![1]!["inlines"]![0]!["text"]!.GetValue<string>().Should().Be("Run: https://caa.example.com/runs/123");
        var actions = card["actions"]!.AsArray();
        actions.Any(a => a!["title"]!.GetValue<string>() == "Open run"
            && a["url"]!.GetValue<string>() == "https://caa.example.com/runs/123").Should().BeTrue();
    }

    [Fact]
    public async Task DeliverAsync_WithoutPublicUrl_NoOpenRunLink()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });

        await h.DeliverAsync(NotificationTestSupport.RunFailed(cockpitPath: "/runs/123"));

        var request = h.Log.Requests.Should().ContainSingle().Subject;
        var root = JsonNode.Parse(request.Body)!;
        var actions = root["attachments"]![0]!["content"]!["actions"]!.AsArray();
        actions.Any(a => a!["title"]!.GetValue<string>() == "Open run").Should().BeFalse();
        actions.Should().HaveCount(2);
    }

    [Fact]
    public async Task DeliverAsync_DiscordPostsToCanonicalUrlWithWait()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl)],
        });

        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        var request = h.Log.Requests.Should().ContainSingle().Subject;
        request.Uri.ToString().Should().Be(
            "https://discord.com/api/v10/webhooks/123456789012345678/CANARYTOKEN-d1sc0rd_x9?wait=true");
    }

    [Fact]
    public async Task DeliverAsync_RecordsMetricSpanLogAndLastDelivery()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl)],
        });
        h.Log.Responder = (_, _, _) => Task.FromResult(
            TextResponse(HttpStatusCode.NotFound, "{\"message\": \"Unknown Webhook\", \"code\": 10015}"));
        using var metrics = new NotificationMetricCapture();
        using var spans = new NotificationSpanCapture();

        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        var measurement = metrics.Measurements
            .Should().ContainSingle(m => m.Name == "pipeline.notifications.deliveries").Which;
        measurement.Tags["event"].Should().Be(NotificationEventKinds.RunFailed);
        measurement.Tags["target"].Should().Be(NotificationTargets.Discord);
        measurement.Tags["scope"].Should().Be(NotificationScopes.Global);
        measurement.Tags["outcome"].Should().Be(NotificationOutcomes.Rejected);

        var span = spans.Spans.Should().ContainSingle().Subject;
        span.GetTagItem(PipelineTelemetry.NotificationAttributes.Event).Should().Be(NotificationEventKinds.RunFailed);
        span.GetTagItem(PipelineTelemetry.NotificationAttributes.Target).Should().Be(NotificationTargets.Discord);
        span.GetTagItem(PipelineTelemetry.NotificationAttributes.Scope).Should().Be(NotificationScopes.Global);
        span.GetTagItem(PipelineTelemetry.NotificationAttributes.Destination).Should().Be("ops");
        span.GetTagItem(PipelineTelemetry.NotificationAttributes.Outcome).Should().Be(NotificationOutcomes.Rejected);
        span.GetTagItem(PipelineTelemetry.NotificationAttributes.Attempts).Should().Be(1);
        span.GetTagItem("http.response.status_code").Should().Be(404);
        span.Status.Should().Be(ActivityStatusCode.Error);
        span.StatusDescription.Should().Be(NotificationOutcomes.Rejected);

        var warning = h.Logs.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Which;
        warning.Properties["NotificationOutcome"].ToString().Should().Be("\"rejected\"");
        warning.RenderMessage().Should().Contain("ops");
        warning.RenderMessage().Should().Contain("webhook deleted");

        var upsert = h.Statuses.Upserts.Should().ContainSingle().Subject;
        upsert.Key.Should().Be(NotificationDeliveryKeys.Global("ops"));
        upsert.Outcome.Should().Be(NotificationOutcomes.Rejected);
        upsert.StatusCode.Should().Be(404);
        upsert.Error.Should().Be("webhook deleted");
    }

    [Fact]
    public async Task DeliverAsync_Delivered_LogsOneInformationWithTheOutcome()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });

        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        var information = h.Logs.Should().ContainSingle(e => e.Level == LogEventLevel.Information).Which;
        information.Properties["NotificationOutcome"].ToString().Should().Be("\"delivered\"");
        information.Properties["Attempts"].ToString().Should().Be("1");
        information.RenderMessage().Should().Contain("delivered");
    }

    [Fact]
    public async Task DeliverAsync_StatusStoreThrows_NextDestinationStillSent()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations =
            [
                GlobalEntry("ops", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl),
                GlobalEntry("oncall", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl),
            ],
        });
        h.Statuses.ThrowOnUpsert = true;

        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        h.Log.Requests.Should().HaveCount(2);
        h.Statuses.Upserts.Should().BeEmpty();
        h.Logs.Should().Contain(e => e.Level == LogEventLevel.Warning && e.Exception is InvalidOperationException
            && e.RenderMessage().Contains("could not be stored", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SendTestAsync_SendsOnceWithTestEvent()
    {
        var h = new NotificationDeliveryHarness();
        h.Log.Status = HttpStatusCode.InternalServerError;
        var destination = ProjectDestination("ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl);
        using var metrics = new NotificationMetricCapture();

        var result = await h.SendTestAsync(destination, NotificationScopes.Global, null);

        result.Outcome.Should().Be(NotificationOutcomes.Failed);
        result.StatusCode.Should().Be(500);
        result.Attempts.Should().Be(1);
        h.Log.Requests.Should().ContainSingle();
        var measurement = metrics.Measurements
            .Should().ContainSingle(m => m.Name == "pipeline.notifications.deliveries").Which;
        measurement.Tags["event"].Should().Be(NotificationEventKinds.Test);
    }

    [Fact]
    public async Task SendTestAsync_GlobalDestination_StoresTheRowUnderItsGlobalKey()
    {
        var h = new NotificationDeliveryHarness();
        var destination = ProjectDestination("ops", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl);

        var result = await h.SendTestAsync(destination, NotificationScopes.Global, null);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        h.Log.Requests.Should().ContainSingle();
        h.Statuses.Upserts.Should().ContainSingle(r => r.Key == NotificationDeliveryKeys.Global("ops"));
    }

    [Fact]
    public async Task SendTestAsync_UnsavedProjectDestination_StoresNoRow()
    {
        var h = new NotificationDeliveryHarness();
        var destination = ProjectDestination("draft", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl);
        destination = destination with { Id = Guid.Empty };

        var result = await h.SendTestAsync(destination, NotificationScopes.Project, Guid.NewGuid());

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        h.Log.Requests.Should().ContainSingle();
        h.Statuses.Upserts.Should().BeEmpty();
    }

    [Fact]
    public async Task SendTestAsync_InvalidUrl_ReturnsRejectedWithoutSending()
    {
        var h = new NotificationDeliveryHarness();
        var destination = ProjectDestination("bad", NotificationTargets.Teams, "not-a-url");
        using var metrics = new NotificationMetricCapture();

        var result = await h.SendTestAsync(destination, NotificationScopes.Global, null);

        result.Outcome.Should().Be(NotificationOutcomes.Rejected);
        result.StatusCode.Should().BeNull();
        result.Attempts.Should().Be(0);
        result.Error.Should().Be(NotificationUrlRules.Check(NotificationTargets.Teams, "not-a-url").Error);
        h.Log.Requests.Should().BeEmpty();
        h.Statuses.Upserts.Should().BeEmpty();
        metrics.Measurements.Where(m => m.Name == "pipeline.notifications.deliveries").Should().BeEmpty();
    }

    [Fact]
    public async Task DeliverAsync_TemplateStoreThrows_LogsWarningAndUsesBuiltInWithoutCaching()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Templates.ThrowOnGet = true;

        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        h.Templates.GetCalls.Should().Be(1);
        h.Logs.Should().Contain(e => e.Level == LogEventLevel.Warning && e.Exception is InvalidOperationException
            && e.RenderMessage().Contains("Notification templates could not be read; the built-in templates are used", StringComparison.Ordinal));
        h.Log.Requests[0].Body.Should().Contain("Run failed: Add dark mode toggle");

        h.Templates.ThrowOnGet = false;
        h.Templates.Templates[NotificationEventKinds.RunFailed] = new NotificationTemplate("Custom: {{issue.title}}", "body");
        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        h.Templates.GetCalls.Should().Be(2);
        h.Log.Requests[1].Body.Should().Contain("Custom: Add dark mode toggle");
    }

    [Fact]
    public async Task DeliverAsync_TriageEvent_WithPublicUrl_SetsTriageUrlAndLinks()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            PublicUrl = "https://caa.example.com",
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Templates.Templates[NotificationEventKinds.TriageNeedsYou] =
            new NotificationTemplate("Triage: {{triage.title}}", "Triage: {{triage.url}}");
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["event"] = "Triage needs you",
            ["project"] = "frontend",
            ["time"] = "2026-12-16 13:52 UTC",
            ["triage.title"] = "Login fails",
            ["triage.state"] = "RCA to review",
            ["triage.url"] = "",
            ["issue.url"] = "https://github.com/acme/frontend/issues/820",
            ["drafts"] = "2",
        };
        var notification = new NotificationEvent
        {
            Kind = NotificationEventKinds.TriageNeedsYou,
            Values = values,
            CockpitPath = "/triage/7c9e",
            OccurredAt = FixedTime,
        };

        await h.DeliverAsync(notification);

        var request = h.Log.Requests.Should().ContainSingle().Which;
        var body = JsonNode.Parse(request.Body)!["attachments"]![0]!["content"]!;
        body["body"]![1]!["inlines"]![0]!["text"]!.GetValue<string>()
            .Should().Be("Triage: https://caa.example.com/triage/7c9e");
        var actions = body["actions"]!.AsArray();
        actions.Any(a => a!["title"]!.GetValue<string>() == "Open triage"
            && a["url"]!.GetValue<string>() == "https://caa.example.com/triage/7c9e").Should().BeTrue();
        actions.Any(a => a!["title"]!.GetValue<string>() == "Open issue"
            && a["url"]!.GetValue<string>() == "https://github.com/acme/frontend/issues/820").Should().BeTrue();
    }

    [Fact]
    public async Task DeliverAsync_CredentialEvent_WithPublicUrl_HasOpenCredentialsLink()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            PublicUrl = "https://caa.example.com",
            Destinations = [GlobalEntry("cred", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl, NotificationEventKinds.CredentialPaused)],
        });

        await h.DeliverAsync(NotificationTestSupport.CredentialPaused());

        var request = h.Log.Requests.Should().ContainSingle().Which;
        var actions = JsonNode.Parse(request.Body)!["attachments"]![0]!["content"]!["actions"]!.AsArray();
        actions.Any(a => a!["title"]!.GetValue<string>() == "Open credentials"
            && a["url"]!.GetValue<string>() == "https://caa.example.com/settings?section=agent-credentials").Should().BeTrue();
    }

    [Fact]
    public async Task DeliverAsync_ProjectDestinationInvalidUrl_SkipsWithoutMetricOrRow()
    {
        var projectId = Guid.NewGuid();
        var h = new NotificationDeliveryHarness();
        var bad = ProjectDestination("badproj", NotificationTargets.Teams, "not-a-url", events: [NotificationEventKinds.RunFailed]);
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Project(projectId, new ProjectNotifications { Destinations = [bad] }));
        using var metrics = new NotificationMetricCapture();

        await h.DeliverAsync(NotificationTestSupport.RunFailed(projectId));

        h.Log.Requests.Should().BeEmpty();
        h.Statuses.Upserts.Should().BeEmpty();
        metrics.Measurements.Where(m => m.Name == "pipeline.notifications.deliveries").Should().BeEmpty();
        h.Logs.Should().Contain(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("skipped", StringComparison.Ordinal)
            && e.RenderMessage().Contains("badproj", StringComparison.Ordinal));
    }

    [Fact]
    public async Task DeliverAsync_SenderThrows_FailsWithSendErrorAndLogsOnlyErrorType()
    {
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("ops", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Log.Responder = (_, _, _) => throw new InvalidOperationException("boom " + NotificationTestSupport.TeamsUrl);

        await h.DeliverAsync(NotificationTestSupport.RunFailed());

        var stored = h.Statuses.Upserts.Should().ContainSingle().Which;
        stored.Outcome.Should().Be(NotificationOutcomes.Failed);
        stored.Error.Should().Be("send error");
        h.Logs.Should().Contain(e => e.Level == LogEventLevel.Warning
            && e.RenderMessage().Contains("InvalidOperationException", StringComparison.Ordinal));
        h.Logs.Should().NotContain(e => e.RenderMessage().Contains("CANARYSIG123", StringComparison.Ordinal));
        h.Logs.Should().NotContain(e => e.RenderMessage().Contains("boom", StringComparison.Ordinal));
        h.Logs.Should().OnlyContain(e => e.Exception == null, "the exception text can contain the webhook URL");
    }

    [Fact]
    public async Task SendTestAsync_SavedProjectDestination_StoresTheRowUnderItsProjectKey()
    {
        var h = new NotificationDeliveryHarness();
        var destination = ProjectDestination("saved", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl);
        var projectId = Guid.NewGuid();

        var result = await h.SendTestAsync(destination, NotificationScopes.Project, projectId);

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        h.Statuses.Upserts.Should().ContainSingle(r => r.Key == NotificationDeliveryKeys.Project(projectId, destination.Id));
    }

    [Fact]
    public async Task DeliverAsync_ProjectDestinationWithoutOverride_UsesGlobalOverride()
    {
        var projectId = Guid.NewGuid();
        var h = new NotificationDeliveryHarness();
        h.Templates.Templates[NotificationEventKinds.RunFailed] =
            new NotificationTemplate("Global override: {{issue.title}}", "global body");
        var projectDestination = ProjectDestination(
            "proj",
            NotificationTargets.Teams,
            NotificationTestSupport.TeamsUrl,
            events: [NotificationEventKinds.RunFailed]);
        var notifications = new ProjectNotifications
        {
            Destinations = [projectDestination],
            Templates = new Dictionary<string, NotificationTemplate>(StringComparer.Ordinal),
        };
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Project(projectId, notifications));

        await h.DeliverAsync(NotificationTestSupport.RunFailed(projectId));

        var request = h.Log.Requests.Should().ContainSingle().Subject;
        request.Uri.Host.Should().Be("prod-00.westeurope.environment.api.powerplatform.com");
        request.Body.Should().Contain("Global override: Add dark mode toggle");
    }

    [Fact]
    public async Task DeliverAsync_SetsProjectNameSpanTagOnlyForProjectEventsWithProjectValue()
    {
        var projectId = Guid.NewGuid();
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineProject?)null);
        using var spans = new NotificationSpanCapture();

        await h.DeliverAsync(NotificationTestSupport.RunFailed());
        spans.Spans.Should().ContainSingle().Which.GetTagItem("pipeline.project_name").Should().BeNull();

        spans.Spans.Clear();
        await h.DeliverAsync(NotificationTestSupport.RunFailed(projectId));
        spans.Spans.Should().ContainSingle().Which.GetTagItem("pipeline.project_name").Should().Be("frontend");

        spans.Spans.Clear();
        var values = new Dictionary<string, string>(NotificationTestSupport.RunFailed(projectId).Values, StringComparer.Ordinal)
        {
            ["project"] = "",
        };
        await h.DeliverAsync(NotificationTestSupport.RunFailed(projectId) with { Values = values });
        spans.Spans.Should().ContainSingle().Which.GetTagItem("pipeline.project_name").Should().BeNull();
    }

    [Fact]
    public async Task DeliverAsync_LogIncludesProjectRunTriageCredentialContext()
    {
        var projectId = Guid.NewGuid();
        var triageId = Guid.NewGuid();
        var h = new NotificationDeliveryHarness(new NotificationOptions
        {
            Destinations = [GlobalEntry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl)],
        });
        h.Projects.Setup(p => p.GetProjectByIdAsync(It.IsAny<ProjectId>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PipelineProject?)null);

        await h.DeliverAsync(NotificationTestSupport.RunFailed(
            projectId, triageId: triageId, credential: "claude-subscription"));

        var information = h.Logs.Should().ContainSingle(e => e.Level == LogEventLevel.Information).Which;
        information.Properties["ProjectId"].ToString().Should().Be(projectId.ToString());
        information.Properties["RunId"].ToString().Should().Be("\"run-1\"");
        information.Properties["TriageId"].ToString().Should().Be(triageId.ToString());
        information.Properties["Credential"].ToString().Should().Be("\"claude-subscription\"");
    }

    [Fact]
    public async Task SendTestAsync_PostsFixedMessageWithoutLinks()
    {
        var h = new NotificationDeliveryHarness();
        var destination = ProjectDestination("ops", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl);

        var result = await h.SendTestAsync(destination, NotificationScopes.Global, null, sentBy: "alice");

        result.Outcome.Should().Be(NotificationOutcomes.Delivered);
        var request = h.Log.Requests.Should().ContainSingle().Subject;
        var card = JsonNode.Parse(request.Body)!["attachments"]![0]!["content"]!;
        card["body"]![0]!["items"]![0]!["inlines"]![0]!["text"]!.GetValue<string>()
            .Should().Be("Test notification from Coding Agent");
        card["body"]![1]!["inlines"]![0]!["text"]!.GetValue<string>()
            .Should().Be("Sent by alice from the notification settings. If you can read this, the destination works.");
        card.AsObject().ContainsKey("actions").Should().BeFalse();
    }
}
