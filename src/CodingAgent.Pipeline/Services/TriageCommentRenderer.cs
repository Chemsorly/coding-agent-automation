using System.Text;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services;

/// <summary>
/// Renders a triage result as the comment posted on a tracker issue. The markup is the pipeline's; every
/// value the agent wrote goes through <see cref="TextSanitizer.SanitizeMarkdown"/> first, so agent text cannot
/// break the markup, the marker or mention people. The comment stays under
/// <see cref="TriageConstants.MaxCommentChars"/>: draft bodies (and an epic check's goal texts) are shortened
/// first, then the investigated details, then the evidence; the full report is always in the app.
/// An epic check has its own marker, heading, goals table and closing line.
/// </summary>
public static class TriageCommentRenderer
{
    private const int ShortDraftBodyChars = 1_500;
    private const int ShortEvidenceCount = 15;
    private const int ShortGoalChars = 300;

    private enum Detail { Full, ShortDrafts, ShortInvestigated, ShortEvidence }

    public static string Render(TriageResult result, string? footer = null, bool isEpicCheck = false)
    {
        ArgumentNullException.ThrowIfNull(result);

        foreach (var detail in Enum.GetValues<Detail>())
        {
            var comment = RenderAt(result, detail, footer, isEpicCheck);
            if (comment.Length <= TriageConstants.MaxCommentChars)
                return comment;
        }

        var last = RenderAt(result, Detail.ShortEvidence, footer, isEpicCheck);
        const string Cut = "\n\n…(cut — the full report is in Coding Agent → Triage)";
        return last[..(TriageConstants.MaxCommentChars - Cut.Length)] + Cut;
    }

    private static string RenderAt(TriageResult result, Detail detail, string? footer, bool isEpicCheck)
    {
        var sb = new StringBuilder();
        sb.AppendLine(isEpicCheck ? TriageConstants.EpicCheckMarker : TriageConstants.CommentMarker);
        sb.AppendLine(isEpicCheck ? "## Epic check" : "## Triage: root cause analysis");
        sb.AppendLine();

        if (isEpicCheck)
        {
            AppendEpicResult(sb, result);
            AppendGoals(sb, result, detail);
        }
        else
        {
            AppendVerdict(sb, result);
        }
        AppendCausalChain(sb, result);
        AppendEvidence(sb, result, detail);
        AppendHypotheses(sb, result);
        AppendInvestigated(sb, result, detail);
        AppendNotChecked(sb, result);
        AppendQuestions(sb, result);
        AppendDrafts(sb, result, detail, isEpicCheck);

        sb.AppendLine("---");
        sb.AppendLine(ClosingLine(result.Verdict, isEpicCheck));
        if (footer is not null)
        {
            sb.AppendLine();
            sb.AppendLine(footer);
        }
        return sb.ToString();
    }

    private static string ClosingLine(TriageVerdict verdict, bool isEpicCheck)
    {
        if (!isEpicCheck)
        {
            return "_Review, edit and create the proposed issues in Coding Agent → Triage. To ask for another attempt, " +
                   "comment with your feedback or answers, then replace the status label with `agent:triage`._";
        }

        return verdict == TriageVerdict.GoalsMet
            ? "_Every goal is met. You can close this epic._"
            : "_Review, edit and create the proposed issues in Coding Agent → Triage. To check again, " +
              "comment with your feedback or answers, then replace the status label with `agent:epic-check`._";
    }

    private static void AppendEpicResult(StringBuilder sb, TriageResult result)
    {
        sb.AppendLine($"**Result:** {VerdictText(result.Verdict)}");
        sb.AppendLine();
        sb.AppendLine(V(result.Summary));
        sb.AppendLine();
    }

    private static void AppendGoals(StringBuilder sb, TriageResult result, Detail detail)
    {
        if (result.Goals.Count == 0) return;
        sb.AppendLine("### Goals");
        sb.AppendLine();
        sb.AppendLine("| Goal | Result | Why |");
        sb.AppendLine("|---|---|---|");

        // Shortened with the drafts: many long goals fill the whole comment and would cut off what follows them
        string Fit(string value) =>
            detail >= Detail.ShortDrafts && value.Length > ShortGoalChars ? value[..ShortGoalChars] + "…" : value;

        foreach (var g in result.Goals)
            sb.AppendLine($"| {Cell(Fit(g.Text))} | {GoalStateText(g.State)} | {Cell(Fit(g.Explanation ?? ""))}{EscapeCell(Refs(g.EvidenceIds))} |");
        sb.AppendLine();
    }

