using System.Text.RegularExpressions;
using AwesomeAssertions;
using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.Services;
using CodingAgent.Web.Ui;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Layout regression guard for issue #4900: the steering field of the repository settings, the Pipelines templates
/// table and the Routes card on Insights. bUnit does not evaluate CSS, so these tests pin the declarations in the
/// stylesheets and on the rendered cell, not what a browser does with them.
/// </summary>
public partial class PageLayoutCssTests
{
    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssCommentPattern();

    [GeneratedRegex(@"(?<selectors>[^{}]+)\{(?<body>[^{}]*)\}")]
    private static partial Regex FlatRulePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    // A comma between two selectors of a list, not one inside ":is(th, td)".
    [GeneratedRegex(@",(?![^()]*\))")]
    private static partial Regex SelectorSeparatorPattern();

    [Fact]
    public void TheSteeringField_HasTheLookOfATextField()
    {
        var declarations = Declarations("app.css", ".repository-settings-editor .form-group textarea");

        declarations.Should().Contain("padding", "8px 12px");
        declarations.Should().Contain("background", "var(--surface)");
        declarations.Should().Contain("color", "var(--text)");
    }

    // app.css resets every margin to zero, so without these the heading and the labels stick to what is above them.
    [Theory]
    [InlineData(".repository-settings-editor > h4", "margin", "18px 0 4px")]
    [InlineData(".repository-settings-editor > h4", "font-size", "14px")]
    [InlineData(".repository-settings-editor > .form-hint", "margin", "0 0 12px")]
    [InlineData(".repository-settings-editor > .form-group", "margin-bottom", "12px")]
    [InlineData(".repository-settings-editor > .form-group:last-child", "margin-top", "14px")]
    [InlineData(".repository-settings-editor .form-group textarea", "width", "100%")]
    [InlineData(".repository-settings-editor .form-group textarea", "border", "1px solid var(--border)")]
    [InlineData(".repository-settings-editor .form-group textarea", "font-family", "var(--font-mono)")]
    [InlineData(".repository-settings-editor .form-group textarea:focus", "border-color", "var(--accent)")]
    public void TheRepositorySettings_AreSpacedAndTheirSteeringFieldIsStyled(string selector, string property, string value)
    {
        Declarations("app.css", selector).Should().Contain(property, value);
    }

    [Fact]
    public void AFeatureBadge_NeverBreaks()
    {
        Declarations("app.css", ".feature-badge").Should().Contain("white-space", "nowrap",
            "in a narrow column the badge 'Decomp' broke in two");
    }

    [Fact]
    public void ThePipelinesTable_FitsItsCard()
    {
        Declarations("cockpit.css", ".cockpit .template-table td:nth-child(-n+2)")
            .Should().Contain("min-width", "112px");
    }

    // The selector leaves the expanded feature row out, so that row keeps its zero padding.
    [Theory]
    [InlineData("padding-left")]
    [InlineData("padding-right")]
    public void TheCellsOfThePipelinesTable_HaveNarrowSidePadding(string property)
    {
        Declarations("cockpit.css", ".cockpit .template-table tr:not(.feature-config-row) > :is(th, td)")
            .Should().Contain(property, "7px");
    }

    // .monitoring-table cells are nowrap, so the route pushed the last columns out of the card.
    [Fact]
    public void TheRouteOnInsights_Wraps()
    {
        var run = new PipelineRunSummary
        {
            RunId = "run-1",
            IssueIdentifier = "1",
            IssueTitle = "t",
            FinalStep = PipelineStep.Completed,
            Outcome = RunOutcome.Succeeded,
            StartedAtOffset = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtOffset = DateTimeOffset.UtcNow,
            InitiatedBy = "manual",
            AgentProfileName = "claude",
            ModelName = "opus",
            AgentEffort = "auto",
        };
        var history = new Mock<IUiRunClient>();
        history.Setup(c => c.GetRunHistoryAsync(It.IsAny<RunHistoryQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PagedResult<PipelineRunSummary> { Items = [run], Page = 1, PageSize = 500, HasMore = false });
        using var context = new BunitContext();
        context.Services.AddSingleton(history.Object);
        context.Services.AddSingleton(new CockpitState());
        context.Services.AddSingleton(Mock.Of<IJSRuntime>());

        var cut = context.Render<Insights>();

        var cell = cut.Find("[data-testid='insights-route-row'] > td");
        cell.TextContent.Should().Contain("claude · opus · auto");
        cell.GetAttribute("style").Should().MatchRegex(@"white-space:\s*normal");
    }

    // Every declaration of every rule in the stylesheet whose selector list names this selector.
    private static Dictionary<string, string> Declarations(string fileName, string selector)
    {
        var wanted = Normalize(selector);
        var css = CssCommentPattern().Replace(File.ReadAllText(FindSourceFile("CodingAgent.Web", "wwwroot", "css", fileName)), "");
        var declarations = FlatRulePattern().Matches(css)
            .Where(rule => SelectorSeparatorPattern().Split(rule.Groups["selectors"].Value).Select(Normalize).Contains(wanted))
            .SelectMany(rule => rule.Groups["body"].Value.Split(';'))
            .Select(declaration => declaration.Split(':', 2))
            .Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0].Trim())
            .ToDictionary(g => g.Key, g => Normalize(g.Last()[1]));
        declarations.Should().NotBeEmpty($"a rule for '{wanted}' must exist in {fileName}");
        return declarations;
    }

    private static string Normalize(string text) => WhitespacePattern().Replace(text.Trim(), " ");

    private static string FindSourceFile(params string[] segments)
    {
        var relative = Path.Combine(["src", .. segments]);
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(PageLayoutCssTests).Assembly.Location)!);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate {relative} above the test output directory.");
    }
}
