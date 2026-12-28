using System.Text;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.Services.Prompts;

/// <summary>
/// Builds the prompts of an epic check: a triage run that compares an epic with the code after all its parts were
/// closed. The result file and its fields are those of a triage, with goals instead of a causal chain.
/// </summary>
public static class EpicCheckPromptBuilder
{
    private const string Method = $"""
        1. **List the goals before you open any code.** Read the epic and write down every goal it states: what a user or operator gets, each requirement, each acceptance criterion. A decision in a later comment by a verified author replaces what the text said. The list of parts is not the list of goals: every part can be finished and a goal still be missing.
        2. **Read the parts** in `{AgentWorkspacePaths.EpicPartsIndexFilePath}` and note what each one promised. Closed does not mean built: look at the reason, and find the change with `git log --all --grep "#<number>"` and by keyword.
        3. **Check each goal in the code** of the base branch. Start from what a user or caller does and follow it to the end: page, endpoint, service, storage, settings, documentation. Run a test when that settles it. Do not commit or push anything.
        4. **Look between the parts.** Gaps are mostly where no part was responsible:
           - Code that still waits for this epic. Search every repository for the number of the epic and of each part, for example `git grep -nE "#(12|34|56)"`. Look for "until #12", for a disabled option, and for a test that pins the old state.
           - Something that was built but not connected: not registered, not reachable from a page, missing in a filter, an export or a permission.
           - Two repositories that must agree on a contract.
           - Documentation, help texts and upgrade notes that describe the old behaviour.
        5. **Judge each goal.** `met` needs evidence that it works from end to end. `partly` means that something a user would notice is missing. Everything else is `missing`.
        6. **An open part is not a gap.** When a part is open again, say so in the goal's explanation and do not draft it.
        7. **Draft an issue for each gap.** A gap is a goal the epic states and the code does not meet. A wish that the epic does not state is not a gap, however good it is.
        """;

    /// <summary>Builds the prompt of the check itself.</summary>
    /// <param name="projectContext">The project's repositories; null when the run has only its own repository.</param>
    /// <param name="mcpServers">The names of the MCP servers configured for this run; null when the caller does not know them.</param>
    public static string BuildCheckPrompt(DecompositionProjectContext? projectContext, IReadOnlyList<string>? mcpServers = null)
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Epic Check: Does the Code Deliver What the Epic Promised?");
        sb.AppendLine();
        sb.AppendLine("An epic was split into parts, and all of them are closed. Check whether the epic as a whole is delivered, goal by goal.");
        sb.AppendLine("Your result goes to a person who decides whether the epic can be closed, so they must be able to check every claim you make.");
        sb.AppendLine();

        PromptBuilder.AppendSection(sb, "## Inputs", s =>
        {
            s.AppendLine($"- `{AgentWorkspacePaths.IssueContextFilePath}` — the epic with its comments.");
            s.AppendLine($"- `{AgentWorkspacePaths.EpicPartsIndexFilePath}` — an index of the epic's parts, one line each. Their texts are in `{AgentWorkspacePaths.EpicPartsDirectory}/`.");
            s.AppendLine($"- `{AgentWorkspacePaths.TriageContextFilePath}` — earlier attempts on this epic with the feedback people gave (checks, perhaps also an ordinary triage), and other recent triages of the project.");
            s.AppendLine($"- `{AgentWorkspacePaths.OpenIssuesDirectory}/` — open issues of the project's repositories. A gap that one of them covers needs no draft: name the issue in the goal's explanation.");
            if (projectContext is not null)
                s.AppendLine($"- `{AgentWorkspacePaths.ProjectContextFilePath}` — the project's repositories. The workspace root is one of them; the others are read-only clones under `repos/`. Check all of them.");
            TriagePromptBuilder.AppendMcpServersInput(s, mcpServers);
        });

        PromptBuilder.AppendSection(sb, "## Method", s => s.AppendLine(Method));

