using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodingAgent.Pipeline.Brain;

/// <summary>A single line entry in a brain review summary.</summary>
public sealed record BrainReviewSummaryLine(
    string Scope,
    string File,
    string Text,
    string? Reason);

/// <summary>A "check" item from the brain review summary.</summary>
public sealed record BrainReviewSummaryCheck(
    string Cause,
    IReadOnlyList<string> Repositories,
    string SuggestedHome);

/// <summary>A flaky test identified in the brain review summary.</summary>
public sealed record BrainReviewSummaryFlakyTest(
    string Name,
    IReadOnlyList<string> Repositories,
    int Count);

/// <summary>The parsed brain review summary (from .agent/brain-review-summary.json).</summary>
public sealed record BrainReviewSummary(
    IReadOnlyList<BrainReviewSummaryLine> Promoted,
    IReadOnlyList<BrainReviewSummaryLine> Appended,
    IReadOnlyList<BrainReviewSummaryLine> Retired,
    IReadOnlyList<BrainReviewSummaryLine> MissedAgain,
    IReadOnlyList<BrainReviewSummaryCheck> Checks,
    IReadOnlyList<BrainReviewSummaryFlakyTest> FlakyTests,
    int InfrastructureFailures,
    int CiStatusErrors,
    int Timeouts);

/// <summary>Result of parsing a brain review summary JSON.</summary>
public sealed record BrainReviewSummaryParseResult(BrainReviewSummary? Summary, string? Error);