    private static void AppendVerdict(StringBuilder sb, TriageResult result)
    {
        var reproduced = "no";
        if (result.Reproduced)
            reproduced = result.Reproduction is { } how ? $"yes ({V(how)})" : "yes";
        sb.Append($"**Verdict:** {VerdictText(result.Verdict)}");
        if (result.Confidence is { } confidence)
            sb.Append($" · **Confidence:** {confidence.ToString().ToLowerInvariant()}");
        sb.AppendLine($" · **Reproduced:** {reproduced}");
        sb.AppendLine();
        sb.AppendLine(V(result.Summary));
        sb.AppendLine();
        if (result.Impact is { } impact)
        {
            sb.AppendLine($"**Impact:** {V(impact)}");
            sb.AppendLine();
        }
        if (result.Verdict == TriageVerdict.Duplicate && result.DuplicateOf is { } duplicate)
        {
            sb.AppendLine($"**Duplicate of:** {V(duplicate)}");
            sb.AppendLine();
        }
    }

    private static void AppendCausalChain(StringBuilder sb, TriageResult result)
    {
        if (result.CausalChain.Count == 0) return;
        sb.AppendLine("### From symptom to cause");
        sb.AppendLine();
        var n = 1;
        foreach (var link in result.CausalChain)
            sb.AppendLine($"{n++}. {ChainPrefix(link.Kind)}{V(link.Text)}{Refs(link.EvidenceIds)}");
        sb.AppendLine();
    }

    private static void AppendEvidence(StringBuilder sb, TriageResult result, Detail detail)
    {
        if (result.Evidence.Count == 0) return;
        var evidence = detail == Detail.ShortEvidence ? result.Evidence.Take(ShortEvidenceCount).ToList() : result.Evidence.ToList();
        sb.AppendLine("### Evidence");
        sb.AppendLine();
        sb.AppendLine("| # | Claim | Source |");
        sb.AppendLine("|---|---|---|");
        foreach (var e in evidence)
        {
            var claim = Cell(e.Claim) + (e.Query is { } q ? $"<br>`{Code(q)}`" : "");
            var source = Cell(e.Source) + (e.Link is { } link && IsHttpUrl(link) ? $" [link]({link})" : "");
            sb.AppendLine($"| {Cell(e.Id)} | {claim} | {source} |");
        }
        if (evidence.Count < result.Evidence.Count)
            sb.AppendLine($"| | …and {result.Evidence.Count - evidence.Count} more in the app | |");
        sb.AppendLine();
    }

    private static void AppendHypotheses(StringBuilder sb, TriageResult result)
    {
        if (result.Hypotheses.Count == 0) return;
        sb.AppendLine("### Hypotheses");
        sb.AppendLine();
        foreach (var h in result.Hypotheses)
            sb.AppendLine($"- **{V(h.Id)}** {V(h.Text)} — {StateText(h.State)}");
        sb.AppendLine();
    }

    private static void AppendInvestigated(StringBuilder sb, TriageResult result, Detail detail)
    {
        if (result.Investigated.Count == 0) return;
        sb.AppendLine($"<details><summary>What I investigated ({result.Investigated.Count} checks)</summary>");
        sb.AppendLine();
        var n = 1;
        foreach (var c in result.Investigated)
        {
            var forPart = c.For is { } f ? $" (for {V(f)})" : "";
            sb.AppendLine(detail >= Detail.ShortInvestigated
                ? $"{n++}. {V(c.Check)} — {V(c.Where)}"
                : $"{n++}. {V(c.Check)} — {V(c.Where)}{forPart}: {V(c.Result)}{Refs(c.EvidenceIds)}");
        }
        sb.AppendLine();
        sb.AppendLine("</details>");
        sb.AppendLine();
    }

