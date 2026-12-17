using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.UnitTests.Ui;

public class PipelineProjectNotificationsUiJsonTests
{
    [Fact]
    public void UiJsonContext_ProjectWithNotifications_RoundTrips()
    {
        var destination = new NotificationDestination
        {
            Id = Guid.NewGuid(),
            Name = "ops",
            Type = NotificationTargets.Discord,
            Url = "https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123",
            Host = "discord.com",
            Events = ["run.failed"],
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

        var json = JsonSerializer.Serialize(project, UiJsonContext.Default.PipelineProject);
        var loaded = JsonSerializer.Deserialize(json, UiJsonContext.Default.PipelineProject);

        loaded.Should().NotBeNull();
        loaded!.Notifications.Should().NotBeNull();
        var loadedDestination = loaded.Notifications!.Destinations.Should().ContainSingle().Subject;
        loadedDestination.Should().BeEquivalentTo(destination);
        loadedDestination.Events.Should().Equal(destination.Events);
        loaded.Notifications.Templates.Should().ContainKey(NotificationEventKinds.RunFailed);
        loaded.Notifications.Templates[NotificationEventKinds.RunFailed].Should().Be(template);
    }
}
