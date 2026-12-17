using System.Text.RegularExpressions;

namespace CodingAgent.Pipeline.Brain;

/// <summary>
/// Pattern helpers for skill lines and candidates (spec 054, req 6.3, 3.4).
/// All methods are pure — no I/O.
/// </summary>
public static partial class BrainLineFormat
{
    private const string ReasonInvalidLine = "invalid_line";
    private const string ReasonMissingMarker = "missing_marker";
    private const string ReasonOverBudget = "over_budget";

    // ── Skill line ────────────────────────────────────────────────────
    //   - [<tag>] For <situation>, <what to do> (<refs>)[. missed again <refs>]
    [GeneratedRegex(
        @"^- \[(?<tag>2\+|user)\] (?<body>For .+?, .+?) \((?<refs>(?:#\d+|[A-Za-z0-9._-]+/[A-Za-z0-9._-]+#\d+)(?:, (?:#\d+|[A-Za-z0-9._-]+/[A-Za-z0-9._-]+#\d+))*)\)\.( missed again (?<missed>(?:#\d+|[A-Za-z0-9._-]+/[A-Za-z0-9._-]+#\d+)(?:, (?:#\d+|[A-Za-z0-9._-]+/[A-Za-z0-9._-]+#\d+))*))?$",
        RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex SkillLineRegex();

    // ── Candidate line ────────────────────────────────────────────────
    //   - [<scope>] For <situation>, <what to do> (<evidence>).
    [GeneratedRegex(
        @"^- \[(?<scope>repository|general|technology:[a-z0-9._-]+)\] For .+?, .+? \(.+\)\.$",
        RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex CandidateLineRegex();

    // ── URL / path / repo patterns for shared-content check ──────────
    [GeneratedRegex(@"https?://", RegexOptions.None, matchTimeoutMilliseconds: 5000)]
    private static partial Regex UrlPattern();

    [GeneratedRegex(@"\.[a-z]+$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 5000)]
    private static partial Regex FileExtPattern();

    /// <summary>The skill-file format rules, for prompts. Each entry is one markdown bullet without the leading "- ".</summary>
    public static readonly IReadOnlyList<string> SkillFileFormatRules =
    [
        "Every list line in a skill file has exactly this form: `- [2+] For <situation>, <what to do> (#123, #456).`",
        "The tag is `[2+]` or `[user]`. No other tag (such as `[1]`) is allowed in a skill file.",
        "The text after the tag starts with `For ` and has a comma followed by a space between the situation and what to do.",
        "The references come last, in one pair of parentheses, separated by `, `. Each is `#123` or `owner/repo#123`. Nothing else goes inside these parentheses.",
        "The line ends with `).` To mark a line missed again, append ` missed again #789` (same reference form) after the `).`",
        $"One line per lesson, at most {BrainLayout.MaxLineLength} characters, with no line break.",
        $"Besides list lines, a skill file holds only the marker `{BrainLayout.SkillMarker}` on its first line, at most one `# ` title before the first `## ` heading, `## ` headings and blank lines. No `### ` or deeper headings, no other text, comments or code blocks. If there is a `## Most missed` heading, it is the first `## ` heading.",
    ];

    // ── Public API ────────────────────────────────────────────────────

    /// <summary>
    /// Parses a skill line. Returns false when the line is over 300 characters or does not match.
    /// </summary>
    public static bool TryParseSkillLine(string line, out BrainSkillLine parsed)
    {
        parsed = default!;
        if (line.Length > BrainLayout.MaxLineLength) return false;
        Match m;
        try { m = SkillLineRegex().Match(line); }
        catch (RegexMatchTimeoutException) { return false; }
        if (!m.Success) return false;

        var refs = m.Groups["refs"].Value.Split(", ").ToList();
        var missedRaw = m.Groups["missed"].Value;
        var missed = string.IsNullOrEmpty(missedRaw)
            ? (IReadOnlyList<string>)[]
            : missedRaw.Split(", ").ToList();
        parsed = new BrainSkillLine(m.Groups["tag"].Value, m.Groups["body"].Value, refs, missed);
        return true;
    }

    /// <summary>
    /// Validates a candidate line. False when it has a line break, exceeds 300 chars, fails
    /// the pattern, or names a technology label not in <paramref name="stackLabels"/>.
    /// </summary>
    public static bool TryParseCandidate(string line, IReadOnlyCollection<string> stackLabels, out string scope)
    {
        scope = "";
        if (line.Contains('\r') || line.Contains('\n')) return false;
        if (line.Length > BrainLayout.MaxLineLength) return false;
        Match m;
        try { m = CandidateLineRegex().Match(line); }
        catch (RegexMatchTimeoutException) { return false; }
        if (!m.Success) return false;
        scope = m.Groups["scope"].Value;
        if (scope.StartsWith("technology:", StringComparison.Ordinal))
        {
            var label = scope["technology:".Length..];
            if (!stackLabels.Any(l => string.Equals(l.ToLowerInvariant(), label, StringComparison.Ordinal)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Checks a whole skill file for structural validity.
    /// </summary>
    public static BrainSkillFileCheck CheckSkillFile(string content, int maxLines)
    {
        var lines = content.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();

        if (lines.Length == 0 || lines[0].TrimEnd() != BrainLayout.SkillMarker)
            return new BrainSkillFileCheck(false, ReasonMissingMarker, null, []);

        var result = ParseSkillFileBody(lines);
        if (!result.IsValid) return result;

        var skillLines = result.Lines;
        var title = result.Title;

        if (skillLines.Count > maxLines)
            return new BrainSkillFileCheck(false, ReasonOverBudget, title, skillLines);

        if (System.Text.Encoding.UTF8.GetByteCount(content) > BrainLayout.MaxSkillFileBytes)
            return new BrainSkillFileCheck(false, ReasonOverBudget, title, skillLines);

        return new BrainSkillFileCheck(true, null, title, skillLines);
    }

    private static BrainSkillFileCheck ParseSkillFileBody(string[] lines)
    {
        string? title = null;
        bool seenH2 = false;
        bool mostMissedFirst = true;
        bool seenNonMostMissedH2 = false;
        int? mostMissedLine = null;
        string? mostMissedText = null;
        var skillLines = new List<BrainSkillLine>();

        for (int i = 1; i < lines.Length; i++)
        {
            var l = lines[i].TrimEnd();
            if (string.IsNullOrEmpty(l)) continue;

            if (l.StartsWith("## ", StringComparison.Ordinal))
            {
                ProcessH2Heading(l, i + 1, ref seenH2, ref seenNonMostMissedH2, ref mostMissedFirst, ref mostMissedLine, ref mostMissedText);
                continue;
            }

            var lineError = ProcessNonH2BodyLine(l, i + 1, ref title, seenH2, skillLines);
            if (lineError is not null) return lineError;
        }

        if (!mostMissedFirst)
            return new BrainSkillFileCheck(false, ReasonInvalidLine, null, [], mostMissedLine, mostMissedText);

        return new BrainSkillFileCheck(true, null, title, skillLines);
    }

    /// <summary>
    /// Dispatches a body line that is not an H2 heading: an H1 title, a skill list entry or an invalid
    /// line. Returns null when the line is accepted, or the error result to return.
    /// </summary>
    private static BrainSkillFileCheck? ProcessNonH2BodyLine(
        string line,
        int lineNumber,
        ref string? title,
        bool seenH2,
        List<BrainSkillLine> skillLines)
    {
        if (line.StartsWith("# ", StringComparison.Ordinal))
            return ProcessH1Heading(line, lineNumber, ref title, seenH2);

        if (line.StartsWith("- ", StringComparison.Ordinal))
            return ProcessSkillLineEntry(line, lineNumber, skillLines);

        return new BrainSkillFileCheck(false, ReasonInvalidLine, null, [], lineNumber, line);
    }

    private static void ProcessH2Heading(
        string line,
        int lineNumber,
        ref bool seenH2,
        ref bool seenNonMostMissedH2,
        ref bool mostMissedFirst,
        ref int? mostMissedLine,
        ref string? mostMissedText)
    {
        seenH2 = true;
        if (line == "## Most missed" && seenNonMostMissedH2)
        {
            mostMissedFirst = false;
            if (mostMissedLine is null)
            {
                mostMissedLine = lineNumber;
                mostMissedText = line;
            }
        }
        else if (line != "## Most missed")
        {
            seenNonMostMissedH2 = true;
        }
    }

    private static BrainSkillFileCheck? ProcessH1Heading(string line, int lineNumber, ref string? title, bool seenH2)
    {
        if (title is not null || seenH2)
            return new BrainSkillFileCheck(false, ReasonInvalidLine, null, [], lineNumber, line);
        title = line[2..];
        return null;
    }

    private static BrainSkillFileCheck? ProcessSkillLineEntry(string line, int lineNumber, List<BrainSkillLine> skillLines)
    {
        if (!TryParseSkillLine(line, out var sl))
            return new BrainSkillFileCheck(false, ReasonInvalidLine, null, [], lineNumber, line);
        skillLines.Add(sl);
        return null;
    }

    /// <summary>
    /// Returns max lines for a skill file path.
    /// </summary>
    public static int MaxLinesFor(string path) => path switch
    {
        _ when path.StartsWith("projects/", StringComparison.Ordinal) => BrainLayout.RepositorySkillMaxLines,
        _ when path.StartsWith("technology/", StringComparison.Ordinal) => BrainLayout.TechnologySkillMaxLines,
        _ => BrainLayout.GeneralSkillMaxLines
    };

    /// <summary>
    /// Checks body text for shared content violations: URL, path, or repository name.
    /// Returns the violation kind or null when clean. (Req 6.4, D23)
    /// </summary>
    public static string? FindSharedContentViolation(string body, IReadOnlyCollection<string> repositoryNames)
    {
        if (ContainsUrl(body)) return "url";
        if (ContainsPath(body)) return "path";
        if (ContainsRepositoryName(body, repositoryNames)) return "repository";
        return null;
    }

    private static bool ContainsUrl(string body)
    {
        try { return UrlPattern().IsMatch(body); }
        catch (RegexMatchTimeoutException) { return false; } // Timeout → no match
    }

    private static bool ContainsPath(string body) =>
        body.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(token => IsPathToken(token.TrimEnd('.', ',', ';', ':', ')')));

    private static bool ContainsRepositoryName(string body, IReadOnlyCollection<string> repositoryNames)
    {
        foreach (var name in repositoryNames)
        {
            if (string.IsNullOrEmpty(name)) continue;
            var shortName = name.Contains('/') ? name.Split('/')[^1] : name;
            if (shortName.Length < BrainLayout.MinCheckedRepositoryNameLength) continue;
            if (IsWholeWordMatch(body, shortName)) return true;
        }
        return false;
    }

    private static bool IsWholeWordMatch(string body, string term)
    {
        var pattern = $@"(?<![\w-]){Regex.Escape(term)}(?![\w-])";
        try
        {
            return Regex.IsMatch(body, pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(5000));
        }
        catch (RegexMatchTimeoutException) { return false; } // Timeout → no match
    }

    private static bool IsPathToken(string token)
    {
        if (!token.Contains('/')) return false;
        if (token.Count(c => c == '/') >= 2) return true;
        try { return FileExtPattern().IsMatch(token); }
        catch (RegexMatchTimeoutException) { return false; } // Timeout → no match
    }
}

/// <summary>Parsed skill line from a brain skill file.</summary>
public sealed record BrainSkillLine(
    string Tag,
    string Body,
    IReadOnlyList<string> Refs,
    IReadOnlyList<string> MissedAgainRefs);

/// <summary>Result of checking a skill file's structure.</summary>
public sealed record BrainSkillFileCheck(
    bool IsValid,
    string? Reason,
    string? Title,
    IReadOnlyList<BrainSkillLine> Lines,
    int? InvalidLineNumber = null,
    string? InvalidLineText = null);
