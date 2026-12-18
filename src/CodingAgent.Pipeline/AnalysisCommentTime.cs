using System.Globalization;
using System.Text.RegularExpressions;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline;

/// <summary>
/// The time an analysis comment's analysis was written. A refreshed analysis edits the comment in place, so the
/// comment's CreatedAt stays at the first analysis; the marker carries the time of the latest one.
/// </summary>
public static partial class AnalysisCommentTime
{
    /// <summary>The HTML marker for <paramref name="writtenAtUtc"/>, e.g. <c>&lt;!-- agent:analysis-at:2026-12-17T10:00:00Z --&gt;</c>.</summary>
    public static string Marker(DateTime writtenAtUtc) =>
        $"<!-- agent:analysis-at:{writtenAtUtc.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)} -->";

    /// <summary>
    /// The marker's time when present, not earlier than <see cref="IssueComment.CreatedAt"/> and not in the future;
    /// otherwise <see cref="IssueComment.CreatedAt"/> (comments written before this marker existed).
    /// </summary>
    public static DateTime Of(IssueComment analysisComment, DateTime utcNow)
    {
        ArgumentNullException.ThrowIfNull(analysisComment);

        var matches = MarkerPattern().Matches(analysisComment.Body);
        if (matches.Count == 0)
            return analysisComment.CreatedAt;

        var match = matches[^1];
        if (!DateTime.TryParseExact(
                match.Groups[1].Value,
                "yyyy-MM-ddTHH:mm:ssZ",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var t))
        {
            return analysisComment.CreatedAt;
        }

        return t >= analysisComment.CreatedAt && t <= utcNow.AddMinutes(5)
            ? t
            : analysisComment.CreatedAt;
    }

    [GeneratedRegex(@"<!-- agent:analysis-at:(\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}Z) -->", RegexOptions.None, matchTimeoutMilliseconds: 1000)]
    private static partial Regex MarkerPattern();
}
