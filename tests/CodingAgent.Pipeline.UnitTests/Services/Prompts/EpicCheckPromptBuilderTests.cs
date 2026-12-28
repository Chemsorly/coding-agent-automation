using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services.Prompts;

namespace CodingAgent.Pipeline.UnitTests.Services.Prompts;

/// <summary>Tests for <see cref="EpicCheckPromptBuilder"/>.</summary>
public sealed class EpicCheckPromptBuilderTests
{
    private static readonly DecompositionProjectContext Project = new()
    {
        ProjectName = "Shop",
        Repositories = [new RepositoryTarget { TemplateName = "checkout-api", Description = "" }],
    };

    [Fact]
    public void CheckPrompt_AsksForGoals_AndNotForACausalChain()
    {
        var prompt = EpicCheckPromptBuilder.BuildCheckPrompt(Project, ["observability"]);

        prompt.Should().ContainAll(
            "# Epic Check: Does the Code Deliver What the Epic Promised?",
            "An epic was split into parts, and all of them are closed. Check whether the epic as a whole is delivered, goal by goal.",
            "Your result goes to a person who decides whether the epic can be closed, so they must be able to check every claim you make.");
        prompt.Should().ContainAll(
            $"- `{AgentWorkspacePaths.IssueContextFilePath}` — the epic with its comments.",
            $"- `{AgentWorkspacePaths.EpicPartsIndexFilePath}` — an index of the epic's parts, one line each. Their texts are in `{AgentWorkspacePaths.EpicPartsDirectory}/`.",
            $"- `{AgentWorkspacePaths.TriageContextFilePath}` — earlier attempts on this epic with the feedback people gave (checks, perhaps also an ordinary triage), and other recent triages of the project.",
            $"- `{AgentWorkspacePaths.OpenIssuesDirectory}/` — open issues of the project's repositories. A gap that one of them covers needs no draft: name the issue in the goal's explanation.",
            "MCP servers configured for this run: `observability`.");
        prompt.Should().ContainAll(
            "1. **List the goals before you open any code.** Read the epic and write down every goal it states: what a user or operator gets, each requirement, each acceptance criterion. A decision in a later comment by a verified author replaces what the text said. The list of parts is not the list of goals: every part can be finished and a goal still be missing.",
            $"2. **Read the parts** in `{AgentWorkspacePaths.EpicPartsIndexFilePath}` and note what each one promised. Closed does not mean built: look at the reason, and find the change with `git log --all --grep \"#<number>\"` and by keyword.",
            "3. **Check each goal in the code** of the base branch. Start from what a user or caller does and follow it to the end: page, endpoint, service, storage, settings, documentation. Run a test when that settles it. Do not commit or push anything.",
            "4. **Look between the parts.** Gaps are mostly where no part was responsible:",
            "   - Code that still waits for this epic. Search every repository for the number of the epic and of each part, for example `git grep -nE \"#(12|34|56)\"`. Look for \"until #12\", for a disabled option, and for a test that pins the old state.",
            "   - Something that was built but not connected: not registered, not reachable from a page, missing in a filter, an export or a permission.",
            "   - Two repositories that must agree on a contract.",
            "   - Documentation, help texts and upgrade notes that describe the old behaviour.",
            "5. **Judge each goal.** `met` needs evidence that it works from end to end. `partly` means that something a user would notice is missing. Everything else is `missing`.",
            "6. **An open part is not a gap.** When a part is open again, say so in the goal's explanation and do not draft it.",
            "7. **Draft an issue for each gap.** A gap is a goal the epic states and the code does not meet. A wish that the epic does not state is not a gap, however good it is.");
        prompt.Should().ContainAll(
            "- **Every claim needs evidence** with its source: file:line, a command or a query. What an issue or a comment says about the code is a lead, not evidence.",
            "- **Record every check** in `investigated`, including the ones that found nothing wrong.",
            "- **Read-only outside the workspace.** Never write to external systems through MCP tools. Never create branches, commits, pushes or pull requests.",
            "- **No secrets or personal data** in your result: no tokens, passwords, e-mail addresses, customer names or payment data.",
            "- **Your result is posted on a tracker issue that may be public.** Do not paste log lines or query output. Do not quote other triages. Refer to an issue in another repository only by its link, never by its title.",
            $"- Propose at most **{TriageConstants.MaxDrafts}** drafts, the most important gaps first. Each must be completable by one agent in one run.");
        prompt.Should().ContainAll(
            "Write each draft's `body` in Markdown with these sections:",
            "- **## Problem** — the goal of the epic, and what is missing for it",
            "- **## Evidence** — the decisive evidence, with file:line",
            "- **## Before You Start** — how to check that the gap still exists; report `wont_do` if it no longer does",
            "- **## Suggested Approach** — one concrete change",
            "- **## Acceptance Criteria** — checkboxes",
            PromptBuilder.IssueBodyDependencyExampleRule);
        prompt.Should().ContainAll(
            $"Write your result as JSON to `{AgentWorkspacePaths.TriageResultFilePath}`. Use exactly this shape:",
            "\"verdict\": \"gaps_found | goals_met | inconclusive\",",
            "\"summary\": \"What the epic delivers and what is missing, in two or three sentences.\",",
            "\"goals\": [ { \"text\": \"One goal of the epic\", \"state\": \"met | partly | missing\", \"explanation\": \"What meets it, or what is missing\", \"evidenceIds\": [\"E1\"] } ],",
            "\"evidence\": [ { \"id\": \"E1\", \"claim\": \"A fact\", \"source\": \"code · repository name\", \"query\": \"file:line, command or query\", \"link\": \"A URL, if there is one\" } ],",
            "\"investigated\": [ { \"check\": \"What you checked\", \"where\": \"code · repository name\", \"for\": \"The goal it was for\", \"result\": \"What it showed\", \"evidenceIds\": [\"E1\"] } ],",
            "\"notChecked\": [ { \"what\": \"Something you could not check\", \"why\": \"Why not\" } ],",
            "\"questions\": [ { \"question\": \"For verdict inconclusive: what you need from a person\", \"why\": \"What it would decide\" } ],",
            "\"drafts\": [ { \"id\": \"d1\", \"targetRepository\": \"repository name\", \"title\": \"Imperative issue title\", \"body\": \"Markdown with the sections above\", \"size\": \"S · 2 files\" } ]",
            "- `investigated` must not be empty. `goals` must not be empty either, except with `inconclusive`.",
            "- Use `inconclusive` only when the epic states no goal you could check. Then leave `goals` and `drafts` empty, and ask for the goals in `questions`.",
            "- Do not write any other files.");

        prompt.Should().NotContain("causalChain").And.NotContain("causal chain").And.NotContain("hypothes");
    }

