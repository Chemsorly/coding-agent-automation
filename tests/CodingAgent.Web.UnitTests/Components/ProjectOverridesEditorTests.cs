using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Tests for the overrides on a project's Settings tab: the list holds what is overridden, "Add override" offers the rest.</summary>
public sealed class ProjectOverridesEditorTests : BunitContext
{
    private PipelineProject _project = new() { Id = "p1", Name = "Shop" };

    private IRenderedComponent<ProjectOverridesEditor> Show(PipelineProject? project = null, bool isGlobalAdmin = true)
    {
        _project = project ?? _project;
        IRenderedComponent<ProjectOverridesEditor>? cut = null;
        cut = Render<ProjectOverridesEditor>(p => p.Add(e => e.Project, _project).Add(e => e.Global, new PipelineConfiguration()).Add(e => e.IsGlobalAdmin, isGlobalAdmin)
            .Add(e => e.ProjectChanged, changed => { _project = changed; cut!.Render(q => q.Add(e => e.Project, changed)); }));
        return cut;
    }

    private static string[] Listed(IRenderedComponent<ProjectOverridesEditor> cut) =>
        cut.FindAll("[data-setting]").Select(e => e.GetAttribute("data-setting")!).ToArray();

    private static string[] Offered(IRenderedComponent<ProjectOverridesEditor> cut) =>
        cut.FindAll("[data-add-setting]").Select(e => e.GetAttribute("data-add-setting")!).ToArray();

    private static void Add(IRenderedComponent<ProjectOverridesEditor> cut, string setting)
    {
        cut.Find("[data-testid=add-override]").Click();
        cut.Find($"[data-add-setting='{setting}']").Click();
    }

    [Fact]
    public void OnlyWhatIsOverridden_IsListed()
    {
        Show().Find("[data-testid=no-overrides]").TextContent.Should().Contain("uses the global defaults");

        var cut = Show(_project with { MaxRetries = 7, TriageReviewEnabled = false });

        Listed(cut).Should().Equal("MaxRetries", "TriageReviewEnabled");
        cut.Find("[data-setting=MaxRetries] .global-default-hint").TextContent.Should().Be("Global: 3");
        cut.Find("[data-setting=MaxRetries] input").GetAttribute("value").Should().Be("7");
    }

    [Fact]
    public void AddOverride_StartsWithTheGlobalValue_AndRemoveEndsIt()
    {
        var cut = Show();

        Add(cut, "MaxRetries");

        _project.MaxRetries.Should().Be(3);
        cut.FindAll("[data-testid=override-picker]").Should().BeEmpty("one setting was picked");
        cut.Find("[data-testid=add-override]").Click();
        Offered(cut).Should().NotContain("MaxRetries").And.Contain("MaxAnalysisRetries");

        cut.Find("[data-setting=MaxRetries] .btn-revert").Click();
        _project.MaxRetries.Should().BeNull();
        Listed(cut).Should().BeEmpty();
    }

    [Fact]
    public void TheSearch_FindsByNameAndGroup()
    {
        var cut = Show();
        cut.Find("[data-testid=add-override]").Click();

        cut.Find("[data-testid=override-search]").Input("ci timeout");
        Offered(cut).Should().Equal("ExternalCiTimeout");
        cut.Find("[data-testid=override-search]").Input("prompts");
        Offered(cut).Should().HaveCount(4);
        cut.Find("[data-testid=override-search]").Input("nothing like it");
        cut.Markup.Should().Contain("No setting matches.");
    }

    [Fact]
    public void EveryOverride_IsAdded_Edited_AndRemovedWithoutATrace()
    {
        var cut = Show();
        foreach (var setting in ProjectOverrides.All.Select(o => o.Setting))
        {
            Add(cut, setting);
            Listed(cut).Should().Equal(setting);
            cut.FindAll($"[data-setting='{setting}'] input, [data-setting='{setting}'] textarea, [data-setting='{setting}'] select")
                .Should().ContainSingle($"{setting} has a field");
            cut.Find($"[data-setting='{setting}'] .btn-revert").Click();
            _project.Should().BeEquivalentTo(new PipelineProject { Id = "p1", Name = "Shop" }, $"removing {setting} leaves nothing behind");
        }
    }

    [Fact]
    public void EachKindOfField_StoresItsValue()
    {
        var cut = Show();
        foreach (var setting in new[] { "AgentTimeout", "CodeReview.FixPrompt", "CodeReview.InlineComments.SeverityThreshold", "TriageReviewEnabled", "BlacklistedPaths" })
            Add(cut, setting);

        cut.Find("[data-setting=AgentTimeout] input").Change("45");
        cut.Find("[data-setting='CodeReview.FixPrompt'] textarea").Change("Fix it");
        cut.Find("[data-setting='CodeReview.InlineComments.SeverityThreshold'] select").Change("Critical");
        cut.Find("[data-setting=TriageReviewEnabled] input").Change(false);
        cut.Find("[data-setting=BlacklistedPaths] input").Change("a/, b/ ,");

        _project.AgentTimeout.Should().Be(TimeSpan.FromMinutes(45));
        _project.CodeReview!.FixPrompt.Should().Be("Fix it");
        _project.CodeReview.InlineComments!.SeverityThreshold.Should().Be(FindingSeverity.Critical);
        _project.TriageReviewEnabled.Should().BeFalse();
        _project.BlacklistedPaths.Should().Equal("a/", "b/");
    }

    [Fact]
    public void AnEmptiedNumber_KeepsTheOverride()
    {
        var cut = Show(_project with { MaxRetries = 7 });

        cut.Find("[data-setting=MaxRetries] input").Change("");

        _project.MaxRetries.Should().Be(7);
        Listed(cut).Should().Equal("MaxRetries");
    }

    [Fact]
    public void AProjectAdmin_SeesButDoesNotChange_WhatIsTheGlobalAdmins()
    {
        var cut = Show(_project with { BrainReadOnly = true }, isGlobalAdmin: false);

        cut.Find("[data-setting=BrainReadOnly] input").HasAttribute("disabled").Should().BeTrue();
        cut.FindAll("[data-setting=BrainReadOnly] .btn-revert").Should().BeEmpty();
        cut.Find("[data-setting=BrainReadOnly]").TextContent.Should().Contain("Only a global admin can change this.");
        cut.Find("[data-testid=add-override]").Click();
        Offered(cut).Should().NotContain("BrainConsolidationReviewEnabled").And.Contain("MaxRetries");
    }
}
