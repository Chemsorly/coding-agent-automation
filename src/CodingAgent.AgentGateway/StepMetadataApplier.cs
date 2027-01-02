using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.AgentGateway;

/// <summary>
/// Applies key-value metadata from step transitions to a <see cref="PipelineRun"/>.
/// Extracted from <see cref="AgentJobLifecycleService"/> to keep the 26-branch switch
/// in a dedicated, testable class that grows with new metadata keys without bloating the lifecycle service.
/// Keys are the shared wire names in <see cref="StepMetadataKeys"/>.
/// </summary>
internal static class StepMetadataApplier
{
    /// <summary>
    /// Applies each key/value pair in <paramref name="metadata"/> to the corresponding field on <paramref name="run"/>.
    /// Unknown keys are silently ignored.
    /// </summary>
    internal static void Apply(PipelineRun run, Dictionary<string, string> metadata)
    {
        // Collect code review counts for single-pass atomic update
        int? pendingCritical = null, pendingWarning = null, pendingSuggestion = null;

        foreach (var (key, value) in metadata)
        {
            switch (key)
            {
                case StepMetadataKeys.BranchName:
                    run.BranchName = value;
                    break;
                case StepMetadataKeys.BaselineHealthPassed:
                    run.BaselineHealthPassed = TryParseBool(value);
                    break;
                case StepMetadataKeys.AnalysisSkipped:
                    run.AnalysisSkipped = TryParseBool(value) == true;
                    break;
                case StepMetadataKeys.BrainSkillsResult:
                    run.BrainSkillsResult = value;
                    break;
                case StepMetadataKeys.BrainSkillsBytes:
                    run.BrainSkillsBytes = TryParseInt(value) ?? run.BrainSkillsBytes;
                    break;
                case StepMetadataKeys.BrainSkillsCommit:
                    run.BrainSkillsCommit = value;
                    break;
                case StepMetadataKeys.FilesChangedCount:
                    run.FilesChangedCount = TryParseInt(value) ?? run.FilesChangedCount;
                    break;
                case StepMetadataKeys.LinesAdded:
                    run.LinesAdded = TryParseInt(value) ?? run.LinesAdded;
                    break;
                case StepMetadataKeys.LinesRemoved:
                    run.LinesRemoved = TryParseInt(value) ?? run.LinesRemoved;
                    break;
                case StepMetadataKeys.CodeReviewIterationsCompleted:
                    run.CodeReviewIterationsCompleted = TryParseInt(value) ?? run.CodeReviewIterationsCompleted;
                    break;
                case StepMetadataKeys.CodeReviewIterationsTotal:
                    run.CodeReviewIterationsTotal = TryParseInt(value) ?? run.CodeReviewIterationsTotal;
                    break;
                case StepMetadataKeys.CodeReviewIterationInProgress:
                    run.CodeReviewIterationInProgress = TryParseInt(value) ?? run.CodeReviewIterationInProgress;
                    break;
                case StepMetadataKeys.OpenIssuesDownloaded:
                    run.OpenIssuesDownloaded = TryParseInt(value) ?? run.OpenIssuesDownloaded;
                    break;
                case StepMetadataKeys.DecompositionSubIssuesCreated:
                    run.DecompositionSubIssuesCreated = TryParseInt(value) ?? run.DecompositionSubIssuesCreated;
                    break;
                case StepMetadataKeys.DecompositionSubIssuesAttempted:
                    run.DecompositionSubIssuesAttempted = TryParseInt(value) ?? run.DecompositionSubIssuesAttempted;
                    break;
                case StepMetadataKeys.RetryCount:
                    run.RetryCount = TryParseInt(value) ?? run.RetryCount;
                    break;
                case StepMetadataKeys.InfrastructureRetryCount:
                    run.InfrastructureRetryCount = TryParseInt(value) ?? run.InfrastructureRetryCount;
                    break;
                case StepMetadataKeys.TotalTokens:
                    run.TotalTokens = TryParseLong(value) ?? run.TotalTokens;
                    break;
                case StepMetadataKeys.TotalCost:
                    run.TotalCost = TryParseDecimalInvariant(value) ?? run.TotalCost;
                    break;
                case StepMetadataKeys.CodeReviewCriticalCount:
                    pendingCritical = TryParseInt(value);
                    break;
                case StepMetadataKeys.CodeReviewWarningCount:
                    pendingWarning = TryParseInt(value);
                    break;
                case StepMetadataKeys.CodeReviewSuggestionCount:
                    pendingSuggestion = TryParseInt(value);
                    break;
                case StepMetadataKeys.CodeReviewAgentsRun:
                    run.CodeReviewAgentsRun = value.Split('\x1F', StringSplitOptions.RemoveEmptyEntries);
                    break;
                case StepMetadataKeys.PullRequestUrl:
                    if (!string.IsNullOrEmpty(value))
                        run.PullRequestUrl = value;
                    break;
                case StepMetadataKeys.PullRequestNumber:
                    if (!string.IsNullOrEmpty(value))
                        run.PullRequestNumber = value;
                    break;
                case StepMetadataKeys.IsDraftPr:
                    run.IsDraftPr = TryParseBool(value) ?? run.IsDraftPr;
                    break;
            }
        }

        // Apply code review counts atomically in a single call (avoids iteration-order dependency)
        if (pendingCritical.HasValue || pendingWarning.HasValue || pendingSuggestion.HasValue)
        {
            run.SetCodeReviewCounts(
                pendingCritical ?? run.CodeReviewCriticalCount,
                pendingWarning ?? run.CodeReviewWarningCount,
                pendingSuggestion ?? run.CodeReviewSuggestionCount);
        }
    }

    private static int? TryParseInt(string value) =>
        int.TryParse(value, out var n) ? n : null;

    private static long? TryParseLong(string value) =>
        long.TryParse(value, out var n) ? n : null;

    private static bool? TryParseBool(string value) =>
        bool.TryParse(value, out var b) ? b : null;

    private static decimal? TryParseDecimalInvariant(string value) =>
        decimal.TryParse(value, System.Globalization.NumberStyles.Any,
            System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : null;
}
