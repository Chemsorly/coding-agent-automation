using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.AgentRouting;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.Notifications;

public sealed class GlobalNotificationDestinationsTests
{
    private static GlobalDestinationOptions Entry(
        string name,
        string type,
        string url,
        params string[] events) => new()
        {
            Name = name,
            Type = type,
            Url = url,
            Events = [.. events],
        };

    [Fact]
    public void ValidEntries_AreKeptWithHost_InOrder()
    {
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations =
                [
                    Entry("ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, NotificationEventKinds.RunFailed),
                    Entry("team", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl),
                ],
            },
            Serilog.Core.Logger.None);

        destinations.InvalidNames.Should().BeEmpty();
        destinations.Valid.Should().HaveCount(2);
        destinations.Valid[0].Name.Should().Be("ops");
        destinations.Valid[0].Type.Should().Be(NotificationTargets.Discord);
        destinations.Valid[0].Url.Should().Be(NotificationTestSupport.DiscordUrl);
        destinations.Valid[0].Host.Should().Be("discord.com");
        destinations.Valid[0].Id.Should().Be(Guid.Empty);
        destinations.Valid[0].Enabled.Should().BeTrue();
        destinations.Valid[0].Events.Should().Equal(NotificationEventKinds.RunFailed);
        destinations.Valid[1].Name.Should().Be("team");
        destinations.Valid[1].Host.Should().Be("prod-00.westeurope.environment.api.powerplatform.com");
        destinations.Valid[1].Events.Should().BeEmpty();
    }

    [Fact]
    public void InvalidUrl_IsSkipped_WithOneErrorNamingTheDestinationNotTheUrl()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations = [Entry("ops", NotificationTargets.Teams, "https://not-teams.example.com/webhook?sig=CANARYSIG123")],
            },
            AgentRoutingTestSupport.Logger(events));

        destinations.Valid.Should().BeEmpty();
        destinations.InvalidNames.Should().Equal("ops");
        var error = events.Should().ContainSingle().Subject;
        error.Level.Should().Be(LogEventLevel.Error);
        error.RenderMessage().Should().Contain("ops");
        error.RenderMessage().Should().NotContain("CANARYSIG123");
        error.RenderMessage().Should().NotContain("not-teams.example.com");
        error.Properties.Values.Any(v => v.ToString().Contains("CANARYSIG123", StringComparison.Ordinal)).Should().BeFalse();
    }

    [Fact]
    public void UnknownType_IsSkipped()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations = [Entry("ops", "slack", NotificationTestSupport.TeamsUrl)],
            },
            AgentRoutingTestSupport.Logger(events));

        destinations.Valid.Should().BeEmpty();
        destinations.InvalidNames.Should().Equal("ops");
        events.Should().ContainSingle(e => e.Level == LogEventLevel.Error && e.RenderMessage().Contains("unknown type", StringComparison.Ordinal));
    }

    [Fact]
    public void UnknownEvent_IsSkipped()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations = [Entry("ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl, "not.an.event")],
            },
            AgentRoutingTestSupport.Logger(events));

        destinations.Valid.Should().BeEmpty();
        destinations.InvalidNames.Should().Equal("ops");
        events.Should().ContainSingle(e => e.Level == LogEventLevel.Error && e.RenderMessage().Contains("unknown event", StringComparison.Ordinal));
    }

    [Fact]
    public void DuplicateName_SecondIsSkipped()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations =
                [
                    Entry("ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl),
                    Entry("ops", NotificationTargets.Teams, NotificationTestSupport.TeamsUrl),
                ],
            },
            AgentRoutingTestSupport.Logger(events));

        var surviving = destinations.Valid.Should().ContainSingle().Subject;
        surviving.Name.Should().Be("ops");
        surviving.Type.Should().Be(NotificationTargets.Discord);
        surviving.Host.Should().Be("discord.com");
        destinations.InvalidNames.Should().Equal("ops");
        events.Should().ContainSingle(e => e.Level == LogEventLevel.Error && e.RenderMessage().Contains("used twice", StringComparison.Ordinal));
    }

    [Fact]
    public void InvalidName_IsSkipped()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations = [Entry("Ops", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl)],
            },
            AgentRoutingTestSupport.Logger(events));

        destinations.Valid.Should().BeEmpty();
        destinations.InvalidNames.Should().Equal("Ops");
        events.Should().ContainSingle(e => e.Level == LogEventLevel.Error
            && e.RenderMessage().Contains("the name must be 1 to 40 characters", StringComparison.Ordinal));
    }

    [Fact]
    public void EmptyName_LogsIndexFallback()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations = [Entry("", NotificationTargets.Discord, NotificationTestSupport.DiscordUrl)],
            },
            AgentRoutingTestSupport.Logger(events));

        destinations.InvalidNames.Should().Equal("#0");
        events.Should().ContainSingle(e => e.Level == LogEventLevel.Error && e.RenderMessage().Contains("#0", StringComparison.Ordinal));
    }

    [Fact]
    public void PublicUrl_TrailingSlashTrimmed()
    {
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions { PublicUrl = "https://caa.example.com/" },
            Serilog.Core.Logger.None);

        destinations.PublicUrl.Should().Be("https://caa.example.com");
    }

    [Fact]
    public void PublicUrl_Blank_IsNull()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions { PublicUrl = "   " },
            AgentRoutingTestSupport.Logger(events));

        destinations.PublicUrl.Should().BeNull();
        events.Should().BeEmpty();
    }

    [Fact]
    public void PublicUrl_NotAbsolute_IsNullWithWarning()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions { PublicUrl = "not-a-url" },
            AgentRoutingTestSupport.Logger(events));

        destinations.PublicUrl.Should().BeNull();
        var warning = events.Should().ContainSingle().Subject;
        warning.Level.Should().Be(LogEventLevel.Warning);
        warning.RenderMessage().Should().Be("WebUI:PublicUrl is not an absolute http(s) URL; notifications carry no cockpit links");
    }

    [Fact]
    public void MissingUrl_IsSkipped_WithMissingUrlReason()
    {
        var events = new List<LogEvent>();
        var destinations = new GlobalNotificationDestinations(
            new NotificationOptions
            {
                Destinations = [Entry("ops", NotificationTargets.Discord, "")],
            },
            AgentRoutingTestSupport.Logger(events));

        destinations.Valid.Should().BeEmpty();
        events.Should().ContainSingle(e => e.Level == LogEventLevel.Error
            && e.RenderMessage().Contains("the URL is missing", StringComparison.Ordinal));
    }
}
