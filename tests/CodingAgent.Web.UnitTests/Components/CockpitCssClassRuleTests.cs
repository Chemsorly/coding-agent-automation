using System.Text.RegularExpressions;
using Bunit;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Ui;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

public class CockpitCssClassRuleTests
{
    // These names are hooks for tests or scripts, or mark markup that needs no style of its own.
    private static readonly HashSet<string> ClassesWithoutARule = new(StringComparer.Ordinal)
    {
        "credential-usage-label",
        "drawer-label-filter",
        "fleet-work-cell",
        "project-group",
        "project-group-header",
        "project-review",
        "projects-actions-cell",
        "reload",
        "runs-duration-cell",
        "secret-key-readonly",
        "secret-value-masked",
        "template-move-select",
    };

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
    [InlineData("consolidation-cards")]
    [InlineData("feedback-list-section")]
    [InlineData("project-tabs")]
    [InlineData("settings-status-toast")]
    [InlineData("agent-toast-stack")]
    [InlineData("toast-message")]
    [InlineData("status-error")]
    [InlineData("cockpit-segmented")]
    [InlineData("settings-readonly-row")]
    [InlineData("triage-kv")]
    [InlineData("feature-config-toggle")]
    [InlineData("status-success")]
    [InlineData("settings-status")]
    [InlineData("cockpit-seg-btn")]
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
            "consolidation-cards" => ("app.css", ".consolidation-cards", "grid-template-columns: repeat(auto-fill, minmax(min(360px, 100%), 1fr))"),
            "feedback-list-section" => ("app.css", ".feedback-list-section li", "overflow-wrap: anywhere"),
            "project-tabs" => ("app.css", ".project-tabs", "flex-wrap: wrap"),
            "settings-status-toast" => ("app.css", ".settings-status-toast", "max-width: calc(100vw - 40px); overflow-wrap: anywhere"),
            "agent-toast-stack" => ("app.css", ".agent-toast-stack", "max-width: calc(100vw - 40px)"),
            "toast-message" => ("app.css", ".toast-message", "overflow-wrap: anywhere"),
            "status-error" => ("app.css", ".settings-status-toast.status-error", "background: linear-gradient(var(--bg-error), var(--bg-error)), var(--surface)"),
            "cockpit-segmented" => ("cockpit.css", ".cockpit-segmented", "max-width: 100%; overflow-x: auto"),
            "settings-readonly-row" => ("cockpit.css", ".settings-readonly-row > select", "min-width: 0; max-width: 100%"),
            "triage-kv" => ("cockpit.css", "[data-testid=\"triage-checks-by-source\"] .triage-kv > span:first-child", "flex: 1 1 0; min-width: 40%; overflow-wrap: anywhere"),
            "feature-config-toggle" => ("cockpit.css", ".cockpit .routing-switches .feature-config-toggle", "white-space: normal"),
            "status-success" => ("app.css", ".settings-status-toast.status-success", "background: linear-gradient(var(--bg-success), var(--bg-success)), var(--surface)"),
            "settings-status" => ("app.css", ".agent-toast-stack .settings-status", "max-width: 100%"),
            // The segmented container scrolls, so it clips a ring drawn outside its buttons: the ring goes inside.
            "cockpit-seg-btn" => ("cockpit.css", ".cockpit-seg-btn:focus-visible", "outline-offset: -2px"),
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

    // Whole lines: a check for "color: #5319e7" alone would also be satisfied by "border-color: #5319e7".
    [Theory]
    [InlineData(".label-agent-state-epic { background: rgba(83, 25, 231, 0.18); color: var(--accent-light); border-color: #5319e7; }")]
    [InlineData("[data-theme=\"light\"] .label-agent-state-epic { color: #5319e7; border-color: #5319e7; }")]
    public void EpicInProgressLabel_HasARuleForEachTheme(string rule)
    {
        var lines = File.ReadAllLines(FindCss("app.css"));

        Assert.Single(lines, line => line == rule);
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

    [Fact]
    public void PipelineSidebar_HasNoHeightLimit()
    {
        // Its card hides what overflows, so a limit cuts off the later phases and the Cancel button without a way to scroll.
        var css = Regex.Replace(File.ReadAllText(FindCss("app.css")), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var rules = Regex.Matches(css, @"(?m)^\s*\.pipeline-sidebar\s*\{(?<body>[^}]*)\}");

        Assert.NotEmpty(rules);
        Assert.All(rules, rule => Assert.DoesNotContain("max-height", rule.Groups["body"].Value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ModelListsTable_IsTheOnlyChildOfItsScrollWrapper()
    {
        var settings = new Mock<IUiSettingsClient>();
        settings.Setup(s => s.GetAgentRoutingAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new UiAgentRoutingPage(new AgentRouting(), [], []));
        settings.Setup(s => s.GetPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
        await using var context = new BunitContext();

        var cut = context.Render<AgentRoutingSection>(p => p
            .Add(s => s.SettingsClient, settings.Object)
            .Add(s => s.ModelListClient, Mock.Of<IUiModelListClient>()));

        // The wrapper rules match a direct child of the section, and the timeout field stays outside the wrapper.
        var wrap = cut.Find("[data-testid='model-lists-section'] > .monitoring-table-wrap");
        Assert.Equal("model-lists-table", Assert.Single(wrap.Children).GetAttribute("data-testid"));
    }

    [Fact]
    public void EveryLiteralClass_HasARule()
    {
        var src = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(FindCss("app.css"))!, "..", "..", ".."));
        string[] projects = [Path.Combine(src, "CodingAgent.Web.Client"), Path.Combine(src, "CodingAgent.Web")];

        var styled = projects.SelectMany(project => SourceFiles(project, "*.razor.css"))
            .Append(FindCss("app.css"))
            .Append(FindCss("cockpit.css"))
            .Select(file => Regex.Replace(File.ReadAllText(file), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline))
            // Selectors only, the text before a "{": a URL in a declaration would otherwise count as a class.
            .SelectMany(css => Regex.Matches(css, @"[^{};]+(?=\{)"))
            .SelectMany(selector => Regex.Matches(selector.Value, @"\.(?<name>-?[A-Za-z_][\w-]*)"))
            .Select(match => match.Groups["name"].Value)
            .ToHashSet(StringComparer.Ordinal);

        // An attribute with an "@" is built at run time and stays out.
        var used = projects.SelectMany(project => SourceFiles(project, "*.razor"))
            .SelectMany(file => Regex.Matches(File.ReadAllText(file), @"(?<![\w-])class=""(?<names>[^""@]*)""")
                .SelectMany(match => match.Groups["names"].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Select(name => (Name: name, File: Path.GetRelativePath(src, file))))
            .ToList();
        Assert.NotEmpty(used);

        var missing = used
            .Where(use => !styled.Contains(use.Name) && !ClassesWithoutARule.Contains(use.Name))
            .GroupBy(use => use.Name, StringComparer.Ordinal)
            .OrderBy(uses => uses.Key, StringComparer.Ordinal)
            .Select(uses => $"{uses.Key} ({uses.First().File})")
            .ToList();
        Assert.True(missing.Count == 0, $"Classes without a CSS rule: {string.Join(", ", missing)}");
    }

    private static IEnumerable<string> SourceFiles(string project, string pattern) =>
        Directory.EnumerateFiles(project, pattern, SearchOption.AllDirectories)
            .Where(file => !Path.GetRelativePath(project, file).Split(Path.DirectorySeparatorChar)
                .Any(folder => folder is "bin" or "obj"));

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
