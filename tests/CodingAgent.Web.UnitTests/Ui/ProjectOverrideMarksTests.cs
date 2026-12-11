using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.UnitTests.Ui;

/// <summary>The style rules that mark the global fields a project can override.</summary>
public class ProjectOverrideMarksTests
{
    [Fact]
    public void Build_ShouldSetTheMarkOnTheFieldOfEachGivenSetting()
    {
        var css = ProjectOverrideMarks.Build(["MaxRetries", "CodeReview.MaxIterations"]);

        css.Should().Be("[data-setting=\"MaxRetries\"], [data-setting=\"CodeReview.MaxIterations\"] { --override-mark: \"per project\"; }");
    }

    [Fact]
    public void Build_WithNoSettings_ShouldReturnNoRule()
    {
        ProjectOverrideMarks.Build([]).Should().BeEmpty();
    }

    [Fact]
    public void Css_ShouldMarkEveryOverridableSetting_AndNoOther()
    {
        var overridable = PipelineSettingsValidator.ProjectOverridablePaths();

        overridable.Should().AllSatisfy(path => ProjectOverrideMarks.Css.Should().Contain($"[data-setting=\"{path}\"]"));
        PipelineSettingsValidator.SettingPaths().Except(overridable)
            .Should().AllSatisfy(path => ProjectOverrideMarks.Css.Should().NotContain($"[data-setting=\"{path}\"]"));
    }
}
