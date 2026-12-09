using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.Services;

/// <summary>Which half of a run's <see cref="RunFeedback"/> is ranked.</summary>
public enum FeedbackKind { Harness, Issue }

/// <summary>One run's feedback within a category.</summary>
public sealed record FeedbackEntry(
    string RunId, string IssueIdentifier, string IssueTitle, string? ProjectName,
    DateTimeOffset StartedAt, FeedbackOutcome Outcome, string Text);

/// <summary>A feedback category and the runs that reported it, newest first.</summary>
// TODO: Entries[0] is accessed in Rank's sort key (ThenByDescending) and in orderedPairs[0] without
// a bounds check. FeedbackCategoryGroup is a public record whose primary constructor accepts any
// IReadOnlyList<FeedbackEntry>, including an empty list. If an instance is ever constructed externally
// with Entries = [], both the secondary sort and FeedbackCategoryCard's Entries[0] render will throw
// IndexOutOfRangeException. Consider adding a guard in the constructor or restricting construction
// to internal callers only.
public sealed record FeedbackCategoryGroup(string Category, IReadOnlyList<FeedbackEntry> Entries)
{
    public int Count => Entries.Count;
    public int FailureCount => Entries.Count(e => e.Outcome == FeedbackOutcome.Failure);
}

/// <summary>
/// Groups the runs' feedback by category so recurring problems show up: the Insights page's
/// "Harness feedback" and "Issue feedback" cards.
/// </summary>
public static class FeedbackCategoryRanking
{
    public const string Uncategorized = "Uncategorized";
    public const int MaxTextLength = 200;

    /// <summary>
    /// Groups the feedback from <paramref name="runs"/> by category for the given <paramref name="kind"/>.
    /// Only runs with non-null <see cref="PipelineRunSummary.Feedback"/> and content matching the kind are included.
    /// Groups are ordered by count descending, then by newest entry's StartedAt descending, then by Category (ordinal).
    /// </summary>
    public static IReadOnlyList<FeedbackCategoryGroup> Rank(IEnumerable<PipelineRunSummary> runs, FeedbackKind kind)
    {
        // Build a flat list of (resolvedCategory, entry) pairs
        var pairs = new List<(string RawCategory, FeedbackEntry Entry)>();

        foreach (var run in runs)
        {
            if (TryBuildPair(run, kind, out var pair))
                pairs.Add(pair);
        }

        // Group by category (case-insensitive)
        return pairs
            .GroupBy(p => p.RawCategory, StringComparer.OrdinalIgnoreCase)
            .Select(BuildGroup)
            .OrderByDescending(g => g.Count)
            .ThenByDescending(g => g.Entries[0].StartedAt)
            .ThenBy(g => g.Category, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Builds the resolved (category, entry) pair for a run, if it has content of the kind.</summary>
    private static bool TryBuildPair(
        PipelineRunSummary run,
        FeedbackKind kind,
        out (string RawCategory, FeedbackEntry Entry) pair)
    {
        pair = default;
        if (run.Feedback is not { } feedback)
            return false;

        string? rawCategory;
        string text;

        if (kind == FeedbackKind.Harness)
        {
            if (!TryReadHarness(feedback.Harness, out rawCategory, out text))
                return false;
        }
        else // Issue
        {
            if (!TryReadIssue(feedback.Issue, out rawCategory, out text))
                return false;
        }

        pair = (ResolveCategory(rawCategory), BuildEntry(run, feedback.Outcome, NormaliseText(text)));
        return true;
    }

    /// <summary>Reads the harness category and text; false when the run has no harness content.</summary>
    private static bool TryReadHarness(HarnessFeedback h, out string? rawCategory, out string text)
    {
        rawCategory = null;
        text = "";

        if (!HasHarnessContent(h))
            return false;

        rawCategory = h.Category;
        text = HarnessText(h);
        return true;
    }

    /// <summary>Reads the issue category and text; false when the run has no issue content.</summary>
    private static bool TryReadIssue(IssueFeedback? issue, out string? rawCategory, out string text)
    {
        rawCategory = null;
        text = "";

        if (issue is null)
            return false;

        // A run has an entry when Issue has a non-blank Category or Description
        if (string.IsNullOrWhiteSpace(issue.Category) && string.IsNullOrWhiteSpace(issue.Description))
            return false;

        rawCategory = issue.Category;
        text = FirstNonBlank(issue.Description, issue.HumanActionNeeded);
        return true;
    }

    /// <summary>A run has harness content when any harness field is present.</summary>
    private static bool HasHarnessContent(HarnessFeedback h) =>
        !string.IsNullOrWhiteSpace(h.Category) ||
        !string.IsNullOrWhiteSpace(h.StuckReason) ||
        h.MissingContext.Count > 0 ||
        h.MissingCapabilities.Count > 0 ||
        h.PromptIssues.Count > 0 ||
        h.Suggestions.Count > 0;

    /// <summary>First non-blank of StuckReason, MissingContext[0], MissingCapabilities[0],
    /// PromptIssues[0], Suggestions[0]; otherwise "".</summary>
    private static string HarnessText(HarnessFeedback h) =>
        FirstNonBlank(
            h.StuckReason,
            h.MissingContext.Count > 0 ? h.MissingContext[0] : null,
            h.MissingCapabilities.Count > 0 ? h.MissingCapabilities[0] : null,
            h.PromptIssues.Count > 0 ? h.PromptIssues[0] : null,
            h.Suggestions.Count > 0 ? h.Suggestions[0] : null);

    /// <summary>Trim text and truncate if over <see cref="MaxTextLength"/>.</summary>
    private static string NormaliseText(string text)
    {
        text = text.Trim();
        return text.Length > MaxTextLength ? text[..MaxTextLength] + "…" : text;
    }

    /// <summary>Resolve category: trim, blank → <see cref="Uncategorized"/>.</summary>
    private static string ResolveCategory(string? rawCategory) =>
        string.IsNullOrWhiteSpace(rawCategory) ? Uncategorized : rawCategory.Trim();

    private static FeedbackEntry BuildEntry(PipelineRunSummary run, FeedbackOutcome outcome, string text) =>
        new(
            RunId: run.RunId,
            IssueIdentifier: run.IssueIdentifier.Value,
            IssueTitle: run.IssueTitle,
            ProjectName: run.ProjectName,
            StartedAt: run.StartedAtOffset,
            Outcome: outcome,
            Text: text);

    /// <summary>Builds one category group, ordered newest first.</summary>
    private static FeedbackCategoryGroup BuildGroup(IGrouping<string, (string RawCategory, FeedbackEntry Entry)> g)
    {
        // Order pairs by StartedAt descending — newest first
        var orderedPairs = g.OrderByDescending(p => p.Entry.StartedAt).ToList();

        // Entries (newest first)
        var entries = orderedPairs.Select(p => p.Entry).ToList();

        // Group's Category is the trimmed spelling of the newest entry's category
        string groupCategory = orderedPairs[0].RawCategory;

        return new FeedbackCategoryGroup(groupCategory, entries);
    }

    private static string FirstNonBlank(params string?[] candidates)
    {
        foreach (var s in candidates)
            if (!string.IsNullOrWhiteSpace(s))
                return s;
        return "";
    }
}
