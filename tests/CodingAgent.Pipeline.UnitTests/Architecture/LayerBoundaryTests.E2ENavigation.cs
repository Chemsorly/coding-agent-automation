namespace CodingAgent.Pipeline.UnitTests.Architecture;

/// <summary>
/// Source-scan guards for E2E navigation patterns.
///
/// Cockpit pages render in the browser (WebAssembly, spec 052). Until the client has rendered
/// <c>CockpitLayout</c>, event handlers are absent and reads may see the loading screen
/// or "Loading…" markup. Every cockpit page load must go through
/// <c>GotoCockpitPageAsync</c> or <c>ReloadCockpitPageAsync</c> from
/// <c>BlazorPageExtensions</c>, not a raw <c>GotoAsync</c>/<c>ReloadAsync</c>.
///
/// These tests run in the regular unit-test job (no browser required).
/// </summary>
public partial class LayerBoundaryTests
{
    [Fact]
    public void E2E_BrowserNavigations_UseCockpitReadyHelpers()
    {
        var e2eDir = Path.Combine(RepoRoot, "tests", "CodingAgent.Web.E2ETests");

        // AccessControlTests drives the login form, sign-in redirects and access-denied pages
        // (no cockpit shell) and asserts only through retrying Assertions.Expect — exempt.
        var exemptFiles = new[] { "AccessControlTests.cs" };
        var files = new[] { "PageObjects", "Tests" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(e2eDir, d), "*.cs", SearchOption.AllDirectories))
            .Where(f => !exemptFiles.Contains(Path.GetFileName(f)));

        var offenders = new List<string>();
        var helperCalls = 0;
        foreach (var file in files)
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (line.StartsWith("//", StringComparison.Ordinal))
                    continue;
                // TODO [WARNING]: This scan skips single-line // comments (after Trim) but does NOT
                // skip block comments (/* … */) or multi-line verbatim string literals. A GotoAsync
                // example inside a /* */ comment, or a raw .GotoAsync( inside a string literal, would
                // be flagged as a false-positive offender. In practice no such patterns exist today.
                // If they are introduced, extend the scanner to track block-comment state across lines.
                // (Correctness finding, LayerBoundaryTests.E2ENavigation.cs:38)
                if (line.Contains("GotoCockpitPageAsync(", StringComparison.Ordinal)
                    || line.Contains("ReloadCockpitPageAsync(", StringComparison.Ordinal))
                    helperCalls++;
                var raw = line.Contains(".GotoAsync(", StringComparison.Ordinal)
                    || line.Contains(".ReloadAsync(", StringComparison.Ordinal);
                if (raw && !line.Contains("\"about:blank\"", StringComparison.Ordinal))
                    offenders.Add($"{Path.GetRelativePath(RepoRoot, file)}:{i + 1}: {line}");
            }
        }

        Assert.True(offenders.Count == 0,
            "A raw GotoAsync/ReloadAsync lets the test act before the WebAssembly client has rendered the page " +
            "interactively. Use Page.GotoCockpitPageAsync(url) / Page.ReloadCockpitPageAsync() from BlazorPageExtensions:\n" +
            string.Join("\n", offenders));
        Assert.True(helperCalls > 0,
            "Positive control: no GotoCockpitPageAsync/ReloadCockpitPageAsync call found — the scan is not seeing the E2E sources.");
    }

    [Fact]
    public void E2E_BrowserTests_DoNotSleepForAFixedTime()
    {
        var e2eDir = Path.Combine(RepoRoot, "tests", "CodingAgent.Web.E2ETests");
        var offenders = new[] { "PageObjects", "Tests" }
            .SelectMany(d => Directory.EnumerateFiles(Path.Combine(e2eDir, d), "*.cs", SearchOption.AllDirectories))
            .SelectMany(f => File.ReadLines(f)
                .Select((line, i) => (File: Path.GetRelativePath(RepoRoot, f), Number: i + 1, Text: line.Trim())))
            .Where(l => l.Text.Contains(".WaitForTimeoutAsync(", StringComparison.Ordinal) && !l.Text.StartsWith("//", StringComparison.Ordinal))
            .Select(l => $"{l.File}:{l.Number}: {l.Text}")
            .ToList();

        Assert.True(offenders.Count == 0,
            "A fixed sleep is too short on a loaded runner and wasted time on every other one. Wait for the condition " +
            "(Assertions.Expect, WaitForSelectorAsync), or use Page.WaitForSettledAsync() from BlazorPageExtensions " +
            "before you read the page once:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void E2E_WaitForBlazorAsync_IsNotReintroduced()
    {
        var e2eDir = Path.Combine(RepoRoot, "tests", "CodingAgent.Web.E2ETests");
        var sep = Path.DirectorySeparatorChar;
        var offenders = Directory.EnumerateFiles(e2eDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{sep}obj{sep}") && !f.Contains($"{sep}bin{sep}"))
            .Where(f => File.ReadAllText(f).Contains("WaitForBlazorAsync", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(RepoRoot, f))
            .ToList();

        Assert.True(offenders.Count == 0,
            "WaitForBlazorAsync only proved that blazor.web.js loaded, not that the app was interactive. " +
            "Use GotoCockpitPageAsync / WaitForCockpitPageReadyAsync / WaitForInteractiveAsync instead: " +
            string.Join(", ", offenders));
    }

    [Fact]
    public void E2E_TestClasses_HaveACategory()
    {
        var testsDir = Path.Combine(RepoRoot, "tests", "CodingAgent.Web.E2ETests", "Tests");
        var testFiles = Directory.EnumerateFiles(testsDir, "*.cs", SearchOption.AllDirectories)
            .Select(f => (Path: f, Source: File.ReadAllText(f)))
            .Where(f => f.Source.Contains("[Fact", StringComparison.Ordinal) || f.Source.Contains("[Theory", StringComparison.Ordinal))
            .ToList();
        // NOTE [WARNING]: The check is per-file and substring-based, so it does not verify that the trait is on the
        // test class. A file with two test classes where only one has [Trait(...)], a trait placed on a single method,
        // or even the text [Trait("Category", "E2E")] inside a comment all pass, while the unannotated class's tests
        // never run. Several existing E2E files already contain multiple class declarations (e.g.
        // RealGitReworkTests.cs, ExternalCiOutcomeTests.cs), so adding a new unannotated test class next to an
        // annotated one is a realistic way to bypass this guard.
        var offenders = testFiles
            .Where(f => !f.Source.Contains("[Trait(\"Category\", \"E2E\")]", StringComparison.Ordinal)
                && !f.Source.Contains("[Trait(\"Category\", \"System\")]", StringComparison.Ordinal))
            .Select(f => Path.GetRelativePath(RepoRoot, f.Path))
            .ToList();

        Assert.True(offenders.Count == 0,
            "The E2E workflow selects tests by category, so a class without [Trait(\"Category\", \"E2E\")] never runs in CI: " +
            string.Join(", ", offenders));
        Assert.True(testFiles.Count > 100, "Positive control: the scan does not see the E2E test files.");
    }
}
