using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Shared;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Spec 058 D5, req 3.1–3.5, DD8, review-1 S1: the model picker offers auto, the tool's entries and Custom…, keeps a
/// value that is not an option, and takes any value set on its select as-is.
/// </summary>
public class ModelPickerComponentTests : BunitContext
{
    private static readonly IReadOnlyList<AgentModelEntry> Entries =
    [
        new("sonnet", "Sonnet → claude-sonnet-5-5"),
        new("claude-sonnet-5-5", null),
    ];

    private string? _changed;

    private IRenderedComponent<ModelPicker> RenderPicker(string value, string? emptyOptionText = null) =>
        Render<ModelPicker>(p => p
            .Add(s => s.Value, value)
            .Add(s => s.ValueChanged, (string v) => _changed = v)
            .Add(s => s.Entries, Entries)
            .Add(s => s.EmptyOptionText, emptyOptionText)
            .Add(s => s.TestId, "route-model-default")
            .Add(s => s.AriaLabel, "Model for Default"));

    [Fact]
    public void ItOffersAutoTheEntriesWithTheirLabels_AndCustom_Req3_1()
    {
        var cut = RenderPicker("auto");

        cut.FindAll("option").Select(o => (o.GetAttribute("value"), o.TextContent.Trim())).Should().Equal(
            ("auto", "auto (the tool chooses)"),
            ("sonnet", "sonnet — Sonnet → claude-sonnet-5-5"),
            ("claude-sonnet-5-5", "claude-sonnet-5-5"),
            (ModelPicker.CustomSentinel, "Custom…"));
        cut.Find("select").GetAttribute("aria-label").Should().Be("Model for Default");
        cut.FindAll("[data-testid='route-model-default-custom']").Should().BeEmpty();
    }

    [Fact]
    public void SelectingAnEntry_RaisesValueChanged_Req3_1()
    {
        var cut = RenderPicker("auto");

        cut.Find("select").Change("sonnet");

        _changed.Should().Be("sonnet");
    }

    [Fact]
    public void AValueNotAmongTheEntries_IsTheSelectedExtraOption_AndTheCustomFieldShowsIt_Req3_4()
    {
        var cut = RenderPicker("claude-opus-4-8");

        cut.Find("select").GetAttribute("value").Should().Be("claude-opus-4-8");
        cut.Find("option[selected]").GetAttribute("value").Should().Be("claude-opus-4-8");
        cut.Find("[data-testid='route-model-default-custom']").GetAttribute("value").Should().Be("claude-opus-4-8");
    }

    [Fact]
    public void ChoosingCustom_ShowsTheTextField_WithoutChangingTheValue_Req3_1()
    {
        var cut = RenderPicker("sonnet");

        cut.Find("select").Change(ModelPicker.CustomSentinel);

        _changed.Should().BeNull("Custom… alone changes nothing");
        cut.Find("[data-testid='route-model-default-custom']").Change("my-model");
        _changed.Should().Be("my-model");
    }

    // Review-1 S1: a value set on the select that is not an option becomes the model as-is.
    [Fact]
    public void AnyOtherValueSetOnTheSelect_BecomesTheModelAsIs_ReviewS1()
    {
        var cut = RenderPicker("auto");

        cut.Find("select").Change("x");

        _changed.Should().Be("x");
    }

    [Fact]
    public void TheLightVariant_OffersSameAsAboveFirst_AndMapsItToEmpty_Req3_2()
    {
        var cut = RenderPicker("sonnet", emptyOptionText: "light: same as above");

        var first = cut.FindAll("option")[0];
        first.GetAttribute("value").Should().BeEmpty();
        first.TextContent.Should().Be("light: same as above");
        cut.Find("select").Change("");
        _changed.Should().Be("");
    }

    [Fact]
    public void AnEmptyLightValue_SelectsSameAsAbove_WithoutTheCustomField_Req3_2()
    {
        var cut = RenderPicker("", emptyOptionText: "light: same as above");

        cut.Find("select").GetAttribute("value").Should().BeEmpty();
        cut.FindAll("[data-testid='route-model-default-custom']").Should().BeEmpty();
    }
}