/// <summary>
/// Parses and converts the brain review summary JSON (spec 054, req 7.6, task 2B.4).
/// Pure — no I/O.
/// </summary>
public static partial class BrainReviewSummaryParser
{
    public static BrainReviewSummaryParseResult Parse(string? json)
    {
        if (json is null)
            return new BrainReviewSummaryParseResult(null, "summary_missing");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new BrainReviewSummaryParseResult(null, "summary_invalid");

            var summary = new BrainReviewSummary(
                ParseLines(root, "promoted"),
                ParseLines(root, "appended"),
                ParseLines(root, "retired"),
                ParseLines(root, "missedAgain"),
                ParseChecks(root),
                ParseFlakyTests(root),
                GetInt(root, "infrastructureFailures"),
                GetInt(root, "ciStatusErrors"),
                GetInt(root, "timeouts"));

            return new BrainReviewSummaryParseResult(summary, null);
        }
        catch (JsonException)
        {
            return new BrainReviewSummaryParseResult(null, "summary_invalid");
        }
        catch (Exception)
        {
            return new BrainReviewSummaryParseResult(null, "summary_invalid");
        }
    }

    private static List<BrainReviewSummaryLine> ParseLines(JsonElement root, string key)
    {
        if (!root.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<BrainReviewSummaryLine>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            result.Add(new BrainReviewSummaryLine(
                GetString(item, "scope"),
                GetString(item, "file"),
                GetString(item, "text"),
                GetStringOrNull(item, "reason")));
        }
        return result;
    }

    private static List<BrainReviewSummaryCheck> ParseChecks(JsonElement root)
    {
        if (!root.TryGetProperty("checks", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<BrainReviewSummaryCheck>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            result.Add(new BrainReviewSummaryCheck(
                GetString(item, "cause"),
                GetStringList(item, "repositories"),
                GetString(item, "suggestedHome")));
        }
        return result;
    }

    private static List<BrainReviewSummaryFlakyTest> ParseFlakyTests(JsonElement root)
    {
        if (!root.TryGetProperty("flakyTests", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<BrainReviewSummaryFlakyTest>();
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            result.Add(new BrainReviewSummaryFlakyTest(
                GetString(item, "name"),
                GetStringList(item, "repositories"),
                GetInt(item, "count")));
        }
        return result;
    }

    private static string GetString(JsonElement el, string key)
    {
        if (el.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString() ?? "";
        return "";
    }

    private static string? GetStringOrNull(JsonElement el, string key)
    {
        if (el.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.String)
            return prop.GetString();
        return null;
    }

    private static int GetInt(JsonElement el, string key)
    {
        if (el.TryGetProperty(key, out var prop) && prop.ValueKind == JsonValueKind.Number)
            return prop.TryGetInt32(out var v) ? v : 0;
        return 0;
    }

    private static List<string> GetStringList(JsonElement el, string key)
    {
        if (!el.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        var result = new List<string>();
        foreach (var item in arr.EnumerateArray())
            if (item.ValueKind == JsonValueKind.String)
                result.Add(item.GetString() ?? "");
        return result;
    }
}

// Extension methods added for Task 3.5 (spec 054)
public static partial class BrainReviewSummaryParser
{
    /// <summary>
    /// Converts a parsed summary into a <see cref="BrainConsolidationOutcome"/>.
    /// </summary>
    public static CodingAgent.Pipeline.Models.BrainConsolidationOutcome ToOutcome(BrainReviewSummary s)
    {
        var lines = new List<CodingAgent.Pipeline.Models.BrainReviewLine>();
        foreach (var l in s.Promoted)
            lines.Add(new CodingAgent.Pipeline.Models.BrainReviewLine { Action = "promoted", Scope = l.Scope, File = l.File, Text = l.Text });
        foreach (var l in s.Appended)
            lines.Add(new CodingAgent.Pipeline.Models.BrainReviewLine { Action = "appended", Scope = l.Scope, File = l.File, Text = l.Text });
        foreach (var l in s.Retired)
            lines.Add(new CodingAgent.Pipeline.Models.BrainReviewLine { Action = "retired", Scope = l.Scope, File = l.File, Text = l.Text });
        foreach (var l in s.MissedAgain)
            lines.Add(new CodingAgent.Pipeline.Models.BrainReviewLine { Action = "missed_again", Scope = l.Scope, File = l.File, Text = l.Text });

        return new CodingAgent.Pipeline.Models.BrainConsolidationOutcome
        {
            Promoted = s.Promoted.Count,
            Appended = s.Appended.Count,
            Retired = s.Retired.Count,
            MissedAgain = s.MissedAgain.Count,
            Lines = lines,
            Checks = s.Checks.Select(c => new CodingAgent.Pipeline.Models.BrainReviewCheck
            {
                Cause = c.Cause,
                Repositories = c.Repositories,
                SuggestedHome = c.SuggestedHome
            }).ToList(),
            FlakyTests = s.FlakyTests.Select(f => new CodingAgent.Pipeline.Models.BrainFlakyTest
            {
                Name = f.Name,
                Repositories = f.Repositories,
                Count = f.Count
            }).ToList(),
            InfrastructureFailures = s.InfrastructureFailures,
            CiStatusErrors = s.CiStatusErrors,
            Timeouts = s.Timeouts
        };
    }

    /// <summary>
    /// Returns a copy with non-skill entries removed and appended lines on a file new to this review
    /// (or whose stem is not in the file at HEAD) counted as promoted.
    /// </summary>
    public static BrainReviewSummary Reconcile(
        BrainReviewSummary summary,
        IReadOnlyDictionary<string, string?> headContents)
    {
        var promoted = summary.Promoted.Where(l => BrainLayout.IsSkillPath(l.File)).ToList();
        var appended = new List<BrainReviewSummaryLine>();
        foreach (var l in summary.Appended.Where(l => BrainLayout.IsSkillPath(l.File)))
        {
            if (IsOnExistingLine(l, headContents))
                appended.Add(l);
            else
                promoted.Add(l);
        }

        return summary with
        {
            Promoted = promoted,
            Appended = appended,
            Retired = summary.Retired.Where(l => BrainLayout.IsSkillPath(l.File)).ToList(),
            MissedAgain = summary.MissedAgain.Where(l => BrainLayout.IsSkillPath(l.File)).ToList()
        };
    }

    private static bool IsOnExistingLine(
        BrainReviewSummaryLine line,
        IReadOnlyDictionary<string, string?> headContents)
    {
        if (!headContents.TryGetValue(line.File, out var content) || content is null)
            return false;
        var stem = Stem(line.Text);
        return content.Split('\n').Any(l => string.Equals(Stem(l), stem, StringComparison.Ordinal));
    }

    private static string Stem(string text)
    {
        var stem = text.Trim();
        stem = SkillLineTagRegex().Replace(stem, "");
        stem = SkillLineRefsRegex().Replace(stem, "");
        return stem.Trim();
    }

    [GeneratedRegex(@"^-\s*\[[^\]]*\]\s*", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex SkillLineTagRegex();

    [GeneratedRegex(@"\s*\([^()]*#\d+[^()]*\)\.?(\s+missed again .*)?$", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex SkillLineRefsRegex();

    /// <summary>
    /// Caps <see cref="BrainConsolidationOutcome"/> so its JSON serialization is ≤ MaxReviewSummaryBytes.
    /// </summary>
    public static CodingAgent.Pipeline.Models.BrainConsolidationOutcome Cap(
        CodingAgent.Pipeline.Models.BrainConsolidationOutcome o)
    {
        var all = o.Lines.ToList();
        if (Fits(WithFirstLines(o, all, all.Count)))
            return WithFirstLines(o, all, all.Count);

        // Binary search for the longest prefix that fits: the size grows with the line count, and
        // serializing the whole outcome once per removed line took seconds on a long review.
        var low = 0;
        var high = all.Count - 1;
        while (low < high)
        {
            var mid = (low + high + 1) / 2;
            if (Fits(WithFirstLines(o, all, mid)))
                low = mid;
            else
                high = mid - 1;
        }
        return WithFirstLines(o, all, low);
    }

    private static CodingAgent.Pipeline.Models.BrainConsolidationOutcome WithFirstLines(
        CodingAgent.Pipeline.Models.BrainConsolidationOutcome o,
        List<CodingAgent.Pipeline.Models.BrainReviewLine> all,
        int count)
        => o with { Lines = all.GetRange(0, count), LinesTruncated = count < all.Count };

    private static bool Fits(CodingAgent.Pipeline.Models.BrainConsolidationOutcome candidate)
        => System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(candidate).Length <= BrainLayout.MaxReviewSummaryBytes;
}