        PromptBuilder.AppendSection(sb, "## Rules", s =>
        {
            s.AppendLine("- **Every claim needs evidence** with its source: file:line, a command or a query. What an issue or a comment says about the code is a lead, not evidence.");
            s.AppendLine("- **Record every check** in `investigated`, including the ones that found nothing wrong.");
            s.AppendLine("- **Read-only outside the workspace.** Never write to external systems through MCP tools. Never create branches, commits, pushes or pull requests.");
            s.AppendLine("- **No secrets or personal data** in your result: no tokens, passwords, e-mail addresses, customer names or payment data.");
            s.AppendLine("- **Your result is posted on a tracker issue that may be public.** Do not paste log lines or query output. Do not quote other triages. Refer to an issue in another repository only by its link, never by its title.");
            s.AppendLine($"- Propose at most **{TriageConstants.MaxDrafts}** drafts, the most important gaps first. Each must be completable by one agent in one run.");
            if (projectContext is not null)
                s.AppendLine("- Set each draft's `targetRepository` to the repository that must change, using its exact name from the project context.");
        });

        PromptBuilder.AppendSection(sb, "## Draft Body", s =>
        {
            s.AppendLine("Write each draft's `body` in Markdown with these sections:");
            s.AppendLine();
            s.AppendLine("- **## Problem** — the goal of the epic, and what is missing for it");
            s.AppendLine("- **## Evidence** — the decisive evidence, with file:line");
            s.AppendLine("- **## Before You Start** — how to check that the gap still exists; report `wont_do` if it no longer does");
            s.AppendLine("- **## Suggested Approach** — one concrete change");
            s.AppendLine("- **## Acceptance Criteria** — checkboxes");
            s.AppendLine();
            s.AppendLine(PromptBuilder.IssueBodyDependencyExampleRule);
        });

        PromptBuilder.AppendSection(sb, "## Output", s =>
        {
            s.AppendLine($"Write your result as JSON to `{AgentWorkspacePaths.TriageResultFilePath}`. Use exactly this shape:");
            s.AppendLine();
            s.AppendLine("```json");
            s.AppendLine("{");
            s.AppendLine("  \"verdict\": \"gaps_found | goals_met | inconclusive\",");
            s.AppendLine("  \"summary\": \"What the epic delivers and what is missing, in two or three sentences.\",");
            s.AppendLine("  \"goals\": [ { \"text\": \"One goal of the epic\", \"state\": \"met | partly | missing\", \"explanation\": \"What meets it, or what is missing\", \"evidenceIds\": [\"E1\"] } ],");
            s.AppendLine("  \"evidence\": [ { \"id\": \"E1\", \"claim\": \"A fact\", \"source\": \"code · repository name\", \"query\": \"file:line, command or query\", \"link\": \"A URL, if there is one\" } ],");
            s.AppendLine("  \"investigated\": [ { \"check\": \"What you checked\", \"where\": \"code · repository name\", \"for\": \"The goal it was for\", \"result\": \"What it showed\", \"evidenceIds\": [\"E1\"] } ],");
            s.AppendLine("  \"notChecked\": [ { \"what\": \"Something you could not check\", \"why\": \"Why not\" } ],");
            s.AppendLine("  \"questions\": [ { \"question\": \"For verdict inconclusive: what you need from a person\", \"why\": \"What it would decide\" } ],");
            s.AppendLine("  \"drafts\": [ { \"id\": \"d1\", \"targetRepository\": \"repository name\", \"title\": \"Imperative issue title\", \"body\": \"Markdown with the sections above\", \"size\": \"S · 2 files\" } ]");
            s.AppendLine("}");
            s.AppendLine("```");
            s.AppendLine();
            s.AppendLine("- `investigated` must not be empty. `goals` must not be empty either, except with `inconclusive`.");
            s.AppendLine("- Use `inconclusive` only when the epic states no goal you could check. Then leave `goals` and `drafts` empty, and ask for the goals in `questions`.");
            s.AppendLine("- Do not write any other files.");
        });

