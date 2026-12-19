using System.Text.Json.Nodes;
using AwesomeAssertions;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Api.IntegrationTests.Notifications;

public sealed class DiscordPayloadBuilderTests
{
    private const string ExpectedFixture = """
        {"username":"Coding Agent","allowed_mentions":{"parse":[]},"embeds":[{"title":"Run failed: Add dark mode toggle","description":"Implementation for acme/frontend\\#812 in frontend ended as Draft PR.\nQuality gates failed after 3 attempts","color":14242639,"timestamp":"2026-12-16T13:52:00Z","fields":[{"name":"Links","value":"[Open issue](https://github.com/acme/frontend/issues/812) · [Open PR](https://github.com/acme/frontend/pull/813) · [Open run](https://caa.example.com/runs/1f0c2b9e-0000-4000-8000-000000000001)"}]}]}
        """;

    private static readonly NotificationLink[] Links =
    [
        new("Open issue", "https://github.com/acme/frontend/issues/812"),
        new("Open PR", "https://github.com/acme/frontend/pull/813"),
        new("Open run", "https://caa.example.com/runs/1f0c2b9e-0000-4000-8000-000000000001"),
    ];

    [Fact]
    public void Build_RunFailedFixture_MatchesTheDocumentedEmbed()
    {
        var rendered = new NotificationTemplate(
            "Run failed: Add dark mode toggle",
            "Implementation for acme/frontend#812 in frontend ended as Draft PR.\nQuality gates failed after 3 attempts");
        var occurredAt = new DateTimeOffset(2026, 12, 16, 13, 52, 0, TimeSpan.Zero);

        var actual = DiscordPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, Links, occurredAt);

        JsonNode.DeepEquals(JsonNode.Parse(ExpectedFixture), JsonNode.Parse(actual)).Should().BeTrue();
    }

    [Theory]
    [InlineData("\\", "\\\\")]
    [InlineData("*", "\\*")]
    [InlineData("_", "\\_")]
    [InlineData("~", "\\~")]
    [InlineData("`", "\\`")]
    [InlineData("|", "\\|")]
    [InlineData(">", "\\>")]
    [InlineData("#", "\\#")]
    [InlineData("-", "\\-")]
    [InlineData("[", "\\[")]
    [InlineData("]", "\\]")]
    [InlineData("(", "\\(")]
    [InlineData(")", "\\)")]
    [InlineData("<", "\\<")]
    [InlineData(".", ".")]
    [InlineData(":", ":")]
    [InlineData("@", "@")]
    [InlineData("a", "a")]
    public void Escape_EscapesExactlyTheListedCharacters(string input, string expected)
    {
        DiscordPayloadBuilder.Escape(input).Should().Be(expected);
    }

    [Fact]
    public void Build_AlwaysSendsEmptyAllowedMentions()
    {
        var rendered = new NotificationTemplate("Title", "Body");

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, [], DateTimeOffset.UnixEpoch))!;

        root["allowed_mentions"]!["parse"]!.AsArray().Should().BeEmpty();
    }

    [Fact]
    public void Build_LongTitle_IsCutTo256WithEllipsis()
    {
        var rendered = new NotificationTemplate(new string('a', 300), "Body");

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, [], DateTimeOffset.UnixEpoch))!;
        var title = root["embeds"]![0]!["title"]!.GetValue<string>();

        title.Should().HaveLength(256);
        title.Should().EndWith("…");
    }

    [Fact]
    public void Build_CutNeverSplitsAnEscapePair()
    {
        var rendered = new NotificationTemplate(new string('*', 300), "Body");

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, [], DateTimeOffset.UnixEpoch))!;
        var title = root["embeds"]![0]!["title"]!.GetValue<string>();

        title.Length.Should().BeLessThanOrEqualTo(256);
        title.Should().EndWith("…");
        title[^2].Should().Be('*');
    }

    [Fact]
    public void Build_LongBody_DescriptionIsCutTo4096()
    {
        var rendered = new NotificationTemplate("Title", new string('a', 5000));

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, [], DateTimeOffset.UnixEpoch))!;
        var description = root["embeds"]![0]!["description"]!.GetValue<string>();

        description.Should().HaveLength(4096);
        description.Should().EndWith("…");
    }

    [Fact]
    public void Build_EmptyBody_HasNoDescription()
    {
        var rendered = new NotificationTemplate("Title", "  \n ");

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, [], DateTimeOffset.UnixEpoch))!;
        var embed = root["embeds"]![0]!.AsObject();

        embed.ContainsKey("description").Should().BeFalse();
    }

    [Fact]
    public void Build_LinkUrls_AreNotEscaped_ParenthesisAndSpaceEncoded()
    {
        var rendered = new NotificationTemplate("Title", "Body");
        NotificationLink[] links = [new("Docs", "https://example.com/a b*c)")];

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, links, DateTimeOffset.UnixEpoch))!;
        var value = root["embeds"]![0]!["fields"]![0]!["value"]!.GetValue<string>();

        value.Should().Be("[Docs](https://example.com/a%20b*c%29)");
    }

    [Theory]
    [InlineData(NotificationEventKinds.RunFailed, 14242639)]
    [InlineData(NotificationEventKinds.PlanReady, 15773006)]
    [InlineData(NotificationEventKinds.RunPrReady, 6076508)]
    [InlineData(NotificationEventKinds.Test, 6076508)]
    public void Build_ColourFollowsTheKind(string kind, int expectedColor)
    {
        var rendered = new NotificationTemplate("Title", "Body");

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(rendered, kind, [], DateTimeOffset.UnixEpoch))!;

        root["embeds"]![0]!["color"]!.GetValue<int>().Should().Be(expectedColor);
    }

    [Fact]
    public void Build_LongLinks_FieldValueIsCutTo1024ByDroppingFromTheEnd()
    {
        var links = Enumerable.Range(1, 5)
            .Select(i => new NotificationLink($"L{i}", "https://example.com/" + new string((char)('a' + i), 240)))
            .ToArray();

        var root = JsonNode.Parse(DiscordPayloadBuilder.Build(new NotificationTemplate("Title", "Body"), NotificationEventKinds.RunFailed, links, DateTimeOffset.UnixEpoch))!;
        var value = root["embeds"]![0]!["fields"]![0]!["value"]!.GetValue<string>();

        value.Length.Should().BeLessThanOrEqualTo(1024);
        value.Should().Be(string.Join(" · ", links.Take(3).Select(l => $"[{l.Label}]({l.Url})")));
        value.Should().NotContain("L4");
    }
}
