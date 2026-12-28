using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Shared formatting utilities for branch names, PR titles/bodies, and commit messages.
/// Decoupled from any specific provider implementation so the orchestrator doesn't
/// depend on concrete provider types.
/// </summary>
public static partial class PipelineFormatting
{
    private const int MaxBranchNameLength = PipelineConstants.MaxBranchNameLength;

    /// <summary>
    /// Generates a branch name from issue number, title, and run ID.
    /// Pattern: feature/auto-{issueNumber}-{slug}-{shortRunId}
    /// The short run ID suffix ensures re-runs for the same issue don't collide with existing remote branches.
    /// The slug is truncated to keep the total branch name under <see cref="MaxBranchNameLength"/> characters.
    /// </summary>
    public static string GenerateBranchName(string issueNumber, string title, string? runId = null)
    {
        var slug = GenerateSlug(title);
        var suffix = runId != null ? $"-{runId[..8]}" : "";
        var prefix = $"{PipelineConstants.BranchPrefix}{issueNumber}";

        if (!string.IsNullOrEmpty(slug))
        {
            var maxSlugLength = MaxBranchNameLength - prefix.Length - 1 - suffix.Length; // 1 for the hyphen before slug
            if (maxSlugLength > 0)
            {
                if (slug.Length > maxSlugLength)
                    slug = slug[..maxSlugLength].TrimEnd('-');
                return $"{prefix}-{slug}{suffix}";
            }
        }

        var result = $"{prefix}{suffix}";
        return result.Length > MaxBranchNameLength ? result[..MaxBranchNameLength] : result;
    }

    /// <summary>
    /// Generates a PR title in conventional commit format.
    /// </summary>
    public static string GeneratePrTitle(string issueTitle, string issueReference, string commitType = ConventionalCommitTypes.Feature)
    {
        ArgumentNullException.ThrowIfNull(commitType);
        return $"{commitType}: {issueTitle} ({issueReference})";
    }

    /// <summary>Maximum character length for a comment body in the PR description before truncation.</summary>
    private const int MaxCommentLength = PipelineConstants.MaxCommentLength;

    /// <summary>
    /// Generates a PR body with issue context, input comments, issue reference, and acceptance criteria compliance.
    /// </summary>
    public static string GeneratePrBody(PrBodyParameters parameters)
    {
        var sb = new StringBuilder();

        if (parameters.IsDraft)
        {
            sb.AppendLine("⚠️ **This is a draft PR — implementation is incomplete.**");
            sb.AppendLine();
        }

        // Issue context — link to the issue instead of duplicating its body
        sb.AppendLine("## Issue Context");
        sb.AppendLine($"**{parameters.IssueTitle}** ({parameters.IssueReference})");
        sb.AppendLine();

        // Input comments
        AppendInputComments(sb, parameters.Comments);

        if (parameters.CloseReference is not null)
        {
            sb.AppendLine("## Issue Reference");
            sb.AppendLine(parameters.CloseReference);
            sb.AppendLine();
        }

        AppendComplianceSection(sb, parameters.ComplianceReport, parameters.QualityGateFixAttempts);

        // "so far": agent calls after this update (PR description, reflection, CI fixes) still add to the run's cost.
        sb.AppendLine(AgentPostFooter.Format(
            parameters.ModelName, AgentPostFooter.CostSoFarLabel, parameters.CostText, PipelineConstants.AutomatedCommitSuffix));

        return sb.ToString().TrimEnd();
    }

    /// <summary>The message of the commit a PR rework run adds to the pull request.</summary>
    public const string ReworkCommitMessage = "fix: address review feedback\n\n" + PipelineConstants.AutomatedCommitSuffix;

    /// <summary>
    /// Generates a commit message in conventional format.
    /// </summary>
    public static string GenerateCommitMessage(string title, string issueReference, string commitType = ConventionalCommitTypes.Feature)
    {
        ArgumentNullException.ThrowIfNull(commitType);
        return $"{commitType}: {title} ({issueReference})\n\n{PipelineConstants.AutomatedCommitSuffix}";
    }

    /// <summary>Shown under the acceptance-criteria table when the quality-gate fix loop changed code after the check.</summary>
    internal const string QualityGateFixesAfterCheckNote =
        "ℹ️ These criteria and the code review were checked before the quality-gate fixes ({0} attempt(s)). The quality gates checked the fixes; the review agents did not.";