        return sb.ToString();
    }

    /// <summary>Builds the prompt of the isolated reviewer that checks the result.</summary>
    public static string BuildReviewPrompt()
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Epic Check Review");
        sb.AppendLine();
        sb.AppendLine("You are an independent reviewer of an epic check produced by another agent. You share no context with it:");
        sb.AppendLine("judge the result only by the files and by checking the code yourself.");
        sb.AppendLine();

        PromptBuilder.AppendSection(sb, "## Input", s =>
        {
            s.AppendLine($"- The result: `{AgentWorkspacePaths.TriageResultFilePath}`");
            s.AppendLine($"- The epic: `{AgentWorkspacePaths.IssueContextFilePath}`; its parts: `{AgentWorkspacePaths.EpicPartsIndexFilePath}`");
            s.AppendLine($"- Open issues: `{AgentWorkspacePaths.OpenIssuesDirectory}/`");
            s.AppendLine($"- The code: the workspace root. When `{AgentWorkspacePaths.ProjectContextFilePath}` exists, it lists the project's other repositories, which are cloned under `repos/`.");
        });

        PromptBuilder.AppendSection(sb, "## Check", s =>
        {
            s.AppendLine("1. **The list of goals** — every goal the epic states is in `goals`, and nothing the epic does not state. A missing goal is `[CRITICAL]`.");
            s.AppendLine("2. **Goals called met** — the evidence shows that the goal works from end to end, not only that a part was closed or a class exists. Check the two most important ones in the code yourself. A `met` without such evidence is `[CRITICAL]`.");
            s.AppendLine("3. **Gaps** — each one is really missing on the base branch, in every repository of the project. A gap that exists in the code, or that an open issue covers, is `[CRITICAL]`.");
            s.AppendLine("4. **Between the parts** — the result searched the code for the numbers of the epic and its parts. If `investigated` does not show that, do it yourself and report what you find.");
            s.AppendLine("5. **Drafts** — each belongs to a goal that is `partly` or `missing`, is one agent run and follows the body sections. A draft for a wish the epic does not state is `[CRITICAL]`.");
            s.AppendLine("6. **Sensitive data** — no secrets, e-mail addresses or customer names, no pasted log lines, no quotes from other triages, no titles of issues in other repositories. Any is `[CRITICAL]`.");
        });

        PromptBuilder.AppendSection(sb, "## Output", s =>
        {
            s.AppendLine($"Write your findings to `{AgentWorkspacePaths.TriageReviewFilePath}`, one per line, with these markers:");
            s.AppendLine();
            s.AppendLine("- `[CRITICAL]` — wrong or unsupported; must be fixed");
            s.AppendLine("- `[WARNING]` — incomplete or weak; should be fixed");
            s.AppendLine("- `[SUGGESTION]` — optional");
            s.AppendLine();
            s.AppendLine("Only `[CRITICAL]` and `[WARNING]` trigger a refinement. If the result is sound, write \"No issues found\" and do not echo marker syntax.");
            s.AppendLine($"- {PromptBuilder.FindingLineRule}");
            s.AppendLine("- Do not modify the result file or any other file except the review file.");
        });

        return sb.ToString();
    }

    /// <summary>Builds the prompt sent back to the checking agent when the review found problems.</summary>
    public static string BuildRefinementPrompt()
    {
        var sb = new StringBuilder();

        sb.AppendLine("# Epic Check Refinement");
        sb.AppendLine();
        sb.AppendLine("An independent reviewer checked your epic check and found problems.");
        sb.AppendLine();

        PromptBuilder.AppendSection(sb, "## Instructions", s =>
        {
            s.AppendLine($"1. Read the findings in `{AgentWorkspacePaths.TriageReviewFilePath}`.");
            s.AppendLine("2. Fix every `[CRITICAL]` and `[WARNING]` finding. Check the code again where the reviewer doubts you; add the checks you make to `investigated`.");
            s.AppendLine("3. Change the state of a goal when the evidence says so, and drop a draft whose gap does not exist.");
            s.AppendLine($"4. Rewrite `{AgentWorkspacePaths.TriageResultFilePath}` in full, with the same JSON shape and rules as before.");
        });

        return sb.ToString();
    }
}
