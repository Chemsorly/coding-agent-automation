using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Pipeline.UnitTests.Notifications;

public class NotificationDestinationRulesTests
{
    private const string DiscordWebhook = "https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123";
    private const string TeamsWebhook =
        "https://default0123456789abcdef.12.environment.api.powerplatform.com:443/powerautomate/automations/direct/workflows/0123456789abcdef0123456789abcdef/triggers/manual/paths/invoke?api-version=1&sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=AbC_dEf-123";

    private static NotificationDestination Discord(string name) => new()
    {
        Name = name,
        Type = NotificationTargets.Discord,
        Url = DiscordWebhook,
        Events = ["run.failed"],
    };

    private static NotificationDestination Teams(string name) => new()
    {
        Name = name,
        Type = NotificationTargets.Teams,
        Url = TeamsWebhook,
        Events = ["plan.ready"],
    };

    private static ProjectNotifications Project(params NotificationDestination[] destinations) =>
        new() { Destinations = destinations };

    [Fact]
    public void Validate_ValidProject_ReturnsNoErrors()
    {
        var notifications = new ProjectNotifications
        {
            Destinations = [Discord("ops"), Teams("teams")],
            Templates = new Dictionary<string, NotificationTemplate>
            {
                [NotificationEventKinds.RunFailed] = NotificationTemplateCatalog.Defaults[NotificationEventKinds.RunFailed]
            }
        };

        NotificationDestinationRules.Validate(notifications).Should().BeEmpty();
    }

    [Fact]
    public void Validate_MoreThan10Destinations()
    {
        var eleven = Enumerable.Range(0, 11).Select(i => Discord($"d{i}")).ToArray();
        NotificationDestinationRules.Validate(Project(eleven)).Should().ContainSingle().Which.Should().Be(
            "A project can have at most 10 destinations.");

        var ten = Enumerable.Range(0, 10).Select(i => Discord($"d{i}")).ToArray();
        NotificationDestinationRules.Validate(Project(ten)).Should().BeEmpty();
    }

    [Fact]
    public void Validate_NameEmptyOrLongerThan50()
    {
        NotificationDestinationRules.Validate(Project(Discord(""))).Should().ContainSingle().Which.Should().Be(
            "Destination '': the name must be 1 to 50 characters.");

        var longName = new string('a', 51);
        NotificationDestinationRules.Validate(Project(Discord(longName))).Should().ContainSingle().Which.Should().Be(
            $"Destination '{longName}': the name must be 1 to 50 characters.");
    }

    [Fact]
    public void Validate_DuplicateNamesIgnoringCase()
    {
        var errors = NotificationDestinationRules.Validate(Project(Discord("ops"), Discord(" OPS ")));

        errors.Should().ContainSingle().Which.Should().Be("Destination names must be unique: ' OPS '.");
    }

    [Fact]
    public void Validate_UnknownType()
    {
        var errors = NotificationDestinationRules.Validate(
            Project(Discord("ops") with { Type = "slack" }));

        errors.Should().ContainSingle().Which.Should().Be("Destination 'ops': unknown type 'slack'.");
        errors.Should().NotContain(e => e.Contains("the URL is not", StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_InvalidUrl_PrefixesTheRuleText()
    {
        const string badUrl = "https://evil.example/api/webhooks/123456789012345678/AbC_dEf-123";
        var errors = NotificationDestinationRules.Validate(
            Project(Discord("ops") with { Url = badUrl }));

        errors.Should().ContainSingle().Which.Should().Be(
            "Destination 'ops': the URL is not a Discord webhook URL (https://discord.com/api/webhooks/…).");
        errors.Should().NotContain(e => e.Contains(badUrl, StringComparison.Ordinal));
    }

    [Fact]
    public void Validate_MaskedUrl_IsNotChecked()
    {
        NotificationDestinationRules.Validate(
            Project(Discord("ops") with { Url = NotificationDestinationRules.MaskedUrl })).Should().BeEmpty();
    }

    [Fact]
    public void Validate_NoEvents()
    {
        NotificationDestinationRules.Validate(Project(Discord("ops") with { Events = [] }))
            .Should().ContainSingle().Which.Should().Be("Destination 'ops': choose at least one event.");
    }

    [Fact]
    public void Validate_CredentialEventOnProjectDestination()
    {
        NotificationDestinationRules.Validate(
            Project(Discord("ops") with { Events = [NotificationEventKinds.CredentialPaused] }))
            .Should().ContainSingle().Which.Should().Be(
                "Destination 'ops': unknown event 'credential.paused'.");
    }

    [Fact]
    public void Validate_TemplateForCredentialEvent()
    {
        var notifications = new ProjectNotifications
        {
            Templates = new Dictionary<string, NotificationTemplate>
            {
                [NotificationEventKinds.CredentialPaused] = new("Paused", "Body")
            }
        };

        NotificationDestinationRules.Validate(notifications).Should().ContainSingle().Which.Should().Be(
            "Unknown event 'credential.paused'.");
    }

    [Fact]
    public void Validate_InvalidTemplate_ReturnsRendererText()
    {
        var notifications = new ProjectNotifications
        {
            Templates = new Dictionary<string, NotificationTemplate>
            {
                [NotificationEventKinds.RunFailed] = new("Run failed: {{issue.title}}", "{{nope}}")
            }
        };

        NotificationDestinationRules.Validate(notifications).Should().ContainSingle().Which.Should().Be(
            "Template 'run.failed': unknown placeholder {{nope}}.");
    }

    [Fact]
    public void Validate_AllProjectEventsAccepted_OtherEventsRejected()
    {
        NotificationEventKinds.ProjectEvents.Should().Equal(
            "run.failed", "run.needs_refinement", "run.pr_ready", "plan.ready", "triage.needs_you");

        foreach (var evt in NotificationEventKinds.ProjectEvents)
            NotificationDestinationRules.Validate(Project(Discord("ops") with { Events = [evt] })).Should().BeEmpty();

        foreach (var evt in new[] { "credential.paused", "credential.resumed", "test" })
        {
            NotificationDestinationRules.Validate(Project(Discord("ops") with { Events = [evt] }))
                .Should().ContainSingle().Which.Should().Be($"Destination 'ops': unknown event '{evt}'.");
        }
    }

    [Fact]
    public void Validate_NullCollectionsAndElements_DoesNotThrow()
    {
        NotificationDestinationRules.Validate(new ProjectNotifications { Destinations = null! }).Should().BeEmpty();
        NotificationDestinationRules.Validate(new ProjectNotifications { Templates = null! }).Should().BeEmpty();

        NotificationDestinationRules.Validate(new ProjectNotifications { Destinations = [null!] })
            .Should().Equal(
                "Destination '': the name must be 1 to 50 characters.",
                "Destination '': unknown type ''.",
                "Destination '': choose at least one event.");

        NotificationDestinationRules.Validate(Project(Discord("ops") with { Events = null! }))
            .Should().ContainSingle().Which.Should().Be("Destination 'ops': choose at least one event.");

        var nullTemplate = new ProjectNotifications
        {
            Templates = new Dictionary<string, NotificationTemplate>
            {
                [NotificationEventKinds.RunFailed] = null!
            }
        };
        NotificationDestinationRules.Validate(nullTemplate).Should().ContainSingle().Which.Should().Be(
            "Template 'run.failed': the title must be 1 to 200 characters.");
    }
}
