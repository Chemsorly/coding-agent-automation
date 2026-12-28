using System.Globalization;
using System.Text.RegularExpressions;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web;

public static class UiFormatters
{
    public static string Truncate(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLength ? value : value[..(maxLength - 3)] + "...";
    }

    /// <summary>The first <paramref name="maxLength"/> characters plus "…"; empty for a null value.</summary>
    public static string TruncateUnicode(string? value, int maxLength)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    /// <summary>Cuts to at most <paramref name="maxLength"/> characters, the "…" included.</summary>
    public static string TruncateToFit(string value, int maxLength)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Length <= maxLength ? value : value[..(maxLength - 1)] + "…";
    }

    /// <summary>A count from a list loaded with a limit: "<paramref name="limit"/>+" when the list is full, so a capped count does not read as exact.</summary>
    public static string FormatCappedCount(int count, int limit) =>
        count >= limit ? $"{limit}+" : count.ToString(CultureInfo.InvariantCulture);

    public static string FormatTimeAgo(DateTimeOffset timestamp)
    {
        var ago = DateTimeOffset.UtcNow - timestamp;
        if (ago.TotalSeconds < 60) return $"{Math.Max(0, (int)ago.TotalSeconds)}s ago";
        if (ago.TotalMinutes < 60) return $"{(int)ago.TotalMinutes}m ago";
        if (ago.TotalHours < 24) return $"{(int)ago.TotalHours}h ago";
        return $"{(int)ago.TotalDays}d ago";
    }

    /// <summary><see cref="FormatTimeAgo"/> without seconds: "just now" under one minute.</summary>
    public static string FormatTimeAgoCoarse(DateTimeOffset timestamp) =>
        (DateTimeOffset.UtcNow - timestamp).TotalMinutes < 1 ? "just now" : FormatTimeAgo(timestamp);

    /// <summary>A duration as "1h 5m", "5m 3s" or "3s"; a negative one shows "0s".</summary>
    public static string FormatElapsed(TimeSpan elapsed)
    {
        if (elapsed.TotalHours >= 1) return $"{(int)elapsed.TotalHours}h {elapsed.Minutes}m";
        if (elapsed.TotalMinutes >= 1) return $"{(int)elapsed.TotalMinutes}m {elapsed.Seconds}s";
        return $"{Math.Max(0, (int)elapsed.TotalSeconds)}s";
    }

    // Static compiled regex fields for StripMarkdown — reused across calls (avoids per-call
    // compilation cost) and carry an explicit timeout to satisfy S6444.
    // Pass order is load-bearing: bold (double-star) must run before italic (single-star),
    // and italic must run before the list-marker pass. Do not reorder.
    private static readonly Regex BoldRegex = new(@"\*\*(.+?)\*\*",
        RegexOptions.Compiled, matchTimeout: TimeSpan.FromSeconds(1));
    private static readonly Regex ItalicRegex = new(@"\*(.+?)\*",
        RegexOptions.Compiled, matchTimeout: TimeSpan.FromSeconds(1));
    private static readonly Regex InlineCodeRegex = new(@"`(.+?)`",
        RegexOptions.Compiled, matchTimeout: TimeSpan.FromSeconds(1));
    // NOTE: back-to-back bold+italic spans (e.g. "**a***b*") leave a stray "*" — the bold pass
    // yields "a*b*" and the italic pass then correctly yields "a b". True adjacency
    // "**a***b*" is an exotic edge case and the output is acceptable plain text.
    private static readonly Regex BlockquoteRegex = new(@"^>\s*",
        RegexOptions.Compiled | RegexOptions.Multiline, matchTimeout: TimeSpan.FromSeconds(1));
    private static readonly Regex ListMarkerRegex = new(@"^[\-\*]\s+",
        RegexOptions.Compiled | RegexOptions.Multiline, matchTimeout: TimeSpan.FromSeconds(1));

    /// <summary>
    /// Strips common inline markdown syntax from a string, returning plain text.
    /// Handles: **bold**, *italic*, `code`, > blockquotes, - list items, * list items.
    /// URLs are preserved. Block-level heading stripping is done separately in GetBodyPreview.
    /// </summary>
    public static string StripMarkdown(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;

        // Strip **bold** and *italic* — order matters: bold (double) before italic (single)
        var result = BoldRegex.Replace(value, "$1");
        result = ItalicRegex.Replace(result, "$1");

        // Strip `inline code`
        result = InlineCodeRegex.Replace(result, "$1");

        // Strip leading blockquote marker (> at start of string, after optional whitespace)
        result = BlockquoteRegex.Replace(result, "");

        // Strip leading unordered list markers (- or * at start of line)
        // NOTE: The italic pass above must run before this one so that "*word* rest" is
        // handled correctly (italic stripped first, then no list marker remains).
        result = ListMarkerRegex.Replace(result, "");

        return result;
    }

    public static string GetLabelClass(string label) => label switch
    {
        AgentLabels.Next => "label-agent-next",
        AgentLabels.InProgress => "label-agent-progress",
        AgentLabels.Error => "label-agent-error",
        AgentLabels.NeedsRefinement => "label-agent-refinement",
        AgentLabels.Epic => "label-agent-epic",
        AgentLabels.EpicApproved => "label-agent-epic-approved",
        AgentLabels.EpicReview => "label-agent-epic-review",
        AgentLabels.EpicCheck => "label-agent-epic-check",
        AgentLabels.Triage => "label-agent-triage",
        AgentLabels.TriageReview => "label-agent-triage-review",
        AgentLabels.Rework => "label-agent-next",
        _ => ""
    };

    public static string FormatRunType(PipelineRunType runType) => runType switch
    {
        PipelineRunType.Review => "PR Review",
        PipelineRunType.Rework => "PR Rework",
        PipelineRunType.DecompositionAnalysis => "Decomposition (Analysis)",
        PipelineRunType.Decomposition => "Decomposition",
        PipelineRunType.Consolidation => "Consolidation",
        PipelineRunType.Triage => "Triage",
        _ => "Implementation"
    };

    /// <summary>Display name of a consolidation kind, as the Consolidation page's trigger buttons name it.</summary>
    public static string FormatConsolidationType(ConsolidationRunType? type) => type switch
    {
        ConsolidationRunType.BrainConsolidation => "Brain Consolidation",
        ConsolidationRunType.RefactoringDetection => "Refactoring Scan",
        _ => "Consolidation"
    };

    /// <summary>
    /// Title of a consolidation run: its kind and what it ran on. Consolidation runs have no issue; their
    /// IssueIdentifier is an internal deduplication key and is never shown.
    /// </summary>
    public static string FormatConsolidationTitle(ConsolidationRunType? type, string? templateName, string? templateId)
    {
        var scope = templateName ?? templateId;
        return type switch
        {
            ConsolidationRunType.BrainConsolidation => scope is null ? "Brain consolidation" : $"Brain consolidation · {scope}",
            ConsolidationRunType.RefactoringDetection => scope is null ? "Refactoring scan" : $"Refactoring scan · {scope}",
            _ => scope is null ? "Consolidation" : $"Consolidation · {scope}"
        };
    }

    /// <summary>
    /// A run's one-line title in a list: the kind and template of a consolidation run, the title of an operator
    /// triage, otherwise "#N title" ("PR #N title" for a review or a rework). Consolidation and operator-triage identifiers are
    /// internal keys and are never shown.
    /// </summary>
    public static string FormatRunTitle(PipelineRunSummary run)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.RunType == PipelineRunType.Consolidation)
            return FormatConsolidationTitle(run.ConsolidationType, run.ConsolidationTemplateName, run.ConsolidationTemplateId);
        if (TriageConstants.TryParseTriageId(run.IssueIdentifier.Value) is not null)
            return run.IssueTitle;
        var prefix = run.RunType.IsPullRequestRun() ? "PR #" : "#";
        return $"{prefix}{run.IssueIdentifier.Value} {run.IssueTitle}".TrimEnd();
    }

    /// <summary>Spec 056 DD12: the notice for a triage attempt that is queued but cannot start now.</summary>
    public static string TriageWaitNotice(string waitText) => $"The attempt is queued and waits: {waitText}";
}
