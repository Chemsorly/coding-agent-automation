using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// CSS regression guard for issue #4205. bUnit does not evaluate CSS, so these tests read
/// <c>cockpit.css</c> and pin the rules that keep the Work and Runs rows identifiable on tablet widths
/// and keep the top bar and page header inside the viewport on a phone.
/// </summary>
public partial class CockpitLayoutResponsiveCssTests
{
    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssCommentPattern();

    [GeneratedRegex(@"@media\s*(?<condition>\([^)]*\))\s*\{")]
    private static partial Regex MediaOpenPattern();

    [GeneratedRegex(@"(?<selectors>[^{}]+)\{(?<body>[^{}]*)\}")]
    private static partial Regex FlatRulePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    private sealed record Rule(IReadOnlyList<string> Selectors, IDictionary<string, string> Declarations);

    private sealed record MediaBlock(string Condition, string Body);

    private static readonly Lazy<string> Css = new(() =>
        CssCommentPattern().Replace(File.ReadAllText(FindSourceFile("CodingAgent.Web", "wwwroot", "css", "cockpit.css")), ""));

    [Fact]
    public void RunsTitleCell_KeepsTheDesktopEllipsisRule()
    {
        var rule = FindRule(Rules(WithoutMediaBlocks(Css.Value)), ".cockpit .runs-title-cell");

        rule.Declarations.Should().Contain("overflow", "hidden");
        rule.Declarations.Should().Contain("text-overflow", "ellipsis");
        rule.Declarations.Should().Contain("max-width", "0",
            "above 1024px the Run column takes the spare width and truncates, as the inline style did");
    }

    [Fact]
    public void WorkIssueColumn_KeepsTheDesktopSpareWidthRule()
    {
        var rule = FindRule(Rules(WithoutMediaBlocks(Css.Value)), ".cockpit .work-table td:first-child");

        rule.Declarations.Should().Contain("width", "100%",
            "above 1024px the Issue column takes the spare width so Cancel/Remove stay in view at 1440px");
        rule.Declarations.Should().Contain("max-width", "0");
    }

    [Fact]
    public void WorkQueue_IssueColumn_KeepsARealWidth()
    {
        var rules = Rules(WithoutMediaBlocks(Css.Value));

        var issue = FindRule(rules, ".cockpit .work-queue-table td:first-child");
        issue.Declarations.Should().Contain("max-width", "none");
        issue.Declarations.Should().Contain("min-width", "240px");
        issue.Declarations.Should().Contain("white-space", "normal");
        issue.Declarations.Should().Contain("overflow-wrap", "anywhere");

        var spareWidthRule = Regex.Match(Css.Value, @"\.cockpit \.work-table td:first-child\s*\{");
        spareWidthRule.Success.Should().BeTrue();
        Regex.Match(Css.Value, @"\.cockpit \.work-queue-table td:first-child\s*\{").Index.Should().BeGreaterThan(
            spareWidthRule.Index, "both have the same specificity, so only the later rule undoes max-width: 0");

        var project = FindRule(rules, ".cockpit .work-queue-table td:nth-child(3)");
        project.Declarations.Should().Contain("white-space", "normal");
        project.Declarations.Should().Contain("min-width", "120px");

        var waitingText = FindRule(rules, ".cockpit .work-waiting-text");
        waitingText.Declarations.Should().Contain("display", "-webkit-box");
        waitingText.Declarations.Should().Contain("-webkit-box-orient", "vertical");
        waitingText.Declarations.Should().Contain("-webkit-line-clamp", "2");
        waitingText.Declarations.Should().Contain("overflow", "hidden");
        waitingText.Declarations.Should().Contain("white-space", "normal");

        var waitingCell = FindRule(rules, ".cockpit .work-waiting");
        waitingCell.Declarations.Should().Contain("min-width", "160px");
        waitingCell.Declarations.Should().Contain("max-width", "190px");
    }

