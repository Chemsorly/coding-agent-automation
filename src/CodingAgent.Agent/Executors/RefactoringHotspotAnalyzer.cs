using System.Globalization;
using System.Text;
using CodingAgent.Pipeline;

namespace CodingAgent.Agent.Executors;

/// <summary>
/// Result of a hotspot parse pass.
/// </summary>
/// <param name="Summary">
/// The formatted hotspot summary text, or <see langword="null"/> if no candidate files were found.
/// </param>
/// <param name="ExcludedCommitCount">
/// The number of commits whose subject matched the exclusion predicate. Zero when no predicate was supplied.
/// </param>
internal sealed record HotspotParseResult(string? Summary, int ExcludedCommitCount);

/// <summary>
/// Stateless helpers for analysing git-log hotspot output. Extracted from
/// <see cref="RefactoringExecutor"/> so the parsing logic can evolve independently of scan
/// orchestration and issue-tracker context.
/// </summary>
internal static class RefactoringHotspotAnalyzer
{
    /// <summary>Length of the literal prefix <c>"COMMIT_DATE:"</c>.</summary>
    private const int CommitDatePrefixLength = 12;

    /// <summary>Length of the literal prefix <c>"COMMIT_SUBJECT:"</c>.</summary>
    private const int CommitSubjectPrefixLength = 15;

    /// <summary>
    /// Files whose churn says nothing about code health: pipeline scratch space, documentation and
    /// lock files. They are left out of the hotspot list.
    /// </summary>
    private static readonly string[] HotspotExcludedPrefixes =
        [AgentWorkspacePaths.MetadataDirectory + "/", AgentWorkspacePaths.BrainDirectory + "/"];

    private static readonly string[] HotspotExcludedFileNames =
        ["package-lock.json", "packages.lock.json", "yarn.lock", "pnpm-lock.yaml"];

    internal static bool IsHotspotCandidate(string file) =>
        !HotspotExcludedPrefixes.Any(p => file.StartsWith(p, StringComparison.OrdinalIgnoreCase))
        && !file.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
        && !file.EndsWith(".lock", StringComparison.OrdinalIgnoreCase)
        && !HotspotExcludedFileNames.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Parses git log output with COMMIT_DATE: markers into a time-decay-weighted hotspot summary.
    /// Each change is weighted by recency: factor = 1/(1 + days_since/30).
    /// Leaves out files that fail <see cref="IsHotspotCandidate"/> and, when <paramref name="fileExists"/>
    /// is given, files that no longer exist.
    /// When <paramref name="isExcludedCommit"/> is given, file lines for commits whose subject matches
    /// the predicate are skipped; <c>COMMIT_SUBJECT:</c> lines are never counted as files.
    /// The returned <see cref="HotspotParseResult.Summary"/> is <see langword="null"/> if no candidate
    /// files were found. Exposed as internal static for testability.
    /// </summary>
    internal static HotspotParseResult ParseHotspotOutput(
        string gitLogOutput, TimeSpan lookback, DateTime? referenceTime = null, Func<string, bool>? fileExists = null,
        Func<string, bool>? isExcludedCommit = null)
    {
        var now = referenceTime ?? DateTime.UtcNow;
        var entries = BuildHotspotEntries(gitLogOutput, now, isExcludedCommit, out var excludedCommitCount);

        if (entries.Count == 0)
            return new HotspotParseResult(null, excludedCommitCount);

        var hotspots = BuildHotspots(entries, fileExists);

        if (hotspots.Count == 0)
            return new HotspotParseResult(null, excludedCommitCount);

        return new HotspotParseResult(FormatSummary(hotspots, lookback), excludedCommitCount);
    }

    private static List<(string File, double RecencyFactor, double DaysSince)> BuildHotspotEntries(
        string gitLogOutput, DateTime now, Func<string, bool>? isExcludedCommit, out int excludedCommitCount)
    {
        var entries = new List<(string File, double RecencyFactor, double DaysSince)>();
        // Note: files appearing before any COMMIT_DATE: marker receive max recency weight (1.0).
        // In practice, git --format always emits the date line before file names per commit.
        var currentCommitDate = now;
        var dateParseFailedForCurrentCommit = false;
        var currentCommitExcluded = false;
        excludedCommitCount = 0;

        foreach (var line in gitLogOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed))
                continue;

