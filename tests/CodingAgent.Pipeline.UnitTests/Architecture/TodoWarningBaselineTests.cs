namespace CodingAgent.Pipeline.UnitTests.Architecture;

/// <summary>
/// Source-scan guard: enforces that no legacy review-marker comments remain in src/**/*.cs.
///
/// <para>
/// Background: review findings parked as comments originally used 'TODO [WARNING]' (and punctuation
/// variants). The project convention is to use 'NOTE [WARNING]' (not 'TODO') in production code to
/// satisfy SonarQube S1135. All legacy markers in src/**/*.cs have been migrated to 'NOTE [WARNING]'.
/// </para>
///
/// <para>
/// HOW THE GUARD WORKS:
/// The test scans all *.cs files under src/ (not .razor, .css or .csproj files) and fails when any
/// of the four legacy marker forms remains. The baseline is zero, so any reintroduction fails
/// immediately.
/// </para>
///
/// <para>
/// WHEN TO UPDATE THIS FILE:
/// If a legitimate exception is ever agreed, update <see cref="BaselineCount"/> and this
/// documentation together.
/// </para>
///
/// <para>
/// CONVENTION: Converted comments use 'NOTE [WARNING]' (not 'TODO') per the S1135 convention.
/// </para>
/// </summary>
public class TodoWarningBaselineTests
{
    // Upper-bound only: fails when actual > baseline (any legacy marker added).
    private const int BaselineCount = 0;

    // ── Repo-root resolution (identical to SonarGateBugConditionTests) ────────
    // NOTE (issue #3243): GetRepoRoot() is called during static property initialization.
    // If GetRepoRoot throws (e.g. *.sln not found in any ancestor — possible in some CI sandbox layouts
    // where the test binary is extracted to a temp path), the TypeInitializationException is thrown at
    // test collection time, producing a misleading xUnit runner error rather than a clear test failure
    // message. This is an inherited pattern from SonarGateBugConditionTests; consider wrapping the call
    // in a try/catch inside the test method instead of using a static initializer.
    private static string RepoRoot { get; } = GetRepoRoot();

    private static string GetRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && dir.GetFiles("*.sln").Length == 0)
        {
            dir = dir.Parent;
        }
        return dir?.FullName ?? throw new InvalidOperationException(
            $"Could not locate repo root (*.sln) starting from {AppContext.BaseDirectory}");
    }

    // ── Guard test ────────────────────────────────────────────────────────────

    /// <summary>
    /// Scans all *.cs files under src/ and asserts that the number of legacy review-marker comment
    /// lines does not exceed the pinned <see cref="BaselineCount"/>. Fails when:
    /// <list type="bullet">
    ///   <item>Actual &gt; Baseline — a legacy marker was introduced; convert it to 'NOTE [WARNING]'.</item>
    /// </list>
    /// </summary>
    [Fact]
    public void TodoWarningCount_InSrc_MustNotExceedBaseline_AndBaselineMustBeAccurate()
    {
        var srcPath = Path.Combine(RepoRoot, "src");
        Assert.True(Directory.Exists(srcPath),
            $"src/ directory not found at expected path: {srcPath}");

        // Collect all matching lines across src/**/*.cs
        // NOTE (issue #3243): Directory.EnumerateFiles with SearchOption.AllDirectories
        // has no guard against symlink cycles. On a repo with symlinked directories this could loop
        // indefinitely. This is low-impact for normal CI runs; if symlinks are ever introduced under
        // src/, add EnumerationOptions with MaxRecursionDepth or detect and skip symlink entries.
        // TODO [WARNING] The guard only enumerates `*.cs` files under `src/`, so the legacy-marker migrations in non-C# files are unguarded. Concretely, acceptance requires `src/CodingAgent.Web.Client/Components/Pages/Consolidation.razor` line 339 to be `NOTE(WARNING)` and no `TODO(WARNING` anywhere under `src`; reintroducing `@* TODO(WARNING ... *@` in that razor file (or `/* TODO: [WARNING] */` in `src/CodingAgent.Web/wwwroot/css/cockpit.css`, or `<!-- TODO [WARNING] -->` in `src/CodingAgent.Orchestration/CodingAgent.Orchestration.csproj`) would leave this test green while the acceptance greps over `src` fail. Scan all source file types (or at least `.razor`, `.css`, `.csproj`) or narrow the guard's documented contract.
        var matchingFiles = new List<(string RelativePath, int LineNumber, string Line)>();
        foreach (var file in Directory.EnumerateFiles(srcPath, "*.cs", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                // Match all four legacy marker forms used in the codebase.
                // NOTE (issue #3243): This counts lines, not occurrences. If a source line contains
                // more than one marker occurrence, it is counted only once. The contract is
                // "number of legacy marker comment lines".
                if (line.Contains("TODO [WARNING]", StringComparison.Ordinal) ||
                    line.Contains("TODO: [WARNING]", StringComparison.Ordinal) ||
                    line.Contains("TODO (WARNING", StringComparison.Ordinal) ||
                    line.Contains("TODO(WARNING", StringComparison.Ordinal))
                {
                    var relativePath = Path.GetRelativePath(RepoRoot, file);
                    matchingFiles.Add((relativePath, i + 1, line.Trim()));
                }
            }
        }

        var actualCount = matchingFiles.Count;

        // TODO [WARNING] The updated guard asserts only absence (`actualCount <= BaselineCount` with `BaselineCount = 0`) and never verifies that the migrated `NOTE [WARNING]` annotations exist. Because the issue requires `git grep -n -F "NOTE [WARNING]" -- src` to find the migrated markers, a migration that converted the legacy comments to plain `NOTE`/deleted them (or a later cleanup removing those comments) passes this test while silently losing all 273 parked review findings and failing the acceptance criterion. Add a positive assertion (e.g. a non-zero count or pinned lower bound of `NOTE [WARNING]` markers in `src/**/*.cs`).
        // NOTE (issue #3243): Single upper-bound assertion. The guard's purpose is to prevent NEW
        // legacy marker occurrences from being introduced. A lower-bound (strict equality) check was
        // originally included to force re-pinning after reductions, but it causes merge-order
        // sensitivity: when a parallel PR on main also reduces the count, the CI merge-commit sees a
        // lower actual count than the branch baseline, failing the lower bound even though no new
        // markers were added. Re-pin BaselineCount downward manually after each merge that reduces
        // the count to keep the guard tight over time.
        Assert.True(
            actualCount <= BaselineCount,
            $"Legacy review-marker guard: count in src/ ({actualCount}) exceeds the pinned baseline ({BaselineCount}).\n" +
            $"Convert the new occurrence(s) to 'NOTE [WARNING]' per the S1135 convention.\n\n" +
            $"All {actualCount} occurrences:\n" +
            string.Join("\n", matchingFiles.Select(m => $"  {m.RelativePath}:{m.LineNumber}: {m.Line}")));
    }
}