    [Fact]
    public void TabletBlock_LetsTheIdentityColumnsKeepARealWidthAndWrap()
    {
        var block = MediaBlocks(Css.Value).Single(b =>
            b.Condition == "(max-width: 1024px)" && b.Body.Contains(".cockpit .runs-title-cell"));

        var rule = FindRule(Rules(block.Body), ".cockpit .runs-title-cell");

        rule.Selectors.Should().Contain(".cockpit .work-table td:first-child",
            "the Work issue column collapses the same way as the Runs title column");
        rule.Declarations.Should().Contain("width", "auto");
        rule.Declarations.Should().Contain("max-width", "none");
        rule.Declarations.Should().Contain("min-width", "240px");
        rule.Declarations.Should().Contain("white-space", "normal");
    }

    [Fact]
    public void TabletBlock_FollowsTheDesktopRules_SoItWinsAtEqualSpecificity()
    {
        var css = Css.Value;
        var tablet = MediaOpenPattern().Matches(css)
            .Single(m => m.Groups["condition"].Value == "(max-width: 1024px)" && ClosingBodyOf(css, m).Contains(".cockpit .runs-title-cell"));

        DesktopRule(@"\.cockpit \.work-table td:first-child\s*\{").Index.Should().BeLessThan(tablet.Index,
            "the media block repeats the selector of the base rule and relies on coming after it");
        DesktopRule(@"\.cockpit \.runs-title-cell\s*\{").Index.Should().BeLessThan(tablet.Index,
            "the media block repeats the selector of the base rule and relies on coming after it");

        Match DesktopRule(string pattern)
        {
            var match = Regex.Match(css, pattern);
            match.Success.Should().BeTrue($"the base rule '{pattern}' must exist in cockpit.css for the media block to override");
            return match;
        }
    }

    [Fact]
    public void PhoneBlock_WrapsThePageHeaderActions()
    {
        var rule = FindRule(Rules(PhoneBlock().Body), ".cockpit-page-header > :last-child");

        rule.Declarations.Should().Contain("flex-wrap", "wrap");
        rule.Declarations.Should().Contain("min-width", "0");
        rule.Declarations.Should().Contain("max-width", "100%");
    }

    [Fact]
    public void PhoneBlock_KeepsTheAttentionBadgeOnOneLine()
    {
        var rule = FindRule(Rules(PhoneBlock().Body), ".cockpit-attention");

        rule.Declarations.Should().Contain("white-space", "nowrap");
    }

    [Fact]
    public void PhoneBlock_TheDispatchDrawer_TakesTheWholeWidth()
    {
        var rules = Rules(PhoneBlock().Body);
        var drawer = FindRule(rules, ".dispatch-drawer");

        drawer.Declarations.Should().Contain("width", "100vw");
        drawer.Declarations.Should().Contain("right", "-100vw");
        FindRule(rules, ".dispatch-drawer:not(.open)").Declarations.Should().Contain("box-shadow", "none");

        // The base rules are in app.css. The phone rule has their specificity, so cockpit.css must be linked later.
        var host = File.ReadAllText(FindSourceFile("CodingAgent.Web", "Components", "App.razor"));
        var appLink = host.IndexOf("href=\"css/app.css\"", StringComparison.Ordinal);
        appLink.Should().NotBe(-1);
        host.IndexOf("href=\"css/cockpit.css\"", StringComparison.Ordinal).Should().BeGreaterThan(appLink);

        var appCss = CssCommentPattern().Replace(
            File.ReadAllText(FindSourceFile("CodingAgent.Web", "wwwroot", "css", "app.css")), "");
        FindRule(Rules(appCss), ".dispatch-drawer.open").Declarations.Should().Contain("right", "0",
            "the more specific rule still opens the drawer on a phone");
    }

