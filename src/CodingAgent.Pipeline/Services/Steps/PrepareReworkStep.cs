using System.Text;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services.Steps;

/// <summary>
/// The first step of a PR rework run: ends the run when the pipeline cannot push to the pull request or nobody
/// said what to change, and writes the files the agent reads. It runs before the branch is checked out.
/// </summary>
public sealed class PrepareReworkStep : IPipelineStep
{
    private const string ForkReason =
        "This pull request comes from a fork. The pipeline cannot push to it, so it cannot make changes here.";

    private const string CommentsNotReadReason = "The comments of the pull request could not be read.";

    private const string NoFeedbackReason =
        "There is no feedback on this pull request. Write a comment that says what to change, then add `agent:rework` again.";

    public string StepName => "PrepareRework";

    public async Task<StepResult> ExecuteAsync(PipelineStepContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);
        var run = context.Run;
        var number = run.LinkedPullRequest!.Number;

        using var activity = PipelineTelemetry.ActivitySource.StartActivity("PrepareRework");
        activity?.SetTag("pipeline.run_id", run.RunId);
        activity?.SetTag("pipeline.issue", run.IssueIdentifier);
        PipelineTelemetry.SetProjectTags(activity, run.ProjectId, run.ProjectName);
        activity?.SetTag("pipeline.pr_number", number);

        var pullRequest = await context.RepoProvider.GetOpenPullRequestAsync(number, ct);
        if (pullRequest is null)
            return StepResult.Continue; // merged or closed since the dispatch: CreateBranchStep ends the run

        if (pullRequest.IsFromFork)
            return await EndRunAsync(context, ForkReason, category: null, ct);

        await WritePullRequestFileAsync(run, pullRequest, ct);
        await WriteLinkedIssueFilesAsync(context, ct);

        // A file left by an earlier run must not pass as the comments of this one.
        var conversationFile = Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.PrConversationContextFilePath);
        File.Delete(conversationFile);
        var comments = await PrConversationContextWriter.WriteAsync(context, number, ct);
        if (!File.Exists(conversationFile))
            return await EndRunAsync(context, CommentsNotReadReason, FailureReason.InfrastructureFailure, ct);

        return comments.Any(IsFeedback)
            ? StepResult.Continue
            : await EndRunAsync(context, NoFeedbackReason, category: null, ct);
    }

    /// <summary>Whether a comment can ask for a change. The pipeline's own rework comment only reports one.</summary>
    private static bool IsFeedback(PrConversationComment comment) =>
        comment.IsVerified != false
        && comment.IsResolved != true
        && !comment.IsSystemNote
        && !comment.Body.TrimStart().StartsWith(CommentMarkers.PrRework, StringComparison.Ordinal);

    private static async Task WritePullRequestFileAsync(PipelineRun run, PullRequestSummary pullRequest, CancellationToken ct)
    {
        var verified = run.ReviewPrAuthorVerified;
        var title = verified ? pullRequest.Title : AgentTextNormalizer.NormalizeTitle(pullRequest.Title);
        var description = verified ? pullRequest.Description : AgentTextNormalizer.Normalize(pullRequest.Description);

        var content = new StringBuilder()
            .Append($"# Pull request #{pullRequest.Number}: {title}\n\n")
            .Append($"Branch: {pullRequest.BranchName} → {pullRequest.TargetBranch}\n\n")
            .Append("## Description\n\n");
        if (!verified)
            content.Append($"{UnverifiedInputText.SectionHeading}\n\n{UnverifiedInputText.SectionRule}\n\n");
        content.Append($"{description}\n");

        Directory.CreateDirectory(Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.MetadataDirectory));
        await File.WriteAllTextAsync(
            Path.Combine(run.WorkspacePath!, AgentWorkspacePaths.PullRequestContextFilePath), content.ToString(), ct);
    }

    /// <summary>The linked issues are background only, so a failure to write them does not end the run.</summary>
    private static async Task WriteLinkedIssueFilesAsync(PipelineStepContext context, CancellationToken ct)
    {
        if (context.Run.LinkedIssueContexts is not { Count: > 0 } linkedIssues)
            return;

        try
        {
            await LinkedIssueFileWriter.WriteAsync(context.Run.WorkspacePath!, linkedIssues, context.Logger, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            context.Logger.Warning(ex, "Pipeline {RunId} could not write the linked issue files, continuing without them",
                context.Run.RunId);
        }
    }

    /// <summary>Says on the pull request why the run makes no changes, and fails the run with the same text.</summary>
    private static async Task<StepResult> EndRunAsync(
        PipelineStepContext context, string reason, FailureReason? category, CancellationToken ct)
    {
        await PullRequestReworkComment.TryPostAsync(context.RepoProvider, context.Run,
            PullRequestReworkComment.ForRefusal(context.Run, reason), context.Logger, ct);

        if (category is { } failureCategory)
            await context.FailRunAsync(reason, failureCategory, ct);
        else
            await context.FailRunAsync(reason, ct);

        return StepResult.Stop;
    }
}
