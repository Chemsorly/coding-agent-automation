# Epic Decomposition Pipeline

The pipeline can decompose high-level epics into implementation-ready sub-issues. This bridges the gap between broad goals and the atomic issues the implementation pipeline requires.

## How to Use

1. **Label an epic** — Add the `agent:epic` label to a GitHub issue describing a high-level feature or goal
2. **Phase 1 (Analysis)** — The pipeline picks up the epic, explores the codebase, and posts a decomposition plan as a comment on the epic
3. **Review the plan** — The epic transitions to `agent:state:review`. Review the proposed sub-issues on GitHub
4. **Approve or reject** — To approve, swap the label to `agent:epic-approved`. To request changes, post a comment with feedback and swap back to `agent:epic`
5. **Phase 2 (Creation)** — After approval, the pipeline creates implementation-ready sub-issues with dependencies resolved. Each sub-issue is also linked to the epic (best-effort): as a native sub-issue on GitHub, as a linked issue on GitLab.
6. **Epic review** — When every sub-issue is closed, the pipeline reviews the code against the epic's goals. If every goal is met, the epic ends with `agent:state:done`. Otherwise it ends with `agent:state:review` and the review's comment proposes the missing sub-issues; setting `agent:epic-approved` creates them and the epic is reviewed again when they are closed.

## Workflow

```
Label epic with agent:epic → Phase 1: Clone → Brain sync → Download open issues
  → Agent explores codebase → Adversarial review → Post plan comment
  → Label: agent:state:review (awaiting human approval)

Approve: swap to agent:epic-approved → Phase 2: Clone → Brain sync → Download open issues
  → Agent generates sub-issue JSON → Parse & validate → Create issues sequentially
  → Post summary comment → Label: agent:state:epic

When every sub-issue is closed → Phase 3 (Epic review): Clone → Brain sync → Download open issues
  → Read sub-issues → Agent compares epic goals with the code → Adversarial check
  → Post review comment → Label: agent:state:done (all goals met) or agent:state:review
  → If missing sub-issues are proposed, approve with agent:epic-approved → Phase 2
```

> **Agent:** All three phases (the `DecompositionAnalysis`, the `Decomposition` and the `EpicReview` run) run on the Decomposition route of the template they run with: its repository's Decomposition row, else the global Decomposition row, else the default route (see [Agent Routing](agent-routing.md)). Each phase is routed when it is queued, so a routing change between the phases applies to the next phase.

> **Context for the agent:** All three phases download existing issues for deduplication context, up to `MaxOpenIssuesForContext` in all. Decomposition runs give about a quarter of that budget to issues closed in the last 30 days and the rest to open issues. This helps the agent avoid creating sub-issues that duplicate recently completed work.

## Epic Scope: Repo Epics and Project Epics

Every epic follows the same three-phase workflow. The only difference is its scope, and the scope comes from the tracker the epic lives in:

