using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Ui;

/// <summary>
/// Marks the fields on the global settings pages that a project can override. Each field names its setting in
/// <c>data-setting</c>; the rules built here set <c>--override-mark</c> on the fields of the overridable settings, and
/// cockpit.css shows the mark after their label. The list comes from <see cref="ProjectOverridableAttribute"/>, so a
/// setting that becomes overridable is marked without touching its page.
/// </summary>
public static class ProjectOverrideMarks
{
    /// <summary>The text of the mark, also used by the legend above the marked pages.</summary>
    public const string Label = "per project";

    /// <summary>The style rules for every overridable setting.</summary>
    public static string Css { get; } = Build(PipelineSettingsValidator.ProjectOverridablePaths());

    /// <summary>One rule that sets the mark on the fields of <paramref name="settingPaths"/>; empty for none.</summary>
    public static string Build(IEnumerable<string> settingPaths)
    {
        var selectors = settingPaths.Select(path => $"[data-setting=\"{path}\"]").ToList();
        return selectors.Count == 0 ? "" : $"{string.Join(", ", selectors)} {{ --override-mark: \"{Label}\"; }}";
    }
}