            if (trimmed.StartsWith("COMMIT_DATE:", StringComparison.Ordinal))
            {
                var (parsedDate, parseFailed) = ParseCommitDate(trimmed);
                if (!parseFailed)
                    currentCommitDate = parsedDate;
                dateParseFailedForCurrentCommit = parseFailed;
                // Reset excluded state; subject line (if present) will update it
                // NOTE (issue #3540): currentCommitExcluded is reset to false here (on COMMIT_DATE:) and then
                // updated by the subsequent COMMIT_SUBJECT: line. This relies on git always emitting date
                // before subject, which is guaranteed by --format="COMMIT_DATE:%ai%nCOMMIT_SUBJECT:%s".
                // If the format ever changes or test input is hand-crafted with subject before date, the
                // COMMIT_DATE: line would reset the flag after COMMIT_SUBJECT: set it, silently un-excluding
                // the commit. Consider adding a guard test for subject-before-date ordering, or restructuring
                // to accumulate both fields before acting on them.
                currentCommitExcluded = false;
                continue;
            }

            if (trimmed.StartsWith("COMMIT_SUBJECT:", StringComparison.Ordinal))
            {
                currentCommitExcluded = IsExcludedCommit(trimmed, isExcludedCommit);
                if (currentCommitExcluded)
                    excludedCommitCount++;
                continue;
            }

            // Skip file lines for excluded commits
            if (currentCommitExcluded)
                continue;

            var (daysSince, recencyFactor) = ComputeRecency(now, currentCommitDate, dateParseFailedForCurrentCommit);
            entries.Add((trimmed, recencyFactor, daysSince));
        }

        return entries;
    }

    private static (DateTime Date, bool Failed) ParseCommitDate(string trimmed)
    {
        var dateStr = trimmed[CommitDatePrefixLength..];
        if (DateTimeOffset.TryParse(dateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return (parsed.UtcDateTime, false);

        // Graceful degradation: neutral weight (0.5 → equivalent to 30 days old)
        return (default, true);
    }

    private static bool IsExcludedCommit(string trimmed, Func<string, bool>? isExcludedCommit)
    {
        var subject = trimmed[CommitSubjectPrefixLength..];
        return isExcludedCommit is not null && isExcludedCommit(subject);
    }

    private static (double DaysSince, double RecencyFactor) ComputeRecency(
        DateTime now, DateTime currentCommitDate, bool dateParseFailedForCurrentCommit)
    {
        if (dateParseFailedForCurrentCommit)
            return (30.0, 0.5);

        var daysSince = Math.Max(0, (now - currentCommitDate).TotalDays);
        return (daysSince, 1.0 / (1.0 + daysSince / 30.0));
    }

    private static List<(string File, double Score, int Count, int AvgDaysAgo)> BuildHotspots(
        List<(string File, double RecencyFactor, double DaysSince)> entries, Func<string, bool>? fileExists) =>
        entries
            .Where(e => IsHotspotCandidate(e.File))
            .GroupBy(e => e.File)
            .Where(g => fileExists is null || fileExists(g.Key))
            .Select(g => (
                File: g.Key,
                Score: g.Sum(e => e.RecencyFactor),
                Count: g.Count(),
                AvgDaysAgo: (int)g.Average(e => e.DaysSince)))
            .OrderByDescending(x => x.Score)
            .Take(30)
            .ToList();

    private static string FormatSummary(
        List<(string File, double Score, int Count, int AvgDaysAgo)> hotspots, TimeSpan lookback)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Git Hotspot Analysis (last {lookback.Days} days, time-decay weighted)");
        sb.AppendLine("# Score = sum of recency factors (1/(1+days/30) per change — recent changes weighted higher)");
        sb.AppendLine();
        foreach (var (file, score, count, avgDaysAgo) in hotspots)
            sb.AppendLine($"{score.ToString("F1", CultureInfo.InvariantCulture)} — {file} ({count} changes, avg {avgDaysAgo} days ago)");

        return sb.ToString();
    }
}
