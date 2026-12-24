using System.Text;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Formats PR conversation comments into the markdown context file
/// consumed by review agents.
/// </summary>
public static class PrConversationContextFormatter
{
    public static string Format(IReadOnlyList<PrConversationComment> comments)
    {
        ArgumentNullException.ThrowIfNull(comments);

        var sb = new StringBuilder();
        sb.AppendLine("# PR Conversation Context");
        sb.AppendLine();

        if (comments.Any(c => c.IsVerified == false))
        {
            sb.AppendLine(UnverifiedInputText.ConversationNote);
            sb.AppendLine();
        }

        var discussion = comments.Where(c => c.FilePath is null && c.IsResolved is null).ToList();
        var reviewThreads = comments.Where(c => c.FilePath is not null || c.IsResolved is not null).ToList();

        if (discussion.Count > 0)
            AppendDiscussionSection(sb, discussion);

        if (reviewThreads.Count > 0)
            AppendReviewThreadSection(sb, reviewThreads);

        if (discussion.Count == 0 && reviewThreads.Count == 0)
        {
            sb.AppendLine("No prior conversation or review comments found.");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Appends the "Discussion Comments" section to the builder.
    /// </summary>
    private static void AppendDiscussionSection(StringBuilder sb, List<PrConversationComment> discussion)
    {
        sb.AppendLine("## Discussion Comments");
        sb.AppendLine();
        foreach (var comment in discussion)
        {
            sb.AppendLine($"### {FormatAttribution(comment)} @{comment.Author} ({comment.CreatedAt:yyyy-MM-dd HH:mm} UTC)");
            sb.AppendLine(FormatBody(comment));
            sb.AppendLine();
        }
    }

    /// <summary>
    /// Appends the "Review Thread Comments" section to the builder.
    /// </summary>
    private static void AppendReviewThreadSection(StringBuilder sb, List<PrConversationComment> reviewThreads)
    {
        sb.AppendLine("## Review Thread Comments");
        sb.AppendLine();
        foreach (var comment in reviewThreads)
        {
            var resolved = comment.IsResolved == true ? " (RESOLVED)" : "";
            var location = FormatLocation(comment);
            sb.AppendLine($"### {FormatAttribution(comment)} @{comment.Author} ({comment.CreatedAt:yyyy-MM-dd HH:mm} UTC){location}{resolved}");
            sb.AppendLine(FormatBody(comment));
            sb.AppendLine();
        }
    }

    /// <summary>
    /// Formats the " — path[:line]" suffix for a review-thread comment, or an empty string when the
    /// comment is not anchored to a file.
    /// </summary>
    private static string FormatLocation(PrConversationComment comment)
    {
        if (comment.FilePath is null)
            return "";
        var line = comment.Line.HasValue ? $":{comment.Line}" : "";
        return $" — {comment.FilePath}{line}";
    }

    private static string FormatBody(PrConversationComment comment) =>
        comment.IsVerified == false ? UnverifiedInputText.QuoteComment(comment.Body) : comment.Body;

    internal static string FormatAttribution(PrConversationComment comment)
    {
        ArgumentNullException.ThrowIfNull(comment);

        if (comment.IsVerified == false)
            return UnverifiedInputText.ConversationLabel;
        if (comment.IsBot)
            return "[BOT]";
        if (comment.IsAuthor)
            return "[HUMAN/AUTHOR]";
        return "[HUMAN]";
    }
}
