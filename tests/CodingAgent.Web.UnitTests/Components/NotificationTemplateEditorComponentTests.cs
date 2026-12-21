using AwesomeAssertions;
using Bunit;
using CodingAgent.Contracts.Notifications;
using CodingAgent.Web.Components.Shared;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Spec 059 req 7.2: the shared notification template editor.</summary>
public class NotificationTemplateEditorComponentTests : BunitContext
{
    private const string Kind = NotificationEventKinds.RunFailed;

    private IRenderedComponent<NotificationTemplateEditor> RenderEditor(
        Dictionary<string, NotificationTemplate> overrides,
        Action? onChanged = null) =>
        Render<NotificationTemplateEditor>(p =>
        {
            p.Add(x => x.Kinds, [Kind]);
            p.Add(x => x.Overrides, overrides);
            p.Add(x => x.InheritedLabel, "the built-in default");
            if (onChanged is not null)
                p.Add(x => x.OnChanged, EventCallback.Factory.Create(this, onChanged));
        });

    [Fact]
    public void WhenNoOverride_InheritedLineIsAFormHint()
    {
        var cut = RenderEditor(new Dictionary<string, NotificationTemplate>());

        cut.Find($"[data-testid='template-row-{Kind}'] p.form-hint").TextContent.Should()
            .Be("Uses the built-in default.");
    }

    [Fact]
    public void ShowsThePlaceholdersOfTheEvent()
    {
        var cut = RenderEditor(new Dictionary<string, NotificationTemplate>
        {
            [Kind] = NotificationTemplateCatalog.Defaults[Kind],
        });

        var placeholders = cut.Find($"[data-testid='template-placeholders-{Kind}']");
        placeholders.QuerySelectorAll("code").Select(c => c.TextContent).Should().Equal(
            NotificationTemplateCatalog.PlaceholdersFor(Kind).Select(name => $"{{{{{name}}}}}"));
    }

    [Fact]
    public void Customise_CopiesTheDefault_AndShowsThePreviewWithSampleValues()
    {
        var overrides = new Dictionary<string, NotificationTemplate>();
        var cut = RenderEditor(overrides);

        cut.Find($"[data-testid='template-customise-{Kind}']").Click();

        overrides.Should().ContainKey(Kind);
        overrides[Kind].Should().Be(NotificationTemplateCatalog.Defaults[Kind]);
        var preview = cut.Find($"[data-testid='template-preview-{Kind}']");
        preview.QuerySelector("strong")!.TextContent.Should().Be("Run failed: Add dark mode toggle");
        preview.QuerySelector("pre.notification-preview")!.TextContent.Should()
            .Contain("Implementation for acme/frontend#812 in frontend ended as Draft PR.");
    }

    [Fact]
    public void AnUnknownPlaceholder_ShowsTheValidationText()
    {
        var overrides = new Dictionary<string, NotificationTemplate>
        {
            [Kind] = new("Run failed: {{issue.title}}", "Body {{bogus.placeholder}}"),
        };
        var cut = RenderEditor(overrides);

        cut.Find($"[data-testid='template-errors-{Kind}']").TextContent.Should().Contain("bogus.placeholder");
        cut.Instance.HasErrors().Should().BeTrue();
    }

    [Fact]
    public void ResetToDefault_RemovesTheOverride()
    {
        var overrides = new Dictionary<string, NotificationTemplate>
        {
            [Kind] = NotificationTemplateCatalog.Defaults[Kind],
        };
        var cut = RenderEditor(overrides);

        cut.Find($"[data-testid='template-reset-{Kind}']").Click();

        overrides.Should().BeEmpty();
        cut.Find($"[data-testid='template-customise-{Kind}']").Should().NotBeNull();
        cut.Find($"[data-testid='template-row-{Kind}']").TextContent.Should().Contain("Uses the built-in default.");
        cut.Instance.HasErrors().Should().BeFalse();
    }

    [Fact]
    public void TemplateText_IsRenderedAsText()
    {
        var overrides = new Dictionary<string, NotificationTemplate>
        {
            [Kind] = new("<b>x</b>", "<script>alert(1)</script>"),
        };

        var cut = RenderEditor(overrides);

        cut.Find($"[data-testid='template-preview-{Kind}'] strong").InnerHtml.Should().Be("&lt;b&gt;x&lt;/b&gt;");
        cut.Find($"[data-testid='template-preview-{Kind}'] pre.notification-preview").InnerHtml.Should()
            .Be("&lt;script&gt;alert(1)&lt;/script&gt;");
        cut.FindAll("b").Should().BeEmpty();
        cut.FindAll("script").Should().BeEmpty();
    }

    [Fact]
    public void EveryChange_InvokesOnChanged()
    {
        var overrides = new Dictionary<string, NotificationTemplate>();
        var changes = 0;
        var cut = RenderEditor(overrides, () => changes++);

        cut.Find($"[data-testid='template-customise-{Kind}']").Click();
        changes.Should().Be(1);

        cut.Find($"[data-testid='template-title-{Kind}']").Input("Changed: {{issue.title}}");
        changes.Should().Be(2);
        overrides[Kind].Title.Should().Be("Changed: {{issue.title}}");
        cut.Find($"[data-testid='template-preview-{Kind}'] strong").TextContent.Should().Be("Changed: Add dark mode toggle");

        cut.Find($"[data-testid='template-body-{Kind}']").Input("Changed body");
        changes.Should().Be(3);
        overrides[Kind].Body.Should().Be("Changed body");

        cut.Find($"[data-testid='template-reset-{Kind}']").Click();
        changes.Should().Be(4);
        overrides.Should().BeEmpty();
    }
}
