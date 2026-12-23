using System.Text.RegularExpressions;
using AwesomeAssertions;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// CSS regression guard for issue #4894. bUnit does not evaluate CSS, so these tests read <c>cockpit.css</c> and pin
/// the declarations that keep Pause and Resume of the credentials card (Settings → Agents → Credentials and Fleet)
/// inside the card: the pause reason wraps, the State column keeps a readable width and the usage pill stays on one
/// line. They pin the declarations, not what a browser does with them.
/// </summary>
public partial class CredentialsTableCssTests
{
    [GeneratedRegex(@"/\*.*?\*/", RegexOptions.Singleline)]
    private static partial Regex CssCommentPattern();

    [GeneratedRegex(@"(?<selectors>[^{}]+)\{(?<body>[^{}]*)\}")]
    private static partial Regex FlatRulePattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespacePattern();

    private static readonly Lazy<IReadOnlyList<(IReadOnlyList<string> Selectors, IReadOnlyList<(string Name, string Value)> Declarations)>> Rules = new(() =>
        FlatRulePattern().Matches(CssCommentPattern().Replace(File.ReadAllText(FindSourceFile("CodingAgent.Web", "wwwroot", "css", "cockpit.css")), ""))
            .Select(m => (
                (IReadOnlyList<string>)m.Groups["selectors"].Value.Split(',').Select(Normalize).Where(s => s.Length > 0).ToList(),
                (IReadOnlyList<(string, string)>)m.Groups["body"].Value.Split(';')
                    .Select(d => d.Split(':', 2))
                    .Where(parts => parts.Length == 2)
                    .Select(parts => (parts[0].Trim(), Normalize(parts[1])))
                    .ToList()))
            .ToList());

    [Fact]
    public void TheCells_Wrap_SoTheActionsStayVisible()
    {
        var declarations = Declarations(".cockpit .credentials-table td:not(:last-child)");

        declarations.Should().Contain("white-space", "normal", "a pause reason on one line pushes Pause and Resume out of the card");
        declarations.Should().Contain("overflow-wrap", "break-word", "a cell wraps at word boundaries and splits only a word that does not fit");
    }

    [Fact]
    public void TheStateColumn_KeepsAReadableWidth()
    {
        Declarations(".cockpit .credentials-table td:nth-child(2)").Should().Contain("min-width", "180px",
            "the pause reason is a sentence and must not wrap after every word");
    }

    [Fact]
    public void TheUsagePill_StaysOnOneLine()
    {
        Declarations(".credential-usage-pill").Should().Contain("white-space", "nowrap",
            "the cells around it wrap, and '7d 98 %' would break inside the pill");
    }

    // Every declaration of every rule whose selector list names this selector.
    private static Dictionary<string, string> Declarations(string selector)
    {
        var wanted = Normalize(selector);
        var declarations = Rules.Value
            .Where(rule => rule.Selectors.Contains(wanted))
            .SelectMany(rule => rule.Declarations)
            .GroupBy(d => d.Name)
            .ToDictionary(g => g.Key, g => g.Last().Value);
        declarations.Should().NotBeEmpty($"a rule for '{wanted}' must exist in cockpit.css");
        return declarations;
    }

    private static string Normalize(string text) => WhitespacePattern().Replace(text.Trim(), " ");

    private static string FindSourceFile(params string[] segments)
    {
        var relative = Path.Combine(["src", .. segments]);
        var dir = new DirectoryInfo(Path.GetDirectoryName(typeof(CredentialsTableCssTests).Assembly.Location)!);
        while (dir != null)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException($"Could not locate {relative} above the test output directory.");
    }
}
