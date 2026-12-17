using AwesomeAssertions;
using CodingAgent.Contracts.Notifications;

namespace CodingAgent.Pipeline.UnitTests.Notifications;

public class NotificationTemplateRendererTests
{
    public static IEnumerable<object[]> InvalidTitles()
    {
        yield return [""];
        yield return ["   "];
        yield return [new string('a', 201)];
    }

    [Theory]
    [InlineData(NotificationEventKinds.RunFailed)]
    [InlineData(NotificationEventKinds.RunNeedsRefinement)]
    [InlineData(NotificationEventKinds.RunPrReady)]
    [InlineData(NotificationEventKinds.PlanReady)]
    [InlineData(NotificationEventKinds.TriageNeedsYou)]
    [InlineData(NotificationEventKinds.CredentialPaused)]
    [InlineData(NotificationEventKinds.CredentialResumed)]
    public void Validate_DefaultTemplate_ReturnsNoErrors(string kind)
    {
        NotificationTemplateRenderer.Validate(kind, NotificationTemplateCatalog.Defaults[kind]).Should().BeEmpty();
    }

    [Fact]
    public void Validate_UnknownPlaceholder_ReturnsErrorNamingIt()
    {
        var errors = NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate("Run failed: {{pr.number}}", ""));

        errors.Should().ContainSingle().Which.Should().Be(
            "Template 'run.failed': unknown placeholder {{pr.number}}.");
    }

    [Fact]
    public void Validate_PlaceholderOfAnotherEvent_IsUnknown()
    {
        var errors = NotificationTemplateRenderer.Validate(
            NotificationEventKinds.CredentialPaused,
            new NotificationTemplate("Paused", "{{issue.title}}"));

        errors.Should().ContainSingle().Which.Should().Be(
            "Template 'credential.paused': unknown placeholder {{issue.title}}.");
    }

    [Fact]
    public void Validate_SameUnknownPlaceholderTwice_ReportsItOnce()
    {
        var errors = NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate("A {{nope}}", "B {{nope}}"));

        errors.Should().ContainSingle().Which.Should().Be(
            "Template 'run.failed': unknown placeholder {{nope}}.");
    }

    [Fact]
    public void Validate_WhitespaceInsidePlaceholder_IsAccepted()
    {
        var errors = NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate("Run failed: {{ issue.title }}", ""));

        errors.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(InvalidTitles))]
    public void Validate_TitleEmptyOrLongerThan200_ReturnsTitleText(string title)
    {
        var errors = NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate(title, ""));

        errors.Should().ContainSingle().Which.Should().Be(
            "Template 'run.failed': the title must be 1 to 200 characters.");

        NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate(new string('a', 200), "")).Should().BeEmpty();
    }

    [Fact]
    public void Validate_BodyLongerThan2000_ReturnsBodyText()
    {
        var errors = NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate("Title", new string('a', 2001)));

        errors.Should().ContainSingle().Which.Should().Be(
            "Template 'run.failed': the body must be at most 2000 characters.");

        NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate("Title", new string('a', 2000))).Should().BeEmpty();
        NotificationTemplateRenderer.Validate(
            NotificationEventKinds.RunFailed,
            new NotificationTemplate("Title", "")).Should().BeEmpty();
    }

    [Fact]
    public void Validate_UnknownKind_ReturnsOnlyUnknownEvent()
    {
        var errors = NotificationTemplateRenderer.Validate(
            "run.merged",
            new NotificationTemplate("{{x}}", ""));

        errors.Should().Equal("Unknown event 'run.merged'.");
    }

    [Fact]
    public void Render_ReplacesPlaceholdersWithValues()
    {
        var rendered = NotificationTemplateRenderer.Render(
            new NotificationTemplate("Hi {{issue.title}}", "By {{agent}}"),
            new Dictionary<string, string> { ["issue.title"] = "Title", ["agent"] = "Kiro" });

        rendered.Title.Should().Be("Hi Title");
        rendered.Body.Should().Be("By Kiro");
    }

    [Fact]
    public void Render_MissingValue_RendersEmpty()
    {
        var rendered = NotificationTemplateRenderer.Render(
            new NotificationTemplate("{{project}}", "{{issue.id}}"),
            new Dictionary<string, string>());

        rendered.Title.Should().Be("");
        rendered.Body.Should().Be("");
    }

    [Fact]
    public void Render_ValueContainingPlaceholder_StaysLiteral()
    {
        var rendered = NotificationTemplateRenderer.Render(
            new NotificationTemplate("{{issue.title}}", ""),
            new Dictionary<string, string> { ["issue.title"] = "{{project}}" });

        rendered.Title.Should().Be("{{project}}");
    }

    [Fact]
    public void Render_TextThatIsNoPlaceholder_StaysAsItIs()
    {
        var rendered = NotificationTemplateRenderer.Render(
            new NotificationTemplate("{{Issue.Title}}", "{x} {{1a}}"),
            new Dictionary<string, string>());

        rendered.Title.Should().Be("{{Issue.Title}}");
        rendered.Body.Should().Be("{x} {{1a}}");
    }

    [Fact]
    public void Render_TrimsTrailingLineBreak()
    {
        var values = new Dictionary<string, string>(
            NotificationTemplateCatalog.SampleValues(NotificationEventKinds.RunFailed))
        {
            ["failure"] = ""
        };

        var rendered = NotificationTemplateRenderer.Render(
            NotificationTemplateCatalog.Defaults[NotificationEventKinds.RunFailed],
            values);

        rendered.Body.Should().NotEndWith("\n");
        rendered.Body.Should().Be("Implementation for acme/frontend#812 in frontend ended as Draft PR.");
    }

    [Fact]
    public void Render_NormalizesCrLf()
    {
        var rendered = NotificationTemplateRenderer.Render(
            new NotificationTemplate("Title", "a\r\nb"),
            new Dictionary<string, string>());

        rendered.Body.Should().Be("a\nb");
    }

    [Fact]
    public void Render_CutsTitleTo200AndBodyTo1500WithEllipsis()
    {
        var rendered = NotificationTemplateRenderer.Render(
            new NotificationTemplate(new string('t', 250), new string('b', 1800)),
            new Dictionary<string, string>());

        rendered.Title.Length.Should().Be(200);
        rendered.Title.Should().EndWith("…");
        rendered.Body.Length.Should().Be(1500);
        rendered.Body.Should().EndWith("…");
    }

    [Fact]
    public void Cut_ShortText_IsUnchanged()
    {
        NotificationTemplateRenderer.Cut("short", 300).Should().Be("short");
    }

    [Fact]
    public void Cut_LongText_EndsWithEllipsisAtMaxLength()
    {
        var result = NotificationTemplateRenderer.Cut(new string('x', 301), 300);

        result.Length.Should().Be(300);
        result.Should().EndWith("…");
    }

    [Fact]
    public void Cut_DoesNotSplitASurrogatePair()
    {
        var result = NotificationTemplateRenderer.Cut(new string('x', 298) + "😀" + "yy", 300);

        result.Should().Be(new string('x', 298) + "…");
    }

    [Fact]
    public void Cut_MaxLengthOne_ReturnsEllipsis()
    {
        NotificationTemplateRenderer.Cut("ab", 1).Should().Be("…");
    }

    [Fact]
    public void Render_NullValue_RendersEmpty()
    {
        var rendered = NotificationTemplateRenderer.Render(
            new NotificationTemplate("{{project}}", "{{project}}"),
            new Dictionary<string, string> { ["project"] = null! });

        rendered.Title.Should().Be("");
        rendered.Body.Should().Be("");
    }

    [Fact]
    public void ValidateAndRender_NullTitleAndBody_TreatedAsEmpty()
    {
        var template = new NotificationTemplate(null!, null!);

        var errors = NotificationTemplateRenderer.Validate(NotificationEventKinds.RunFailed, template);
        errors.Should().ContainSingle().Which.Should().Be(
            "Template 'run.failed': the title must be 1 to 200 characters.");

        var rendered = NotificationTemplateRenderer.Render(template, new Dictionary<string, string>());
        rendered.Title.Should().Be("");
        rendered.Body.Should().Be("");
    }
}
