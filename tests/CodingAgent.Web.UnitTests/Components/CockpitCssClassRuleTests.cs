using System.Text.RegularExpressions;

namespace CodingAgent.Web.UnitTests.Components;

public class CockpitCssClassRuleTests
{
    [Theory]
    [InlineData("step-running")]
    [InlineData("summary-failure-callout")]
    [InlineData("agent-detail-warning")]
    [InlineData("cockpit-banner")]
    [InlineData("new-version-banner")]
    [InlineData("cockpit-link-btn")]
    [InlineData("notification-template-row")]
    [InlineData("notification-preview")]
    [InlineData("capacity-total-row")]
    public void Stylesheets_DefineARuleForTheClass(string className)
    {
        var (fileName, selector, declarations) = className switch
        {
            "step-running" => ("app.css", ".step-badge.step-running", "background: var(--bg-info); color: var(--accent-light)"),
            "summary-failure-callout" => ("cockpit.css", ".summary-failure-callout", "display: flex; align-items: flex-start; gap: 8px; background: var(--error-bg); color: var(--error)"),
            "agent-detail-warning" => ("cockpit.css", ".agent-detail-warning", "display: flex; align-items: center; gap: 8px; background: var(--warning-bg); color: var(--text)"),
            "cockpit-banner" => ("cockpit.css", ".cockpit-banner", "display: flex; align-items: center; gap: 12px; flex-wrap: wrap"),
            "new-version-banner" => ("cockpit.css", ".new-version-banner", "background: var(--bg-info); border: 1px solid var(--accent)"),
            "cockpit-link-btn" => ("cockpit.css", ".cockpit-link-btn", "background: none; border: 0; padding: 0; font: inherit; color: var(--accent); cursor: pointer"),
            "notification-template-row" => ("app.css", ".notification-template-row", "display: flex; flex-direction: column; border-top: 1px solid var(--border)"),
            "notification-preview" => ("app.css", ".notification-preview", "white-space: pre-wrap; font-family: inherit"),
            "capacity-total-row" => ("cockpit.css", ".cockpit .capacity-table tr.capacity-total-row td", "background: var(--surface-alt); border-bottom: 2px solid var(--ctl-border); font-weight: 600"),
            _ => throw new ArgumentOutOfRangeException(nameof(className)),
        };

        var css = Regex.Replace(File.ReadAllText(FindCss(fileName)), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var rule = Regex.Match(css, $@"(?m)^{Regex.Escape(selector)}\s*\{{(?<body>[^}}]*)\}}");
        Assert.True(rule.Success, $"{fileName} has no top-level {selector} rule.");

        var body = Regex.Replace(rule.Groups["body"].Value, @"\s+", "");
        foreach (var declaration in declarations.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var normalized = Regex.Replace(declaration, @"\s+", "");
            Assert.True(body.Contains(normalized, StringComparison.Ordinal),
                $"{selector} lacks '{declaration}'.");
        }
    }

    [Fact]
    public void MonitoringStep_HasANeutralDefault_ThatTheRulesPerStepOverride()
    {
        var css = Regex.Replace(File.ReadAllText(FindCss("app.css")), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var rule = Regex.Match(css, @"(?m)^\.monitoring-step\s*\{(?<body>[^}]*)\}");
        Assert.True(rule.Success, "app.css has no top-level .monitoring-step rule.");

        var body = rule.Groups["body"].Value;
        Assert.Contains("background: var(--surface-alt);", body, StringComparison.Ordinal);
        Assert.Contains("color: var(--text-muted);", body, StringComparison.Ordinal);

        // Both have the same specificity: a rule per step keeps its colours only because it comes later.
        var firstStepRule = css.IndexOf(".monitoring-step-", StringComparison.Ordinal);
        Assert.True(firstStepRule > rule.Index, "The .monitoring-step rule must come before the rules per step.");
    }

    private static string FindCss(string fileName)
    {
        const string relative = "src/CodingAgent.Web/wwwroot/css";
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, relative, fileName)))
        {
            dir = dir.Parent;
        }

        return dir is not null
            ? Path.Combine(dir.FullName, relative, fileName)
            : throw new FileNotFoundException($"CSS file '{fileName}' was not found under '{relative}'.");
    }
}
