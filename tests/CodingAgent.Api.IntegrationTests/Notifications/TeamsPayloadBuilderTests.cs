using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using CodingAgent.Api.Notifications;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Api.IntegrationTests.Notifications;

public sealed class TeamsPayloadBuilderTests
{
    private const string ExpectedFixture = """
        {"type":"message","attachments":[{"contentType":"application/vnd.microsoft.card.adaptive","contentUrl":null,"content":{"$schema":"http://adaptivecards.io/schemas/adaptive-card.json","type":"AdaptiveCard","version":"1.4","msteams":{"width":"Full"},"body":[{"type":"Container","style":"attention","items":[{"type":"RichTextBlock","inlines":[{"type":"TextRun","text":"Run failed: Add dark mode toggle","weight":"Bolder","size":"Medium"}]}]},{"type":"RichTextBlock","inlines":[{"type":"TextRun","text":"Implementation for acme/frontend#812 in frontend ended as Draft PR."}]},{"type":"RichTextBlock","inlines":[{"type":"TextRun","text":"Quality gates failed after 3 attempts"}]}],"actions":[{"type":"Action.OpenUrl","title":"Open issue","url":"https://github.com/acme/frontend/issues/812"},{"type":"Action.OpenUrl","title":"Open PR","url":"https://github.com/acme/frontend/pull/813"},{"type":"Action.OpenUrl","title":"Open run","url":"https://caa.example.com/runs/1f0c2b9e-0000-4000-8000-000000000001"}]}}]}
        """;

    private static readonly NotificationLink[] Links =
    [
        new("Open issue", "https://github.com/acme/frontend/issues/812"),
        new("Open PR", "https://github.com/acme/frontend/pull/813"),
        new("Open run", "https://caa.example.com/runs/1f0c2b9e-0000-4000-8000-000000000001"),
    ];

    [Fact]
    public void Build_RunFailedFixture_MatchesTheDocumentedEnvelope()
    {
        var rendered = new NotificationTemplate(
            "Run failed: Add dark mode toggle",
            "Implementation for acme/frontend#812 in frontend ended as Draft PR.\nQuality gates failed after 3 attempts");

        var actual = TeamsPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, Links);

        JsonNode.DeepEquals(JsonNode.Parse(ExpectedFixture), JsonNode.Parse(actual)).Should().BeTrue();
    }

    [Fact]
    public void Build_SkipsEmptyBodyLines()
    {
        var rendered = new NotificationTemplate("Title", "first\n\n  \r\ntwo\r\n");

        var root = JsonNode.Parse(TeamsPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, []))!;
        var body = root["attachments"]![0]!["content"]!["body"]!.AsArray();

        body.Should().HaveCount(3);
        body[1]!["inlines"]![0]!["text"]!.GetValue<string>().Should().Be("first");
        body[2]!["inlines"]![0]!["text"]!.GetValue<string>().Should().Be("two");
    }

    [Fact]
    public void Build_NoLinks_HasNoActions()
    {
        var rendered = new NotificationTemplate("Title", "Body");

        var root = JsonNode.Parse(TeamsPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, []))!;
        var card = root["attachments"]![0]!["content"]!.AsObject();

        card.ContainsKey("actions").Should().BeFalse();
    }

    [Theory]
    [InlineData(NotificationEventKinds.RunFailed, "attention")]
    [InlineData(NotificationEventKinds.PlanReady, "warning")]
    [InlineData(NotificationEventKinds.RunPrReady, "good")]
    [InlineData(NotificationEventKinds.CredentialPaused, "attention")]
    [InlineData(NotificationEventKinds.CredentialResumed, "good")]
    [InlineData(NotificationEventKinds.Test, "good")]
    public void Build_ContainerStyleFollowsTheKind(string kind, string expectedStyle)
    {
        var rendered = new NotificationTemplate("Title", "Body");

        var root = JsonNode.Parse(TeamsPayloadBuilder.Build(rendered, kind, []))!;
        var body = root["attachments"]![0]!["content"]!["body"]!.AsArray();

        body[0]!["style"]!.GetValue<string>().Should().Be(expectedStyle);
    }

    [Fact]
    public void Build_MarkdownInText_StaysLiteralTextRun()
    {
        var title = "**bold** [x](https://evil.example)";
        var rendered = new NotificationTemplate(title, title);

        var actual = TeamsPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, []);
        var root = JsonNode.Parse(actual)!;
        var body = root["attachments"]![0]!["content"]!["body"]!.AsArray();

        body[0]!["items"]![0]!["inlines"]![0]!["text"]!.GetValue<string>().Should().Be(title);
        body[1]!["inlines"]![0]!["text"]!.GetValue<string>().Should().Be(title);
        actual.Should().NotContain("\"type\":\"TextBlock\"");
    }

    [Fact]
    public void Build_HugeBody_StaysUnderMaxBytes()
    {
        var body = string.Join("\n", Enumerable.Repeat(new string('x', 300), 400));
        var rendered = new NotificationTemplate("Title", body);

        var actual = TeamsPayloadBuilder.Build(rendered, NotificationEventKinds.RunFailed, []);

        Encoding.UTF8.GetByteCount(actual).Should().BeLessThanOrEqualTo(TeamsPayloadBuilder.MaxBytes);
        var root = JsonNode.Parse(actual)!;
        var bodyElements = root["attachments"]![0]!["content"]!["body"]!.AsArray();
        bodyElements.Should().HaveCountGreaterThan(1);
        bodyElements[1]!["inlines"]![0]!["text"]!.GetValue<string>().Should().Be(new string('x', 300));
    }

    [Fact]
    public void Build_BodyAtAndOverMaxBytes_DropsOnlyWhenOver()
    {
        var empty = TeamsPayloadBuilder.Build(new NotificationTemplate("T", ""), NotificationEventKinds.RunFailed, []);
        var emptySize = Encoding.UTF8.GetByteCount(empty);
        var oneLine = TeamsPayloadBuilder.Build(new NotificationTemplate("T", "x"), NotificationEventKinds.RunFailed, []);
        var overhead = Encoding.UTF8.GetByteCount(oneLine) - emptySize - 1;
        var exactLength = TeamsPayloadBuilder.MaxBytes - emptySize - overhead;

        var atLimit = TeamsPayloadBuilder.Build(new NotificationTemplate("T", new string('x', exactLength)), NotificationEventKinds.RunFailed, []);
        var overLimit = TeamsPayloadBuilder.Build(new NotificationTemplate("T", new string('x', exactLength + 1)), NotificationEventKinds.RunFailed, []);

        Encoding.UTF8.GetByteCount(atLimit).Should().Be(TeamsPayloadBuilder.MaxBytes);
        JsonNode.Parse(atLimit)!["attachments"]![0]!["content"]!["body"]!.AsArray().Should().HaveCount(2);
        Encoding.UTF8.GetByteCount(overLimit).Should().Be(emptySize);
        JsonNode.Parse(overLimit)!["attachments"]![0]!["content"]!["body"]!.AsArray().Should().HaveCount(1);
    }
}