    private static void AppendNotChecked(StringBuilder sb, TriageResult result)
    {
        if (result.NotChecked.Count == 0) return;
        sb.AppendLine("### Not checked");
        sb.AppendLine();
        foreach (var g in result.NotChecked)
            sb.AppendLine($"- **{V(g.What)}**: {V(g.Why)}");
        sb.AppendLine();
    }

    private static void AppendQuestions(StringBuilder sb, TriageResult result)
    {
        if (result.Questions.Count == 0) return;
        sb.AppendLine("### Questions");
        sb.AppendLine();
        var n = 1;
        foreach (var q in result.Questions)
            sb.AppendLine($"{n++}. {V(q.Question)}" + (q.Why is { } why ? $" — {V(why)}" : ""));
        sb.AppendLine();
    }

    private static void AppendDrafts(StringBuilder sb, TriageResult result, Detail detail, bool isEpicCheck)
    {
        if (result.Drafts.Count == 0) return;
        sb.AppendLine($"<details open><summary>Proposed issues ({result.Drafts.Count}) — created in Coding Agent after review</summary>");
        sb.AppendLine();
        var n = 1;
        foreach (var d in result.Drafts)
        {
            var kind = isEpicCheck ? "" : $"{KindText(d.Kind)} → ";
            sb.AppendLine($"#### {n++}. {kind}{V(d.TargetRepository)}: {V(d.Title)}");
            sb.AppendLine();
            var body = detail >= Detail.ShortDrafts && d.Body.Length > ShortDraftBodyChars
                ? d.Body[..ShortDraftBodyChars] + "\n\n…(shortened — the full draft is in the app)"
                : d.Body;
            sb.AppendLine(V(body));
            sb.AppendLine();
        }
        sb.AppendLine("</details>");
        sb.AppendLine();
    }

    /// <summary>A value the agent wrote, made safe for the markup around it.</summary>
    private static string V(string value) => TextSanitizer.SanitizeMarkdown(value.Trim());

    private static string Cell(string value) => EscapeCell(V(value));

    /// <summary>Keeps an already sanitised value inside its table cell.</summary>
    private static string EscapeCell(string value) =>
        value.Replace("|", "\\|", StringComparison.Ordinal).Replace("\r", "", StringComparison.Ordinal).Replace("\n", "<br>", StringComparison.Ordinal);

    private static string Code(string value) =>
        TextSanitizer.SanitizeMarkdown(value.Trim())
            .Replace("`", "'", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Replace("\r", "", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal);

    private static string Refs(IReadOnlyList<string> ids) =>
        ids.Count == 0 ? "" : $" ({string.Join(", ", ids.Select(V))})";

    private static bool IsHttpUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
        && !value.Contains(')', StringComparison.Ordinal) && !value.Contains(' ', StringComparison.Ordinal);

    internal static string VerdictText(TriageVerdict verdict) => verdict switch
    {
        TriageVerdict.CauseFound => "cause found",
        TriageVerdict.Inconclusive => "inconclusive",
        TriageVerdict.NotABug => "not a bug",
        TriageVerdict.Duplicate => "duplicate",
        TriageVerdict.GapsFound => "gaps found",
        TriageVerdict.GoalsMet => "goals met",
        _ => verdict.ToString()
    };

    private static string StateText(TriageHypothesisState state) => state switch
    {
        TriageHypothesisState.Confirmed => "confirmed",
        TriageHypothesisState.RuledOut => "ruled out",
        _ => "open"
    };

    private static string GoalStateText(EpicGoalState state) => state switch
    {
        EpicGoalState.Met => "met",
        EpicGoalState.Partly => "partly met",
        _ => "missing"
    };

    private static string ChainPrefix(TriageChainKind kind) => kind switch
    {
        TriageChainKind.Symptom => "**Symptom:** ",
        TriageChainKind.Trigger => "**Trigger:** ",
        TriageChainKind.RootCause => "**Root cause:** ",
        _ => ""
    };

    internal static string KindText(TriageDraftKind kind) => kind switch
    {
        TriageDraftKind.RootFix => "Root fix",
        TriageDraftKind.Mitigation => "Mitigation",
        TriageDraftKind.Prevention => "Prevention",
        _ => kind.ToString()
    };
}
