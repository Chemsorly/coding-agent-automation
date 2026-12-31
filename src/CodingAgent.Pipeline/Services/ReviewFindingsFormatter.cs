using System.Text;
using CodingAgent.Pipeline.CodeReview.Models;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Formats code review findings from a pipeline run into a Markdown review body
/// suitable for posting as a PR review comment.
/// </summary>
internal static class ReviewFindingsFormatter
{
    /// <summary>Formats the review body from the findings of a run.</summary>
    /// <param name="run">The run whose findings the body shows.</param>
    /// <param name="inlineCommentNotice">
    /// What this review says about its inline comments, written before the footer. The caller knows what it submits,
    /// which the run records only afterwards. Null or empty writes nothing.
    /// </param>
    public static string Format(PipelineRun run, string? inlineCommentNotice = null)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CommentMarkers.PrReview);
        sb.AppendLine("## 🤖 Automated Code Review");
        sb.AppendLine();

        AppendAiSummaries(sb, run);
        AppendSeverityTable(sb, run);
        AppendPerAgentFindings(sb, run);
        AppendAcceptanceCriteriaSection(sb, run);
        AppendInlineCommentNotice(sb, inlineCommentNotice);

        sb.AppendLine(AgentPostFooter.Format(run, AgentPostFooter.CostLabel, PipelineConstants.AutomatedReviewSuffix));

        return sb.ToString();
    }

    /// <summary>Appends AI-generated change and verdict summaries to the output.</summary>
    private static void AppendAiSummaries(StringBuilder sb, PipelineRun run)
    {
        var truncatedChange = ReviewSummaryParser.TruncateAtSentenceBoundary(run.CodeReviewChangeSummary);
        if (truncatedChange is not null)
        {
            sb.AppendLine($"**Changes**: {truncatedChange}");
            sb.AppendLine();
        }

        var truncatedVerdict = ReviewSummaryParser.TruncateAtSentenceBoundary(run.CodeReviewVerdictSummary);
        if (truncatedVerdict is not null)
        {
            sb.AppendLine($"**Review verdict**: {truncatedVerdict}");
            sb.AppendLine();
        }

        if (run.CodeReviewAgentsRun.Count > 0)
            sb.AppendLine($"**Review Agents**: {string.Join(", ", run.CodeReviewAgentsRun)}");
        sb.AppendLine();
    }

    /// <summary>Appends the severity summary table (or "No issues found") to the output.</summary>
    private static void AppendSeverityTable(StringBuilder sb, PipelineRun run)
    {
        if (run.CodeReviewCriticalCount == 0 && run.CodeReviewWarningCount == 0
            && run.CodeReviewSuggestionCount == 0)
        {
            sb.AppendLine("✅ No issues found.");
        }
        else
        {
            sb.AppendLine("| Severity | Count |");
            sb.AppendLine("|----------|-------|");
            if (run.CodeReviewCriticalCount > 0)
                sb.AppendLine($"| [CRITICAL] | {run.CodeReviewCriticalCount} |");
            if (run.CodeReviewWarningCount > 0)
                sb.AppendLine($"| [WARNING] | {run.CodeReviewWarningCount} |");
            if (run.CodeReviewSuggestionCount > 0)
                sb.AppendLine($"| [SUGGESTION] | {run.CodeReviewSuggestionCount} |");
        }
        sb.AppendLine();
    }

    /// <summary>Appends per-agent findings in collapsible detail blocks.</summary>
    private static void AppendPerAgentFindings(StringBuilder sb, PipelineRun run)
    {
        foreach (var kvp in run.CodeReviewAgentFindings)
        {
            if (string.IsNullOrEmpty(kvp.Value)) continue;
            sb.AppendLine("<details>");
            sb.AppendLine($"<summary>{kvp.Key}</summary>");
            sb.AppendLine();
            sb.AppendLine(kvp.Value);
            sb.AppendLine();
            sb.AppendLine("</details>");
            sb.AppendLine();
        }
    }

    /// <summary>Appends the acceptance criteria compliance table if present.</summary>
    private static void AppendAcceptanceCriteriaSection(StringBuilder sb, PipelineRun run)
    {
        if (run.AcceptanceCriteriaReport is not { Criteria.Count: > 0 } report) return;

        MarkdownTableHelper.AppendAcceptanceCriteriaTable(sb, report, "### 📋 Acceptance Criteria Compliance");
    }

    /// <summary>
    /// Appends the notice about the inline comments, if any. The blank line after it keeps the footer's <c>---</c>
    /// from turning the notice into a heading.
    /// </summary>
    private static void AppendInlineCommentNotice(StringBuilder sb, string? notice)
    {
        if (string.IsNullOrEmpty(notice)) return;

        sb.AppendLine(notice);
        sb.AppendLine();
    }

    /// <summary>
    /// Formats a "Findings by Location" section for use when the provider doesn't support
    /// inline comments but findings have location metadata. Findings are grouped by file path
    /// alphabetically, with each finding as a bullet point showing severity emoji, line number,
    /// and message. Findings within each file are ordered by line number.
    /// </summary>
    /// <param name="findings">Structured findings with non-null FilePath and LineNumber > 0.</param>
    /// <returns>
    /// A Markdown string containing the "Findings by Location" section, or an empty string
    /// if no findings with location data are provided.
    /// </returns>
    public static string FormatFindingsByLocation(IReadOnlyList<StructuredFinding> findings)
    {
        ArgumentNullException.ThrowIfNull(findings);

        // Filter to only findings with location metadata
        var withLocation = findings
            .Where(f => f.FilePath is not null && f.LineNumber > 0)
            .ToList();

        if (withLocation.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        sb.AppendLine("### 📍 Findings by Location");
        sb.AppendLine();

        // Group by file path alphabetically
        var grouped = withLocation
            .GroupBy(f => f.FilePath!)
            .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            sb.AppendLine($"#### {group.Key}");

            // Order findings within each file by line number
            foreach (var finding in group.OrderBy(f => f.LineNumber))
            {
                var emoji = GetSeverityEmoji(finding.Severity);
                sb.AppendLine($"- {emoji} Line {finding.LineNumber}: {finding.Message}");
            }

            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Gets the severity emoji for a given finding severity level.
    /// </summary>
    private static string GetSeverityEmoji(FindingSeverity severity) => severity switch
    {
        FindingSeverity.Critical => "🔴",
        FindingSeverity.Warning => "🟡",
        FindingSeverity.Suggestion => "💡",
        _ => "❓"
    };
}
