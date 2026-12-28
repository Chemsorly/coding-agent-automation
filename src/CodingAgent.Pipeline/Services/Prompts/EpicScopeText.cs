using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services.Prompts;

/// <summary>
/// The "Scope boundary" section for a run on one part of an epic: the other parts, whether they are done, and what the
/// agent does with work that is not its own.
/// </summary>
internal static class EpicScopeText
{
    internal const int MaxParts = 40;
    internal const int MaxTitleChars = 150;

    internal const string WorkRule =
        "Do only what this issue asks for. When something is missing that belongs to another part, or to no part, do not add it: say so in your analysis or final answer, so that the PR description can name it. Refer to another part only by its number or link, never by its title, because it may be private. An open part is no reason to call this issue not ready.\n\n" +
        "Three things are still yours: the smallest piece without which this issue's own acceptance criteria cannot pass (name it too), checks that already failed before your change, and what a person asks for in a review of this pull request.";

    // NOTE [WARNING] ReviewRule gives reviewers the part titles (possibly from a private tracker) without the "never by
    // its title" rule that WorkRule and PrRule have, so a reviewer told to report another part's job as [WARNING] can
    // name a private title; BuildWarningsFixPrompt (addNoteComments true) then tells the fix agent to commit the
    // finding's text as a code comment, against its WorkRule, and BrainEvidenceRecorder.RecordReview also copies finding
    // text into the brain inbox. The issue fixes the rule text verbatim.
    internal const string ReviewRule =
        "Judge the work against this issue only. What belongs to another part is not missing here: do not report it. When the work does another part's job, report that as [WARNING]. Not a finding: the smallest piece without which this issue's own acceptance criteria cannot pass, and what a person asked for in a review of this pull request.";

    internal const string PrRule =
        "If the work left something out because it belongs to another part of the epic, or to no part, say so under Summary. Do not list the other parts just because they exist. Refer to another part only by its number or link, never by its title, because it may be private.";

    /// <summary>For the agents that do the work. Null when the run's issue is no part of an epic.</summary>
    public static string? ForWork(PipelineRun run) => Build(run.EpicScope, run.IssueUrl, WorkRule);

    /// <summary>For the agents that review the work. Null when the run's issue is no part of an epic.</summary>
    public static string? ForReview(PipelineRun run) => Build(run.EpicScope, run.IssueUrl, ReviewRule);

    /// <summary>For the agent that writes the PR description. Null when the run's issue is no part of an epic.</summary>
    public static string? ForPrDescription(PipelineRun run) => Build(run.EpicScope, run.IssueUrl, PrRule);

    /// <summary><paramref name="prompt"/> with the section after it, or unchanged when there is none.</summary>
    public static string Append(string prompt, string? section) =>
        section is null ? prompt : prompt + "\n\n" + section;

    internal static string? Build(EpicScope? scope, string? ownIssueUrl, string rule)
    {
        // Without the run's own URL its issue would be listed as another part
        if (scope is null || string.IsNullOrEmpty(ownIssueUrl))
            return null;

        var others = scope.Parts
            .Where(p => p.Url is null || !string.Equals(Canonical(p.Url), Canonical(ownIssueUrl), StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.IsClosed)
            .ToList();
        if (others.Count == 0)
            return null;

        var lines = new List<string>
        {
            "## Scope boundary",
            "",
            $"This issue is one part of the epic {Reference(scope.Url, scope.Identifier, ownIssueUrl)} \"{OneLine(UnverifiedInputText.Title(scope))}\". Every other part has its own issue and its own run:",
            "",
        };
        lines.AddRange(others.Take(MaxParts).Select(p =>
            $"- {Reference(p.Url, p.Identifier, ownIssueUrl)} {OneLine(UnverifiedInputText.Title(p))} — {State(p, ownIssueUrl)}"));
        if (others.Count > MaxParts)
            lines.Add($"- … and {others.Count - MaxParts} more parts. None of them is your task.");
        lines.Add("");
        lines.Add(rule);
        return string.Join("\n", lines);
    }

    private static string State(EpicPart part, string ownIssueUrl)
    {
        if (!part.IsClosed)
            return "open: another run builds it. Do not build it.";
        if (part.CloseReason is not (null or "completed"))
            return "closed without being built. Do not build it.";
        if (!IsSameTracker(part.Url, ownIssueUrl))
            return "closed, in another repository: its code is not in this workspace.";
        return part.CloseReason is null
            ? "closed: check that it is in the code before you rely on it. Do not build it."
            : "done: check the code and use it. Do not build it again.";
    }

    /// <summary>"#12" in the run's own tracker, the link otherwise: numbers are unique only within a tracker.</summary>
    private static string Reference(string? url, string identifier, string ownIssueUrl) =>
        url is null || IsSameTracker(url, ownIssueUrl) ? $"#{identifier}" : url;

    /// <summary>Issue URLs of one tracker differ only in the number after the last slash.</summary>
    private static bool IsSameTracker(string? url, string ownIssueUrl) =>
        url is not null && string.Equals(WithoutNumber(Canonical(url)), WithoutNumber(Canonical(ownIssueUrl)), StringComparison.OrdinalIgnoreCase);

    private static string WithoutNumber(string url) => url[..(url.LastIndexOf('/') + 1)];

    /// <summary>GitLab serves one issue under <c>/-/issues/</c> and under <c>/-/work_items/</c>.</summary>
    private static string Canonical(string url) => url.Replace("/-/work_items/", "/-/issues/", StringComparison.OrdinalIgnoreCase);

    private static string OneLine(string title)
    {
        var line = string.Concat(title.Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c)).Trim();
        if (line.Length <= MaxTitleChars)
            return line;
        // Never cut an emoji in half
        var cut = char.IsHighSurrogate(line[MaxTitleChars - 1]) ? MaxTitleChars - 1 : MaxTitleChars;
        return line[..cut] + "…";
    }
}