    private static void AppendComplianceSection(StringBuilder sb, AcceptanceCriteriaReport? report, int qualityGateFixAttempts)
    {
        if (report is null || report.Criteria.Count == 0)
            return;

        MarkdownTableHelper.AppendAcceptanceCriteriaTable(sb, report, "## Acceptance Criteria Compliance");

        if (qualityGateFixAttempts > 0)
        {
            sb.AppendLine(string.Format(CultureInfo.InvariantCulture, QualityGateFixesAfterCheckNote, qualityGateFixAttempts));
            sb.AppendLine();
        }
    }

    private static void AppendInputComments(StringBuilder sb, IReadOnlyList<IssueComment>? comments)
    {
        if (comments == null || comments.Count == 0)
            return;

        // On the raw body: the markers are HTML comments, which the normalizer removes.
        var kept = comments
            .Where(c => !PromptBuilder.ExcludedCommentMarkers.Any(marker => c.Body.Contains(marker)))
            .ToList();
        var filtered = IssueCommentCaps.TakeLastPerKind(kept, PipelineConstants.OutputTailLineCount);

        if (filtered.Count == 0)
            return;

        sb.AppendLine("## Input Comments");
        foreach (var comment in filtered)
        {
            if (comment.IsVerified == false)
            {
                // Normalized because the next review reads this body as verified text. Normalizing removes U+200B,
                // so the guard that stops a mention from notifying anyone goes in after it. Line breaks become
                // spaces: a break would start a second bullet or a section that carries no label.
                var guarded = AgentTextNormalizer.Normalize(comment.Body).Replace("@", "@\u200B")
                    .ReplaceLineEndings(" ");
                var body = TruncateMarkdown(guarded, MaxCommentLength);
                sb.AppendLine($"- **@{comment.Author}** ({comment.CreatedAt:yyyy-MM-dd HH:mm} UTC) {UnverifiedInputText.PrBodyLabel}: {body}");
            }
            else
            {
                var body = TruncateMarkdown(comment.Body, MaxCommentLength);
                sb.AppendLine($"- **@{comment.Author}** ({comment.CreatedAt:yyyy-MM-dd HH:mm} UTC): {body}");
            }
        }
        sb.AppendLine();
    }

    /// <summary>
    /// Truncates a markdown string to the specified length and ensures any open
    /// code fences (```) are properly closed so downstream markdown isn't swallowed.
    /// </summary>
    private static string TruncateMarkdown(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;

        var truncated = text[..maxLength] + "…";

        // Count code fence markers (``` at line start) in the truncated text.
        // An odd count means a fence was left open.
        var fenceCount = 0;
        foreach (var line in truncated.Split('\n').Where(l => l.TrimStart().StartsWith("```", StringComparison.Ordinal)))
            fenceCount++;

        if (fenceCount % 2 != 0)
            truncated += "\n```";

        return truncated;
    }

    /// <summary>
    /// Formats a one-line quality gate summary with emoji status indicators.
    /// Example: "🏗️ Quality gates: Compilation ✅ | Tests ✅ (42 passed, 0 failed) | External CI ✅"
    /// </summary>
    public static string FormatQualityGateSummary(QualityGateReport report)
    {
        var parts = new List<string>
        {
            $"Compilation {(report.Compilation.Passed ? "✅" : "❌")}",
            FormatTestGateSummary(report.Tests)
        };

        if (report.ExternalCi is not null)
            parts.Add($"External CI {(report.ExternalCi.Passed ? "✅" : "❌")}");

        return $"🏗️ Quality gates: {string.Join(" | ", parts)}";
    }

    private static string FormatTestGateSummary(GateResult? tests)
    {
        if (tests is null) return "Tests N/A";
        var status = tests.Passed ? "✅" : "❌";
        if (tests.TestsPassed.HasValue || tests.TestsFailed.HasValue)
            return $"Tests {status} ({tests.TestsPassed ?? 0} passed, {tests.TestsFailed ?? 0} failed)";
        return $"Tests {status}";
    }

    [GeneratedRegex(@"[^a-z0-9]+")]
    private static partial Regex NonAlphanumericPattern();

    private static string GenerateSlug(string title)
    {
        if (string.IsNullOrWhiteSpace(title))
            return string.Empty;

        var slug = title.ToLowerInvariant();
        slug = NonAlphanumericPattern().Replace(slug, "-");
        slug = slug.Trim('-');
        return slug;
    }
}