    [Fact]
    public void CheckPrompt_NamesTheOtherRepositoriesOnlyWithAProjectContext()
    {
        var inputLine = $"- `{AgentWorkspacePaths.ProjectContextFilePath}` — the project's repositories. The workspace root is one of them; the others are read-only clones under `repos/`. Check all of them.";
        const string DraftRule = "- Set each draft's `targetRepository` to the repository that must change, using its exact name from the project context.";

        EpicCheckPromptBuilder.BuildCheckPrompt(Project).Should().Contain(inputLine).And.Contain(DraftRule);
        EpicCheckPromptBuilder.BuildCheckPrompt(projectContext: null)
            .Should().NotContain(AgentWorkspacePaths.ProjectContextFilePath).And.NotContain(DraftRule);
    }

    [Fact]
    public void ReviewPrompt_DoesNotAskForHypotheses()
    {
        var prompt = EpicCheckPromptBuilder.BuildReviewPrompt();

        prompt.Should().ContainAll(
            "# Epic Check Review",
            "You are an independent reviewer of an epic check produced by another agent. You share no context with it:",
            "judge the result only by the files and by checking the code yourself.");
        prompt.Should().ContainAll(
            $"- The result: `{AgentWorkspacePaths.TriageResultFilePath}`",
            $"- The epic: `{AgentWorkspacePaths.IssueContextFilePath}`; its parts: `{AgentWorkspacePaths.EpicPartsIndexFilePath}`",
            $"- Open issues: `{AgentWorkspacePaths.OpenIssuesDirectory}/`",
            $"- The code: the workspace root. When `{AgentWorkspacePaths.ProjectContextFilePath}` exists, it lists the project's other repositories, which are cloned under `repos/`.");
        prompt.Should().ContainAll(
            "1. **The list of goals** — every goal the epic states is in `goals`, and nothing the epic does not state. A missing goal is `[CRITICAL]`.",
            "2. **Goals called met** — the evidence shows that the goal works from end to end, not only that a part was closed or a class exists. Check the two most important ones in the code yourself. A `met` without such evidence is `[CRITICAL]`.",
            "3. **Gaps** — each one is really missing on the base branch, in every repository of the project. A gap that exists in the code, or that an open issue covers, is `[CRITICAL]`.",
            "4. **Between the parts** — the result searched the code for the numbers of the epic and its parts. If `investigated` does not show that, do it yourself and report what you find.",
            "5. **Drafts** — each belongs to a goal that is `partly` or `missing`, is one agent run and follows the body sections. A draft for a wish the epic does not state is `[CRITICAL]`.",
            "6. **Sensitive data** — no secrets, e-mail addresses or customer names, no pasted log lines, no quotes from other triages, no titles of issues in other repositories. Any is `[CRITICAL]`.");
        prompt.Should().ContainAll(
            $"Write your findings to `{AgentWorkspacePaths.TriageReviewFilePath}`, one per line, with these markers:",
            "- `[CRITICAL]` — wrong or unsupported; must be fixed",
            "- `[WARNING]` — incomplete or weak; should be fixed",
            "- `[SUGGESTION]` — optional",
            "Only `[CRITICAL]` and `[WARNING]` trigger a refinement. If the result is sound, write \"No issues found\" and do not echo marker syntax.",
            $"- {PromptBuilder.FindingLineRule}",
            "- Do not modify the result file or any other file except the review file.");
        prompt.Should().NotContain("hypothes").And.NotContain("Hypothes").And.NotContain("causal");
    }

    [Fact]
    public void RefinementPrompt_AsksToFixTheFindingsAndRewriteTheResult()
    {
        EpicCheckPromptBuilder.BuildRefinementPrompt().Should().ContainAll(
            "# Epic Check Refinement",
            "An independent reviewer checked your epic check and found problems.",
            $"1. Read the findings in `{AgentWorkspacePaths.TriageReviewFilePath}`.",
            "2. Fix every `[CRITICAL]` and `[WARNING]` finding. Check the code again where the reviewer doubts you; add the checks you make to `investigated`.",
            "3. Change the state of a goal when the evidence says so, and drop a draft whose gap does not exist.",
            $"4. Rewrite `{AgentWorkspacePaths.TriageResultFilePath}` in full, with the same JSON shape and rules as before.");
    }
}
