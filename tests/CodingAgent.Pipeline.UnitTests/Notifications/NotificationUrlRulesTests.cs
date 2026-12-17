using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Pipeline.UnitTests.Notifications;

public class NotificationUrlRulesTests
{
    private const string DiscordWebhook = "https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123";
    private const string DiscordToken = "AbC_dEf-123";
    private const string DiscordPostUrl =
        "https://discord.com/api/v10/webhooks/123456789012345678/AbC_dEf-123?wait=true";
    private const string DiscordError =
        "the URL is not a Discord webhook URL (https://discord.com/api/webhooks/…).";
    private const string TeamsError =
        "the URL is not a Teams Workflows webhook URL (https://….api.powerplatform.com/…/workflows/…/triggers/…?…sig=…).";
    private const string TeamsHost = "default0123456789abcdef.12.environment.api.powerplatform.com";
    private const string TeamsFirstUrl =
        "https://default0123456789abcdef.12.environment.api.powerplatform.com:443/powerautomate/automations/direct/workflows/0123456789abcdef0123456789abcdef/triggers/manual/paths/invoke?api-version=1&sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=AbC_dEf-123";

    [Theory]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123", "discord.com")]
    [InlineData("https://discordapp.com/api/webhooks/123456789012345678/AbC_dEf-123", "discordapp.com")]
    [InlineData("https://ptb.discord.com/api/v10/webhooks/123456789012345678/AbC_dEf-123", "ptb.discord.com")]
    [InlineData("https://canary.discord.com/api/v9/webhooks/123456789012345678/AbC_dEf-123", "canary.discord.com")]
    [InlineData("https://DISCORD.COM/api/webhooks/123456789012345678/AbC_dEf-123", "discord.com")]
    [InlineData("https://discord.com:443/api/webhooks/123456789012345678/AbC_dEf-123", "discord.com")]
    [InlineData("  https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123  ", "discord.com")]
    public void Check_Discord_AcceptsWebhookUrl(string url, string expectedHost)
    {
        var result = NotificationUrlRules.Check(NotificationTargets.Discord, url);

        result.Valid.Should().BeTrue();
        result.Error.Should().BeNull();
        result.Host.Should().Be(expectedHost);
        result.PostUrl.Should().Be(DiscordPostUrl);
    }

    [Fact]
    public void Check_Discord_AcceptsIdsOf17To20Digits()
    {
        NotificationUrlRules.Check(
            NotificationTargets.Discord,
            "https://discord.com/api/webhooks/12345678901234567/AbC_dEf-123").Valid.Should().BeTrue();
        NotificationUrlRules.Check(
            NotificationTargets.Discord,
            "https://discord.com/api/webhooks/12345678901234567890/AbC_dEf-123").Valid.Should().BeTrue();
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/123456789012345678/AbC_dEf-123")]
    [InlineData("https://evil.example/api/webhooks/123456789012345678/AbC_dEf-123")]
    [InlineData("https://discord.com.evil.example/api/webhooks/123456789012345678/AbC_dEf-123")]
    [InlineData("https://evildiscord.com/api/webhooks/123456789012345678/AbC_dEf-123")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123?thread_id=1")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123#x")]
    [InlineData("https://discord.com/api/webhooks/abc/AbC_dEf-123")]
    [InlineData("https://discord.com/api/webhooks/1234/AbC_dEf-123")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/AbC.dEf")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123/slack")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123/")]
    [InlineData("https://discord.com:8443/api/webhooks/123456789012345678/AbC_dEf-123")]
    [InlineData("https://user:pw@discord.com/api/webhooks/123456789012345678/AbC_dEf-123")]
    [InlineData("https://discord.com/api/v10/channels/123456789012345678/messages")]
    [InlineData("discord.com/api/webhooks/123456789012345678/AbC_dEf-123")]
    [InlineData("not a url")]
    [InlineData("")]
    public void Check_Discord_RefusesUrl(string url)
    {
        var result = NotificationUrlRules.Check(NotificationTargets.Discord, url);

        result.Valid.Should().BeFalse();
        result.Error.Should().Be(DiscordError);
        result.Host.Should().Be("");
        result.PostUrl.Should().BeNull();
        result.Error!.Should().NotContain(DiscordToken);
    }

    [Theory]
    [InlineData(TeamsFirstUrl)]
    [InlineData("https://default0123456789abcdef.12.environment.api.powerplatform.com/powerautomate/automations/direct/cu/20/workflows/0123456789abcdef0123456789abcdef/triggers/manual/paths/invoke?api-version=1&sig=AbC_dEf-123")]
    public void Check_Teams_AcceptsWorkflowsUrl(string url)
    {
        var result = NotificationUrlRules.Check(NotificationTargets.Teams, url);

        result.Valid.Should().BeTrue();
        result.Error.Should().BeNull();
        result.Host.Should().Be(TeamsHost);
        result.PostUrl.Should().StartWith($"https://{TeamsHost}/powerautomate/");
        result.PostUrl.Should().Contain("sig=AbC_dEf-123");
    }

