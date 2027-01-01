using System.Diagnostics;
using CodingAgent.Pipeline.Brain;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Steps;
using CodingAgent.Pipeline.Telemetry;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Shared helper that fetches PR conversation comments, formats them, and writes the
/// result to the agent workspace. Used by both <see cref="Steps.ExtractLinkedIssuesStep"/>
/// (review pipeline) and <see cref="Steps.WritePrConversationContextStep"/> (rework pipeline).
/// Non-fatal: if any step fails, the pipeline continues without the context file.
/// </summary>
public static class PrConversationContextWriter
{
    /// <summary>
    /// Fetches PR comments, formats them via <see cref="PrConversationContextFormatter"/>,
    /// and writes the result to <c>.agent/pr-conversation-context.md</c> in the workspace.
    /// On any non-cancellation exception the error is recorded and a warning is logged —
    /// the pipeline continues without the file (best-effort policy).
    /// </summary>
    public static async Task<IReadOnlyList<PrConversationComment>> WriteAsync(PipelineStepContext context, int prNumber, CancellationToken ct)
    {
        try
        {
            var prAuthor = context.Run.ReviewPrAuthor ?? "";

            var comments = await context.RepoProvider.ListPullRequestCommentsAsync(prNumber, prAuthor, ct);

            var contextDir = Path.Combine(context.Run.WorkspacePath!, AgentWorkspacePaths.MetadataDirectory);
            Directory.CreateDirectory(contextDir);

            var content = PrConversationContextFormatter.Format(comments.Select(WithoutOutsideText).ToList());
            var filePath = Path.Combine(context.Run.WorkspacePath!, AgentWorkspacePaths.PrConversationContextFilePath);
            await File.WriteAllTextAsync(filePath, content, ct);

            var unverified = comments.Count(c => c.IsVerified == false);
            Activity.Current?.SetTag(UnverifiedInputTelemetry.CommentsTotalTag, comments.Count);
            Activity.Current?.SetTag(UnverifiedInputTelemetry.CommentsUnverifiedTag, unverified);
            context.Logger.Information(
                "Wrote PR conversation context ({CommentCount} comments, {UnverifiedComments} unverified) to {FilePath} for PR #{PrNumber}",
                comments.Count, unverified, AgentWorkspacePaths.PrConversationContextFilePath, prNumber);

            return comments;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Activity.Current?.RecordError(ex, ct);
            context.Logger.Warning(ex,
                "Failed to write PR conversation context for PR #{PrNumber}, review will proceed without it",
                prNumber);
            return [];
        }
    }

    /// <summary>
    /// A comment by somebody outside the repository shows who wrote it and when, without its text. A maintainer who wants
    /// a reviewer to read it quotes it.
    /// </summary>
    private static PrConversationComment WithoutOutsideText(PrConversationComment comment) => comment.IsVerified != false
        ? comment
        : new PrConversationComment
        {
            Author = comment.Author,
            CreatedAt = comment.CreatedAt,
            Body = OutsideText.LeftOut,
            IsBot = comment.IsBot,
            IsAuthor = comment.IsAuthor,
            IsVerified = false,
            FilePath = comment.FilePath,
            Line = comment.Line,
            IsResolved = comment.IsResolved,
            IsSystemNote = comment.IsSystemNote
        };
}
