using System.Diagnostics;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// Posts a summary comment on the epic issue listing created and failed sub-issues,
/// then swaps the label to <c>agent:state:epic</c> (partial/full success) or <c>agent:state:error</c>
/// (all creations failed or zero sub-issues attempted).
/// 
/// Summary post failure is non-fatal: the step logs the error and proceeds with the label swap.
/// </summary>
public sealed class PostDecompositionSummaryStep : IPipelineStep
{
    public string StepName => "PostDecompositionSummary";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        using var activity = PipelineTelemetry.ActivitySource.StartActivity("PostDecompositionSummary");
        activity?.SetTag("pipeline.run_id", context.Run.RunId);
        activity?.SetTag("pipeline.issue", context.Run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, context.Run.ProjectId, context.Run.ProjectName);
        activity?.SetTag("pipeline.run_type", context.Run.RunType.ToString());

        context.Callbacks.TransitionTo(PipelineStep.PostingSummary);

        var results = context.Run.SubIssueResults;

        // Determine outcome: zero attempted or all failed → error; otherwise → epic
        // SkippedByCap entries are NOT counted as failures for outcome label logic.
        var attempted = results.Count(r => !r.SkippedByCap);
        var succeeded = results.Count(r => r.Success);
        var failed = results.Count(r => !r.Success && !r.SkippedByCap);
        var skippedByCap = results.Count(r => r.SkippedByCap);
        var allFailed = attempted == 0 || succeeded == 0;

        var targetLabel = allFailed ? AgentLabels.Error : AgentLabels.EpicInProgress;

        // Format summary comment
        var summaryBody = FormatSummaryComment(results, attempted, succeeded, failed, skippedByCap,
            AgentPostFooter.Format(context.Run, AgentPostFooter.CostSoFarLabel, PipelineConstants.AutomatedDecompositionSuffix));

        // Post summary comment (non-fatal on failure)
        try
        {
            await context.IssueOps.PostCommentAsync(context.Run.IssueIdentifier, summaryBody, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Activity.Current?.RecordError(ex, ct);
            context.Logger.Error(ex, "Failed to post decomposition summary comment on issue {IssueId}, proceeding with label swap",
                context.Run.IssueIdentifier);
        }

        // Swap label (non-fatal on failure — run will complete without label transition)
        context.Run.FinalLabel = targetLabel;
        try
        {
            await context.IssueOps.SwapLabelAsync(context.Run.IssueIdentifier, targetLabel, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Activity.Current?.RecordError(ex, ct);
            context.Logger.Error(ex, "Failed to swap label to {Label} on issue {IssueId}, run will complete without label transition",
                targetLabel, context.Run.IssueIdentifier);
        }

        if (allFailed)
        {
            var reason = attempted == 0
                ? "Zero sub-issues attempted"
                : "All sub-issue creations failed";
            context.Logger.Warning("{Reason} for epic {IssueId}", reason, context.Run.IssueIdentifier);
        }
        else
        {
            context.Logger.Information(
                "Decomposition complete for epic {IssueId}: {Succeeded}/{Attempted} sub-issues created{SkippedInfo}",
                context.Run.IssueIdentifier, succeeded, attempted,
                skippedByCap > 0 ? $", {skippedByCap} skipped by cap" : "");
        }

        return StepResult.Continue;
    }

    /// <summary>
    /// Formats the summary comment with the decomposition-summary marker and a results table.
    /// <paramref name="skippedByCap"/> entries appear in the table with their own status
    /// and are not counted as failures.
    /// </summary>
    internal static string FormatSummaryComment(
        IReadOnlyList<SubIssueCreationResult> results, int attempted, int succeeded, int failed, int skippedByCap = 0,
        string? footer = null)
    {
        var sb = new System.Text.StringBuilder();

        // Marker must be first line
        sb.AppendLine(CommentMarkers.DecompositionSummary);
        sb.AppendLine();
        sb.AppendLine("## 🧩 Decomposition Summary");
        sb.AppendLine();

        if (attempted == 0 && skippedByCap == 0)
        {
            sb.AppendLine("⚠️ No sub-issues were attempted.");
            if (footer is not null)
            {
                sb.AppendLine();
                sb.AppendLine(footer);
            }
            return sb.ToString();
        }

        sb.AppendLine($"**Created:** {succeeded}/{attempted} sub-issues");
        if (failed > 0)
            sb.AppendLine($"**Failed:** {failed}/{attempted} sub-issues");
        if (skippedByCap > 0)
            sb.AppendLine($"**Not created (cap):** {skippedByCap} sub-issue(s) exceeded the configured sub-issue cap");
        sb.AppendLine();

        // Results table
        sb.AppendLine("| # | Title | Status | Link |");
        sb.AppendLine("|---|-------|--------|------|");

        for (var i = 0; i < results.Count; i++)
        {
            var result = results[i];
            string status;
            string link;

            if (result.SkippedByCap)
            {
                status = "⏭️ Not created (cap)";
                link = result.FailureReason ?? "Exceeded sub-issue cap";
            }
            else if (result.Success)
            {
                status = "✅ Created";
                link = result.Url is not null
                    ? $"[#{result.Identifier}]({result.Url})"
                    : result.Identifier ?? "";
            }
            else
            {
                status = "❌ Failed";
                link = result.FailureReason ?? "Unknown error";
            }

            var sanitizedTitle = TextSanitizer.SanitizeMarkdown(result.Title);
            sb.AppendLine($"| {i + 1} | {MarkdownTableHelper.SanitizeTableCell(sanitizedTitle)} | {status} | {link} |");
        }

        if (succeeded > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"_When every sub-issue is closed, the epic is reviewed against its goals. To skip that, close the epic or replace `{AgentLabels.EpicInProgress}` with `{AgentLabels.Done}`._");
        }

        if (footer is not null)
        {
            sb.AppendLine();
            sb.AppendLine(footer);
        }

        return sb.ToString();
    }
}
