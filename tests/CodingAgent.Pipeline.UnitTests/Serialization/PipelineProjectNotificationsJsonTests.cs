using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests.Serialization;

public class PipelineProjectNotificationsJsonTests
{
    private const string DiscordWebhook = "https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123";

    [Fact]
    public void Json_ProjectWithNotifications_RoundTrips()
    {
        var destination = new NotificationDestination
        {
            Id = Guid.NewGuid(),
            Name = "ops",
            Type = NotificationTargets.Discord,
            Url = DiscordWebhook,
            Host = "discord.com",
            Events = ["run.failed", "run.pr_ready"],
            Enabled = false,
        };
        var template = new NotificationTemplate("Custom: {{issue.title}}", "Body {{issue.id}}");
        var project = new PipelineProject
        {
            Id = "proj-1",
            Name = "My Project",
            Notifications = new ProjectNotifications
            {
                Destinations = [destination],
                Templates = new Dictionary<string, NotificationTemplate>
                {
                    [NotificationEventKinds.RunFailed] = template,
                },
            },
        };

        var json = JsonSerializer.Serialize(project, PipelineJsonOptions.Default);
        json.Should().Contain("\"notifications\"");
        json.Should().Contain("\"run.failed\"");

        var loaded = JsonSerializer.Deserialize<PipelineProject>(json, PipelineJsonOptions.Default);

        loaded.Should().NotBeNull();
        loaded!.Id.Should().Be(project.Id);
        loaded.Name.Should().Be(project.Name);
        loaded.Notifications.Should().NotBeNull();
        var loadedDestination = loaded.Notifications!.Destinations.Should().ContainSingle().Subject;
        loadedDestination.Should().BeEquivalentTo(destination);
        loadedDestination.Events.Should().Equal(destination.Events);
        loaded.Notifications.Templates.Should().ContainKey(NotificationEventKinds.RunFailed);
        loaded.Notifications.Templates[NotificationEventKinds.RunFailed].Should().Be(template);
    }

    [Fact]
    public void Json_OldProjectWithoutNotifications_LoadsWithNull()
    {
        var json = """
        {
            "id": "proj-1",
            "name": "My Project",
            "enabled": true
        }
        """;

        var project = JsonSerializer.Deserialize<PipelineProject>(json, PipelineJsonOptions.Default);

        project.Should().NotBeNull();
        project!.Name.Should().Be("My Project");
        project.Notifications.Should().BeNull();
    }

    [Fact]
    public void Json_DestinationWithoutEnabled_DefaultsToEnabled()
    {
        var json = """
        {
            "id": "proj-1",
            "name": "My Project",
            "notifications": {
                "destinations": [
                    {
                        "id": "6f1c2a9e-0000-0000-0000-00000000000a",
                        "name": "ops",
                        "type": "discord",
                        "url": "https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123",
                        "host": "discord.com",
                        "events": ["run.failed"]
                    }
                ]
            }
        }
        """;

        var project = JsonSerializer.Deserialize<PipelineProject>(json, PipelineJsonOptions.Lenient);

        project.Should().NotBeNull();
        var destination = project!.Notifications!.Destinations.Should().ContainSingle().Subject;
        destination.Enabled.Should().BeTrue();
    }
}