    [Theory]
    [InlineData("http://default0123456789abcdef.12.environment.api.powerplatform.com:443/powerautomate/automations/direct/workflows/0123456789abcdef0123456789abcdef/triggers/manual/paths/invoke?api-version=1&sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=AbC_dEf-123")]
    [InlineData("https://example.webhook.office.com/webhookb2/0123/IncomingWebhook/abc/def")]
    [InlineData("https://api.powerplatform.com/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?sig=AbC_dEf-123")]
    [InlineData("https://x.api.powerplatform.com.evil.example/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?sig=AbC_dEf-123")]
    [InlineData("https://x.environment.api.powerplatform.com/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?api-version=1")]
    [InlineData("https://x.environment.api.powerplatform.com/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?api-version=1&sig=")]
    [InlineData("https://x.environment.api.powerplatform.com/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?xsig=AbC_dEf-123")]
    [InlineData("https://x.environment.api.powerplatform.com/powerautomate/automations/direct/workflows/0123/paths/invoke?sig=AbC_dEf-123")]
    [InlineData("https://x.environment.api.powerplatform.com:8443/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?sig=AbC_dEf-123")]
    [InlineData("https://user:pw@x.environment.api.powerplatform.com/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?sig=AbC_dEf-123")]
    [InlineData("https://x.environment.api.powerplatform.com/powerautomate/automations/direct/workflows/0123/triggers/manual/paths/invoke?sig=AbC_dEf-123#frag")]
    [InlineData("https://x.environment.api.powerplatform.com/powerautomate/automations/direct/triggers/manual/paths/invoke?sig=AbC_dEf-123")]
    [InlineData("not a url")]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/AbC_dEf-123")]
    public void Check_Teams_RefusesUrl(string url)
    {
        var result = NotificationUrlRules.Check(NotificationTargets.Teams, url);

        result.Valid.Should().BeFalse();
        result.Error.Should().Be(TeamsError);
        result.Host.Should().Be("");
        result.PostUrl.Should().BeNull();
        result.Error!.Should().NotContain(DiscordToken);
    }

    [Theory]
    [InlineData("https://prod-12.westeurope.logic.azure.com:443/workflows/0123456789abcdef/triggers/manual/paths/invoke?api-version=2016-06-01&sp=%2Ftriggers%2Fmanual%2Frun&sv=1.0&sig=AbC_dEf-123")]
    [InlineData("https://prod-12.westeurope.logic.azure.com/workflows/0123456789abcdef/triggers/manual/paths/invoke?sig=AbC_dEf-123")]
    [InlineData("https://logic.azure.com/workflows/0123456789abcdef/triggers/manual/paths/invoke?sig=AbC_dEf-123")]
    public void Check_Teams_OldLogicAzureHost_ReturnsRetiredText(string url)
    {
        var result = NotificationUrlRules.Check(NotificationTargets.Teams, url);

        result.Valid.Should().BeFalse();
        result.Error.Should().Be(
            "this is an old Workflows URL (retired 2025-11-30). Copy the current URL from the workflow's trigger.");
        result.Host.Should().Be("");
        result.PostUrl.Should().BeNull();
    }

    [Fact]
    public void Check_UrlLongerThan2048_ReturnsLengthText()
    {
        var prefix = "https://discord.com/api/webhooks/123456789012345678/";
        var tooLong = NotificationUrlRules.Check(
            NotificationTargets.Discord,
            prefix + new string('a', 2049 - prefix.Length));
        tooLong.Valid.Should().BeFalse();
        tooLong.Error.Should().Be("the URL is longer than 2048 characters.");

        var fits = NotificationUrlRules.Check(
            NotificationTargets.Discord,
            prefix + new string('a', 2048 - prefix.Length));
        fits.Valid.Should().BeTrue();
    }

    [Fact]
    public void Check_UnknownType_ReturnsUnknownTypeText()
    {
        var result = NotificationUrlRules.Check("slack", DiscordWebhook);

        result.Valid.Should().BeFalse();
        result.Error.Should().Be("unknown type 'slack'.");
        result.Host.Should().Be("");
        result.PostUrl.Should().BeNull();
    }

    [Fact]
    public void Check_NullType_ThrowsArgumentNullException()
    {
        Action check = () => NotificationUrlRules.Check(null!, DiscordWebhook);

        check.Should().Throw<ArgumentNullException>();
    }
}