    [Fact]
    public void PhoneBlock_TheCredentialMenu_StaysInsideTheScreen()
    {
        var menu = FindRule(Rules(PhoneBlock().Body), ".credential-pill-panel");

        menu.Declarations.Should().Contain("position", "fixed");
        menu.Declarations.Should().Contain("left", "12px");
        menu.Declarations.Should().Contain("right", "12px");
        menu.Declarations.Should().Contain("min-width", "0");
        menu.Declarations.Should().Contain("top", "52px",
            "the base rule's top: calc(100% + 6px) would put a fixed menu below the screen");

        var css = Css.Value;
        var phone = MediaOpenPattern().Matches(css).Single(m =>
            m.Groups["condition"].Value == "(max-width: 640px)" && ClosingBodyOf(css, m).Contains(".cockpit-sidebar.is-open"));
        var baseRule = Regex.Match(css, @"\.credential-pill-panel\s*\{");
        baseRule.Success.Should().BeTrue();
        baseRule.Index.Should().BeLessThan(phone.Index,
            "the phone rule has the specificity of the base rule and relies on coming after it");
    }

    [Fact]
    public void PhoneBlock_HidesTheBadgeWordsAndTheUserName_WithCssOnly()
    {
        var rule = FindRule(Rules(PhoneBlock().Body), ".cockpit-attention-label");

        rule.Selectors.Should().Contain(".cockpit-user-name");
        rule.Declarations.Should().Contain("display", "none");
    }

    [Fact]
    public void PhoneBlock_LetsTheProjectSwitcherGrowIntoTheFreedSpace()
    {
        var rule = FindRule(Rules(PhoneBlock().Body), ".cockpit-project-switcher");

        rule.Declarations.Should().Contain("flex", "1 1 auto");
    }

    [Fact]
    public void TabletBlock_ClosesTheSettingsMenuUntilItIsOpened()
    {
        var block = MediaBlocks(Css.Value).Single(b => b.Body.Contains(".cockpit .settings-tree-toggle"));

        block.Condition.Should().Be("(max-width: 768px)");
        FindRule(Rules(block.Body), ".cockpit .settings-tree-toggle").Declarations.Should().Contain("display", "flex");
        FindRule(Rules(block.Body), ".cockpit .settings-tree:not(.is-open) .tree-group").Declarations.Should().Contain("display", "none");
        FindRule(Rules(WithoutMediaBlocks(Css.Value)), ".cockpit .settings-tree-toggle").Declarations.Should().Contain("display", "none",
            "beside the content the whole menu is always in view");

        var css = Css.Value;
        var tablet = MediaOpenPattern().Matches(css)
            .Single(m => ClosingBodyOf(css, m).Contains(".cockpit .settings-tree-toggle"));
        Regex.Match(css, @"\.cockpit \.settings-tree-toggle\s*\{").Index.Should().BeLessThan(tablet.Index,
            "both rules have the same specificity, so display: flex wins only when the base rule comes first");
    }

    [Fact]
    public void TabletBlock_KeepsTheRowActionOfTheWorkTablesInView()
    {
        var block = MediaBlocks(Css.Value).Single(b => b.Body.Contains(".cockpit .work-table :is(th, td):last-child"));

        block.Condition.Should().Be("(max-width: 1024px)");
        block.Body.Should().Contain("position: sticky").And.Contain("right: 0").And.Contain("background: var(--surface)")
            .And.Contain("box-shadow: -1px 0 0 var(--border)", "the line marks where the columns scroll behind the action");

        var table = FindRule(Rules(block.Body), ".cockpit .work-table");
        table.Declarations.Should().Contain("border-collapse", "separate", "a collapsed table draws no box-shadow on its cells");
        table.Declarations.Should().Contain("border-spacing", "0", "the row borders stay unbroken");
    }

    [Fact]
    public void PhoneBlock_LetsTheCancelQuestionWrapInTheActionCell()
    {
        var rules = Rules(PhoneBlock().Body);

        var cell = FindRule(rules, ".cockpit .work-table td:last-child:has(> span)");
        cell.Declarations.Should().Contain("white-space", "normal", "the question must not cover the issue or leave Yes/No off-screen");
        cell.Declarations.Should().Contain("min-width", "96px", "the column would otherwise shrink to the width of one button");

        var question = FindRule(rules, ".cockpit .work-table td:last-child > span");
        question.Declarations.Should().Contain("overflow-wrap", "anywhere", "a triage id is one long word");
    }

