using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>Reads the feedback category labels of a project's newest runs, for the feedback prompt of its next run.</summary>
public static class FeedbackCategoryHistory
{
    /// <summary>
    /// The distinct labels of the newest <see cref="FeedbackConstraints.MaxRecentRunsForCategories"/> runs of
    /// <paramref name="projectId"/> that have feedback, newest first. Labels are written by a model, so only short
    /// plain ones are returned.
    /// </summary>
    public static async Task<FeedbackCategoryLabels> LoadAsync(
        IPipelineRunHistoryService history, string projectId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(history);
        ArgumentException.ThrowIfNullOrEmpty(projectId);

        var runs = await history.GetRunHistoryAsync(
            new RunHistoryQuery(PageSize: FeedbackConstraints.MaxRecentRunsForCategories, FeedbackOnly: true, ProjectId: projectId),
            ct);
        return new FeedbackCategoryLabels
        {
            Harness = PlainLabels(runs.Items.Select(r => r.Feedback?.Harness.Category)),
            Issue = PlainLabels(runs.Items.Select(r => r.Feedback?.Issue?.Category)),
        };
    }

    private static List<string> PlainLabels(IEnumerable<string?> categories) =>
        categories
            .Select(c => c?.Trim() ?? "")
            .Where(IsPlainLabel)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    private static bool IsPlainLabel(string label) =>
        label.Length is > 0 and <= FeedbackConstraints.MaxCategoryLength
        && label.All(c => char.IsLetterOrDigit(c) || " -_/&.,'".Contains(c));
}
