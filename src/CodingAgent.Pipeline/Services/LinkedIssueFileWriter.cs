using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Writes pre-fetched linked issues to the workspace as <c>.agent/linked-issue-{id}.md</c>. Text by an unverified
/// author goes under the unverified-input notice. Used by <c>ExtractLinkedIssuesStep</c> (review runs) and
/// <c>WriteLinkedIssueContextStep</c> (implementation runs).
/// </summary>
public static class LinkedIssueFileWriter
{
    /// <summary>Writes one file per linked issue and returns how many files were written.</summary>
    public static async Task<int> WriteAsync(
        string workspacePath, IReadOnlyList<LinkedIssueContext> linkedIssues, Serilog.ILogger logger, CancellationToken ct)
    {
        if (linkedIssues.Count == 0) return 0;

        var issueContextDir = Path.Combine(workspacePath, AgentWorkspacePaths.MetadataDirectory);
        Directory.CreateDirectory(issueContextDir);

        var written = 0;
        foreach (var issue in linkedIssues)
        {
            // Sanitize identifier to prevent path traversal
            var safeId = Path.GetFileName(issue.Identifier);
            if (string.IsNullOrWhiteSpace(safeId) || safeId != issue.Identifier)
            {
                logger.Warning("Skipping linked issue with unsafe identifier: {Identifier}", issue.Identifier);
                continue;
            }

            const int MaxDescriptionLength = 32_768; // 32KB cap
            var text = issue.IsAuthorVerified ? issue.Description : AgentTextNormalizer.Normalize(issue.Description);
            var description = text.Length > MaxDescriptionLength
                ? text[..MaxDescriptionLength] + "\n\n[... truncated ...]"
                : text;
            var filePath = Path.Combine(issueContextDir, $"linked-issue-{safeId}.md");
            var content = issue.IsAuthorVerified
                ? $"# Issue #{issue.Identifier}: {issue.Title}\n\n{description}"
                : $"# Issue #{issue.Identifier}: {AgentTextNormalizer.NormalizeTitle(issue.Title)}\n\n{UnverifiedInputText.SectionHeading}\n\n{UnverifiedInputText.SectionRule}\n\n{description}";
            await File.WriteAllTextAsync(filePath, content, ct);
            written++;
        }

        return written;
    }
}