    [Fact]
    public void PhoneBlock_LeavesRoomBesideTheIdentityColumns()
    {
        var rule = FindRule(Rules(PhoneBlock().Body), ".cockpit .runs-title-cell");

        rule.Selectors.Should().Contain(".cockpit .work-table td:first-child");
        rule.Declarations.Should().Contain("min-width", "200px", "at 360px the result or the row action fits next to it");
        rule.Declarations.Should().Contain("overflow-wrap", "anywhere", "one long word in a title would widen the column again");
    }

    [Fact]
    public void NarrowTables_ScrollInsteadOfBreakingEveryWord()
    {
        FindRule(Rules(PhoneBlock().Body), ".cockpit [data-testid=\"triage-investigated\"] .triage-report-table").Declarations.Should().Contain("min-width", "820px");
        FindRule(Rules(WithoutMediaBlocks(Css.Value)), ".cockpit .insights-routes-table td:first-child").Declarations.Should().Contain("min-width", "200px");
    }

    [Fact]
    public void TheProjectSwitcherIcon_KeepsItsSize()
    {
        FindRule(Rules(WithoutMediaBlocks(Css.Value)), ".cockpit-project-switcher .icon").Declarations.Should().Contain("flex-shrink", "0");
    }

    // The sidebar drawer rules identify the page-chrome block; a second ≤640px block holds the triage rules.
    private static MediaBlock PhoneBlock() =>
        MediaBlocks(Css.Value).Single(b => b.Condition == "(max-width: 640px)" && b.Body.Contains(".cockpit-sidebar.is-open"));

    private static Rule FindRule(IEnumerable<Rule> rules, string selector)
    {
        var matches = rules.Where(r => r.Selectors.Contains(selector)).ToList();
        matches.Should().NotBeEmpty($"a rule for '{selector}' must exist");
        return matches[^1];
    }

    private static IReadOnlyList<Rule> Rules(string css) =>
        FlatRulePattern().Matches(css)
            .Select(m => new Rule(
                m.Groups["selectors"].Value.Split(',').Select(Normalize).Where(s => s.Length > 0).ToList(),
                m.Groups["body"].Value.Split(';')
                    .Select(d => d.Split(':', 2))
                    .Where(parts => parts.Length == 2)
                    .GroupBy(parts => parts[0].Trim())
                    .ToDictionary(g => g.Key, g => Normalize(g.Last()[1]))))
            .ToList();

    private static string Normalize(string text) => WhitespacePattern().Replace(text.Trim(), " ");

    private static IReadOnlyList<MediaBlock> MediaBlocks(string css)
    {
        var blocks = new List<MediaBlock>();
        foreach (Match open in MediaOpenPattern().Matches(css))
        {
            blocks.Add(new MediaBlock(Normalize(open.Groups["condition"].Value), ClosingBodyOf(css, open)));
        }
        return blocks;
    }

    private static string ClosingBodyOf(string css, Match open)
    {
        var start = open.Index + open.Length;
        return css[start..ClosingBrace(css, start)];
    }

    private static string WithoutMediaBlocks(string css)
    {
        var result = new System.Text.StringBuilder();
        var position = 0;
        foreach (Match open in MediaOpenPattern().Matches(css))
        {
            if (open.Index < position) continue;
            result.Append(css, position, open.Index - position);
            position = ClosingBrace(css, open.Index + open.Length) + 1;
        }
        result.Append(css, position, css.Length - position);
        return result.ToString();
    }

    /// <summary>Index of the brace that closes the block whose opening brace precedes <paramref name="start"/>.</summary>
    private static int ClosingBrace(string css, int start)
    {
        var depth = 1;
        for (var i = start; i < css.Length; i++)
        {
            if (css[i] == '{') depth++;
            else if (css[i] == '}' && --depth == 0) return i;
        }
        throw new InvalidOperationException("cockpit.css has an unbalanced @media block.");
    }

    private static string FindSourceFile(params string[] segments)
    {
        var relative = Path.Combine(["src", .. segments]);
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(CockpitLayoutResponsiveCssTests).Assembly.Location)!);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate {relative} above the test output directory.");
    }
}