| | Repo epic | Project epic |
|---|---|---|
| Lives in | The tracker of a template with `DecompositionEnabled` | The project's epic tracker (`EpicIssueProviderId`) |
| May create sub-issues in | That template's tracker only | The tracker of every enabled template in the project |
| Workspace | The template's repository | The executor's repository, plus the other enabled project repositories, cloned read-only into `repos/` |
| Runs with the settings of | Its own template | The executor: the first enabled template with `DecompositionEnabled`, by template name (see [Template Ordering](projects.md#template-ordering)). A manual dispatch from the epic drawer uses the drawer's template |

- The run is bound to the tracker the epic lives in: the plan, the summary, the labels and the dedupe check all use the epic itself.
- A project epic's sub-issue without a matching `targetRepository` goes to the executor's tracker. It is never created in the epic tracker, unless the epic tracker is also the executor's tracker. If the executor is missing from the project's repository list (for example because an earlier template has the same name), such a sub-issue is not created.
- Template names are the routing keys, so they must be unique within a project (see [Template Rules](projects.md#template-rules)). A template saved before that rule, whose name is empty or already used by an earlier template in the project, is left out of the repository list.
- The other repositories get none of their secrets or setup steps. A GitHub App repository gets a read-only token. Any other (GitLab, a personal access token) keeps its own token; the agent removes it from the clone and turns pushing off there (see [PR Review — Project Review](pr-review.md#project-review)).
- The scope is decided again when the agent picks up the job, from the configuration at that time.
- If the epic tracker is also a template's tracker, its epics are project epics, and each epic is queued once, with the executor. An epic tracker belongs to one project. Choosing one that another project already has is refused, also through a second connection to the same tracker; if two projects share one from before that rule, the first by name owns it.
- Project epics wait in the executor's queue next to its repo epics, oldest first, in the same round-robin as all other templates. While the executor is not polled (for example because it is rate-limited), project epics wait.
- The open-issue context for deduplication comes from the tracker the epic lives in. For a project epic that is the epic tracker, not the repository trackers. Phase 2 also gives the agent the titles of the open `agent:generated` issues, for a project epic from the trackers of its enabled templates with `DecompositionEnabled` too. So a rerun sees the open sub-issues an earlier, partly failed run created there, but not those in the tracker of a template without `DecompositionEnabled`.
- A project admin can choose a tracker the project owns as its epic tracker; only a global admin can choose a global one.
- Any project can have an epic tracker, including the Default project. Templates moved into a project (for example into Default, when their project is deleted) widen what its project epics can reach.

See [Projects — Multi-Repo](projects.md#use-case-multi-repo-cross-repo-decomposition) for a cross-repo setup.

## What a Sub-Issue's Run Knows About the Epic

An implementation run on a sub-issue gets a "Scope boundary" in its prompts: the other parts of the epic and whether each one is open, done or dropped, read from the tracker when the run starts. The agent builds only its own part and names anything else that is missing in the pull request. Reviewers do not report another part's work as missing.

The parts come from the links in the tracker: native sub-issues on GitHub; on GitLab, issues that are linked to the epic and carry `agent:generated`. This also works for an epic you split by hand. On GitHub, add the issues as sub-issues. On GitLab, link them and give them the label. An issue that is only mentioned in the epic's text does not count.

## Epic Review

When an epic carries `agent:state:epic` and every linked sub-issue is closed, the next poll starts phase 3, the epic review. It judges the merged code on the base branch against the goals of the epic, in every repository of a project epic; it does not review the pull requests one by one. An epic without linked sub-issues never starts a review; the log says so on each poll. An `agent:state:epic` epic that also carries `agent:state:review`, `agent:state:in-progress`, `agent:state:error` or `agent:state:done` is skipped.

The review has three outcomes:

- **Every goal is met** — the epic ends with `agent:state:done`.
- **Goals are not met and the review proposes missing sub-issues** — the epic ends with `agent:state:review`, and the review's comment proposes the missing sub-issues. Setting `agent:epic-approved` creates them as phase 2; the epic then carries `agent:state:epic` again and is reviewed again when they are closed.
- **Goals are not met and the review proposes no sub-issues** — the epic ends with `agent:state:review`, and the comment names the gaps.

A sub-issue that was closed without being built counts as closed; the review then reports its goal as missing. The platform never closes the epic.

To have the epic reviewed again, comment with what the review got wrong and **replace** the status label with `agent:state:epic`. Next to `agent:state:review` the label is ignored (a review is already waiting for you), and next to `agent:state:done` it is removed again. To skip the review, close the epic or replace `agent:state:epic` with `agent:state:done`.

For an epic you split by hand, link the sub-issues to the epic (see [What a Sub-Issue's Run Knows About the Epic](#what-a-sub-issues-run-knows-about-the-epic)); on GitLab also give each sub-issue the label `agent:generated`. Then set `agent:state:epic` in place of any other status label — also weeks before the sub-issues are done. This is the one state label a person sets.

## Label State Machine

| Current Label | Trigger | Next Label |
|---------------|---------|------------|
| `agent:epic` | Phase 1 dispatched | `agent:state:in-progress` |
| `agent:state:in-progress` | Phase 1 success | `agent:state:review` |
| `agent:state:in-progress` | Phase 1/2 failure | `agent:state:error` |
| `agent:state:in-progress` | User cancels the run | `agent:state:cancelled` |
| `agent:state:in-progress` | Phase 1 ended by a paused credential (no same-image fallback) | `agent:epic` (queued again) |
| `agent:state:in-progress` | Phase 2 ended by a paused credential (no same-image fallback) | `agent:epic-approved` (queued again) |
| `agent:state:review` | User approves | `agent:epic-approved` |
| `agent:state:review` | User requests re-analysis | `agent:epic` |
| `agent:epic-approved` | Phase 2 dispatched | `agent:state:in-progress` |
| `agent:state:in-progress` | Phase 2 success | `agent:state:epic` |
| `agent:state:epic` | Every sub-issue closed, phase 3 dispatched | `agent:state:in-progress` |
| `agent:state:in-progress` | Phase 3 success, every goal met | `agent:state:done` |
| `agent:state:in-progress` | Phase 3 success, goals not met | `agent:state:review` |
| `agent:state:in-progress` | Phase 3 ended by a paused credential (no same-image fallback) | `agent:state:epic` (queued again) |
| `agent:state:review` | User wants another review | `agent:state:epic` |
| `agent:state:error` | User retries Phase 1 | `agent:epic` |
| `agent:state:error` | User retries Phase 2 | `agent:epic-approved` |
| `agent:state:error` | User retries Phase 3 | `agent:state:epic` |

## Approval Process

After Phase 1 posts the decomposition plan:

- **Approve**: Remove `agent:state:review`, add `agent:epic-approved` → Phase 2 runs automatically
- **Request changes**: Post a comment on the epic with feedback, then remove `agent:state:review` and add `agent:epic` → Phase 1 re-runs with your feedback as context. Only comments by [verified authors](github-issue-workflows.md#verified-authors) count as feedback. Other comments are in the context file under "Unverified input".
- **The current plan comment is updated** (not duplicated) on re-runs, identified by the `<!-- agent:decomposition-plan -->` marker, unless it is an epic review's comment, in which case a new plan comment is posted. The marker counts only on a comment by a verified author (see [Verified authors](github-issue-workflows.md#verified-authors))

An epic written by someone outside the repository can be decomposed, since a maintainer's label accepts it. Its text is marked in the agent's context. The sub-issues it creates are written by the pipeline, so they count as verified: review the plan before approving it, and the sub-issues before queueing them.

When the plan (or an epic review's proposed missing sub-issues) is posted, the notification destinations that select `plan.ready` get a message with a link to the epic (see [Notifications](notifications.md)).

## Configuration

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `DecompositionEnabled` | `bool` | `false` | Enable decomposition polling for this template |
| `MaxDecompositionSubIssues` | `int` | `10` | Maximum sub-issues per epic (range: 1–20) |
| `MaxDecompositionSubIssueFiles` | `int` | `12` | Maximum files a single sub-issue may create or modify (range: 1–30). Keeps each sub-issue within single-agent capacity |
| `MaxConcurrentDecompositions` | `int` | `2` | Maximum simultaneous decomposition runs |
| `MaxOpenIssuesForContext` | `int` | `50` | Issues downloaded for deduplication context (decomposition runs give about a quarter to recently closed issues) |

Decomposition has no timeout of its own: each agent call, including the adversarial review, runs with `AgentTimeout`, like every other agent call.

Example template configuration:
```json
{
  "Name": "Full Pipeline with Decomposition",
  "Enabled": true,
  "ImplementationEnabled": true,
  "ReviewEnabled": true,
  "DecompositionEnabled": true
}
```

See [Pipeline Orchestration — Epic Decomposition](pipeline-orchestration.md#epic-decomposition-pipeline) for the full technical reference.
