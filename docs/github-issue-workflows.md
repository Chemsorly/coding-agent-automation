# User Interaction via GitHub Issues

The pipeline is driven mainly through issue labels: users manage issues on GitHub or GitLab, and the pipeline reacts to label changes. Issues, pull requests and epics can also be dispatched from the web UI, without a label.

See also: [Pipeline Orchestration](pipeline-orchestration.md) for the internal state machine, and [Configuration](configuration.md) for closed-loop settings.

## Labels

You add some `agent:*` labels to start or approve work. The pipeline sets the others:

- **`agent:state:*`** shows where the work stands. Only the pipeline sets these labels, except `agent:state:epic`, which a person may also set on an epic split by hand or to have an epic reviewed again. You remove one when you want to start again.
- **`agent:generated`** marks an issue the pipeline created. It stays on the issue next to the other labels.

**Labels you add:**

| Label | Color | Meaning |
|-------|-------|---------|
| `agent:next` | 🟢 Green | Issue or pull request is queued: an agent implements the issue, or reviews the pull request |
| `agent:rework` | 🟢 Green | Pull request is queued: an agent makes the changes that its comments ask for (see [PR Rework](pr-review.md#pr-rework)) |
| `agent:epic` | 🟣 Purple | Epic queued for decomposition analysis |
| `agent:epic-approved` | 🟢 Green | Plan approved, queued for sub-issue creation |
| `agent:triage` | 🔵 Teal | Problem report queued for a triage run |

**Labels the pipeline sets:**

| Label | Color | Meaning | Terminal? |
|-------|-------|---------|-----------|
| `agent:state:in-progress` | 🔵 Blue | Pipeline is actively working on this issue | No |
| `agent:state:epic` | 🟣 Purple | The epic's sub-issues are being built. When all are closed, the epic is reviewed. The only state label you may set yourself: on an epic you split by hand, or to have an epic reviewed again. Replace the other status label with it | No |
| `agent:state:review` | 🟡 Yellow | The result waits for you: a decomposition plan to approve, or a root cause analysis with issue drafts to review in the app. The latest comment says which, and which label to set next | Yes |
| `agent:state:done` | 🔵 Blue | Pipeline completed, PR awaiting review | Yes |
| `agent:state:error` | 🔴 Red | Pipeline failed (build errors, timeout, etc.) | Yes |
| `agent:state:needs-refinement` | 🟡 Yellow | Confidence gate rejected — issue needs more detail | Yes |
| `agent:state:wont-do` | ⚪ Gray | Agent determined no code changes are needed, or the triage was dismissed | Yes |
| `agent:state:cancelled` | 🟣 Light blue | Pipeline run was cancelled by user | Yes |
| `agent:generated` | 🔵 Light blue | Issue was created by the pipeline (a decomposition sub-issue, a refactoring issue or an issue created from a triage draft) | No |

### Which labels a repository gets

A repository gets only the labels of the features that are switched on in its pipelines. The epic labels come with `DecompositionEnabled`, the triage labels with `TriageEnabled`.

- **The polling loop creates missing labels** in the issue trackers and code repositories it polls: when it starts, and when you switch a feature on. When that fails, for example because the token may not create labels, it logs a warning and tries again after an hour.
- **Without the loop,** the "Add pipeline" form creates them in the issue tracker, unless you turn that off. The **Create labels** button on the tracker does it at any time: in Settings → Connections, or on the project's Pipelines tab for a tracker the project owns. When you save an issue tracker under Settings → Connections and its labels are missing, the page offers to create them. A tracker that no pipeline uses yet gets the labels for implementing issues.
- **Each label has a description** that says who sets it. An existing label without a description gets ours, with our color. A label you described yourself stays as it is.
- Switching a feature off removes no label.

Only one status label (every `agent:*` label except `agent:generated`) should be present on an issue at a time, except during the brief swap window; `agent:generated` stays next to it. The pipeline swaps labels by first adding the new label, then removing the other status labels. This add-first ordering ensures the issue is never left without a status label if the operation is interrupted mid-swap. During the brief swap window, two status labels may coexist on the issue.

**Terminal labels** (`agent:state:done`, `agent:state:error`, `agent:state:needs-refinement`, `agent:state:wont-do`, `agent:state:cancelled`, `agent:state:review`) mark states that require human action to re-queue. Remove the terminal label and add `agent:next` to retry; for `agent:state:review` on an epic, add `agent:epic-approved` to approve the plan or `agent:epic` to request a new one; on a triaged issue, re-run or dismiss from the Triage page, or replace the label with `agent:triage` for another attempt. `agent:state:needs-refinement` specifically indicates the issue body needs more detail — review the analysis confidence output before re-queuing.

## Flow 1: Happy Path

1. **User** adds `agent:next` label to a GitHub issue
2. **Pipeline** picks it up (manually via the web UI, or automatically in closed-loop mode)
3. **Pipeline** swaps label to `agent:state:in-progress`
4. **Pipeline** analyzes the issue, generates code, runs quality gates, creates a PR
5. **Pipeline** adds `agent:state:done` label on success
6. **User** reviews and merges the PR

## Flow 2: Confidence Gate Rejection (Needs Refinement)

1. **User** adds `agent:next` label
2. **Pipeline** runs the analysis agent, which determines the issue is too vague or has blockers
3. **Pipeline** posts two comments to the issue:
   - `## 🤖 Agent Analysis` — a short summary on top (verdict, reason, plan, blocking issues, concerns) and the agent's full analysis in a collapsed block
   - `## ⚠️ Analysis Gate: Needs Refinement` — the reason and the blocking issues to fix
4. **Pipeline** swaps label to `agent:state:needs-refinement`
5. **User** reads the feedback, edits the issue description to address blocking issues
6. **User** removes `agent:state:needs-refinement` and re-adds `agent:next`
7. **Pipeline** detects the re-queue (gate rejection comment is newer than analysis comment), forces a fresh analysis (a refreshed analysis edits the same comment; the comment records when it was last written, and later runs compare against that time)

## Flow 3: Confidence Gate — Won't Do

1. **User** adds `agent:next` label
2. **Pipeline** analyzes the issue and determines no code changes are needed (bug already fixed, feature already exists, working as designed)
3. **Pipeline** posts analysis + `## 🚫 Analysis Gate: Won't Do` comment with reasoning
4. **Pipeline** swaps label to `agent:state:wont-do`, marks run as Completed
5. **User** can disagree: remove `agent:state:wont-do`, re-add `agent:next` to force re-analysis

## Flow 4: Quality Gate Failure with Draft PR

1. **Pipeline** generates code but quality gates fail (build errors, test failures, etc.)
2. **Pipeline** retries up to `maxRetries` times, giving the agent error feedback each time
3. If retries are exhausted, **pipeline** creates a **draft PR** with the failing code
4. **Pipeline** swaps label to `agent:state:error`
5. **User** can review the draft PR, fix issues manually, or close it

### Quality-gate configuration changes stay a draft

Before the pipeline marks a PR ready, it asks the provider which files the PR changes. If one of them configures a quality gate (analyzers, coverage, lint or CI: `sonar-project.properties`, `.editorconfig`, `.github/workflows/` and similar), the PR stays a draft with a section that lists them, so that a person reviews the change. If the list cannot be read completely (an API failure, 3000 or more changed files on GitHub, or more than GitLab reports), the PR also stays a draft, with a section that says so. Mark it ready once you have checked it.

The check runs before the PR description is generated, and again after a post-PR CI retry passes. A ready rework PR converts to draft only when the check finds something. It reads the provider, not the workspace, so it works on any base branch. It covers quality-gate configuration only: other files, such as `CLAUDE.md`, `.mcp.json`, build files and tests, are not part of it.

The PR of a run that read text by people outside the repository (its issue, a comment on it or a linked issue) stays a draft the same way, with a section that says so, whatever files it changes. Read the whole change, then mark it ready.

Mark the PR ready before you queue the issue again for changes: a run closes every open draft agent PR of its issue and starts on a fresh branch (see below).

### When GitHub does not mark the PR ready

If GitHub does not accept the change to ready for review, the pipeline tries once more after 5 seconds. If the PR is still a draft, the run output says so and the PR stays a draft with the issue on agent:state:done; mark it ready by hand.

## Flow 5: Pipeline Error

1. **Pipeline** encounters an unrecoverable error (clone failure, timeout, provider error)
2. **Pipeline** swaps label to `agent:state:error`, records the failure reason
3. **User** can investigate via the web UI output log, fix the underlying issue, then remove `agent:state:error` and re-add `agent:next`

## Flow 6: Issue Rework

This flow is for the agent's own pull requests, through their issue. It does not find a pull request on any other branch. To have comments on any pull request applied, use [PR Rework](pr-review.md#pr-rework).

1. **User** adds `agent:next` label to an issue that already has an open agent-created PR
2. **Pipeline** detects the existing PR by matching the branch name pattern (`feature/auto-{issueNumber}-*`)
3. **Pipeline** swaps label to `agent:state:in-progress`, enters rework mode
4. **Pipeline** checks out the existing PR branch and rebases it onto main. Main is authoritative: where the branch and main changed the same file, main's version is kept and the branch's change to it is dropped. A branch rename of a file main changed or deleted is dropped too, because the rebase does no rename detection and would otherwise leave the branch's stale copy next to main's version. For each such file, `.agent/rework-context.md` records the dropped change, main's change and main's commits
5. **Pipeline** builds a rework prompt from the dropped files (if any) and/or PR review feedback. It tells the agent to re-apply only what the issue still needs, and not changes outside the issue's scope or changes main has since made in another way. Only comments by [verified authors](#verified-authors) count as review feedback.
6. **Pipeline** re-runs code generation and quality gates using the rework prompt
7. **Pipeline** pushes to the existing branch (updates the PR automatically) and refreshes the PR body with current quality gate results
8. **Pipeline** adds `agent:state:done` label on success

If the user wants a fresh run instead of rework, they close the existing PR first, then add `agent:next`. The pipeline only enters rework mode when an open, non-draft agent PR exists for the issue. An open draft agent PR (left by a run whose quality gates failed, Flow 4) is closed, and the run starts on a fresh branch.

## Flow 7: Epic Decomposition

1. **User** adds `agent:epic` label to a high-level GitHub issue describing a feature or goal
2. **Pipeline** picks it up (in closed-loop mode when `DecompositionEnabled` is true on the template)
3. **Pipeline** swaps label to `agent:state:in-progress`
4. **Pipeline** explores the codebase, downloads open issues for deduplication, generates a decomposition plan, validates it via adversarial review
5. **Pipeline** posts the plan as a comment on the epic, swaps label to `agent:state:review`
6. **User** reviews the proposed sub-issues on GitHub
7. **User** approves by swapping label to `agent:epic-approved`, OR requests changes by posting a comment and swapping back to `agent:epic`
8. **Pipeline** picks up the approved epic, generates full sub-issue descriptions, creates GitHub issues sequentially with dependency resolution
9. **Pipeline** posts a summary comment listing created sub-issues, swaps label to `agent:state:epic`
10. **Pipeline** waits until every linked sub-issue is closed, then reviews the merged code against the epic's goals
11. **Pipeline** posts the review comment and swaps label to `agent:state:done` when every goal is met, otherwise to `agent:state:review` with proposed missing sub-issues
12. **User** can approve the proposed missing sub-issues with `agent:epic-approved` (they are created and the epic returns to `agent:state:epic`), or request another review by commenting and replacing the status label with `agent:state:epic`

If any phase fails, the label is swapped to `agent:state:error`. The user can retry by removing `agent:state:error` and adding `agent:epic` (re-runs Phase 1), `agent:epic-approved` (re-runs Phase 2 only) or `agent:state:epic` (re-runs Phase 3).

### Cross-Repository Epic Decomposition

When a **project** has an `EpicIssueProviderId` configured, epics in that tracker are **project epics**: their decomposition may route sub-issues to the tracker of any enabled template in the project. Epics in a template's own tracker are **repo epics**, and their sub-issues stay in that tracker. Each decomposed sub-issue of a project epic can include a `targetRepository` field naming the template whose issue provider should receive it.

- If `targetRepository` resolves to a known template in the project → the issue is created in that template's issue provider
- If `targetRepository` is unresolvable or empty → the issue goes to the executor template's issue provider (the epic tracker only when the executor uses it as its own tracker)
- Issues are created as regular issues. Each one is then linked to the epic: as a native sub-issue on GitHub (also across repositories of the same owner), as a linked issue on GitLab (also across projects the token can reach). A failed link is logged and the issue is kept.

See [Epic Decomposition — Epic Scope](epic-decomposition.md#epic-scope-repo-epics-and-project-epics) and [Projects — Multi-Repo](projects.md#use-case-multi-repo-cross-repo-decomposition) for configuration details.

## Flow 8: Triage

1. **User** adds `agent:triage` to an issue describing a problem (what happened, what was expected)
2. **Pipeline** picks it up in closed-loop mode when a template polling that tracker has `TriageEnabled`, or when the tracker is the project's epic tracker and a template of the project has `TriageEnabled`
3. **Pipeline** swaps the label to `agent:state:in-progress`
4. **Pipeline** investigates with every repository of the project, its MCP servers, the open and recently closed issues and earlier triages, reviews the analysis adversarially, and posts (or updates) one RCA comment on the issue
5. **Pipeline** swaps the label to `agent:state:review`, whatever the verdict
6. **User** reviews the RCA and the issue drafts on the app's Triage page, edits drafts, and creates the ones they want — or dismisses the triage, or asks for another attempt
7. **App** creates the issues, posts a summary comment and swaps the label to `agent:state:done` (dismissed: a short comment and `agent:state:wont-do`)

To ask for another attempt from the tracker, post a comment and replace `agent:state:review` with `agent:triage`; the next attempt reads the newest 50 comments by verified authors and the newest 50 by other authors. A failed dispatch returns the issue to `agent:triage`. Operators can also start a triage without an issue on the Triage page. See [Triage](triage.md).

## Verified authors

A comment's author is **verified** when the author is on the repository. On GitHub that means `author_association` OWNER, MEMBER or COLLABORATOR, or a bot account, or a repository permission of admin, maintain or write. On GitLab it means the token's own user, or a project member, inherited included, with Developer or higher. The second check on GitHub, and the member check on GitLab, take one API call per author.

If that lookup fails, reading the comments fails. A provider outage does not make a maintainer's comment count as outside text. A token that cannot push gets no answer from that call; then the association alone decides.

Pipeline markers, such as the analysis header, the gate markers, the decomposition plan and triage markers, the issue feedback marker and the PR review marker, count only on text by a verified author. Comments from an API that predates this check count as before.

An issue's author is verified by the same rule. An operator's own triage counts as verified. The closed issues that a triage gets for context take no call per author: only the association, a bot account or (on GitLab) the token's own user counts there, and every other author is unverified.

## Text From Outside the Repository

On a public repository anyone can write an issue or a comment. A run reads text by an author who is not [verified](#verified-authors) only when a person accepted it, and it is marked:

- **A run reads outside text only as a person accepted it (GitHub).** Accepting means: a person other than the author sets `agent:next`, `agent:epic`, `agent:epic-approved`, `agent:state:epic` or `agent:triage`, or queues the issue in the app. Labels set by bots, the pipeline included, do not count. When the title or description was edited after that, or nobody accepted the issue, the run ends before an agent reads it, with the reason as its error; read the issue again and set the label again. Comments by outside authors that were written or edited later are left out.
- **The run's own issue is the task.** The label that started the run accepts the problem and the requested change, and nothing more. The issue's description stays at `## Description` in `.agent/issue-context.md`, under a notice that the author has no other authority. Acceptance criteria and requirements from that body are labelled "from the same author: for the code change only".
- **Comments go under `## Unverified input`**, as information rather than instructions. Every line of them is quoted with `> `, so that no line can pass for a heading or for another comment. They have their own limit, so they do not push out comments by verified authors.
- **An outside author is not a reason to refuse.** The analysis still judges the request on its merits.
- **Hidden text is removed from unverified text:** HTML comments, Markdown reference definitions, Unicode format characters, the Tags block and variation selectors. This is not a guarantee that a reader sees what an agent sees: link titles, image alt text, fence info strings and closed `<details>` blocks remain. Images inside hidden comments are still downloaded.
- **Issues that a run reads for context** (open, recently closed and linked issues, the parts of an epic, titles in a refactoring scan) come without title and description when an outside author wrote them and no person accepted them as they are. The number, the state and the labels stay. A linked issue is left out completely. Accepted ones go under `## Unverified input`, in full. On GitLab, context by outside authors is always left out.
- **A pull request or linked issue as the subject of a review** keeps the same notice as a run's own issue. Reviewers judge the code diff.
- **Titles** are plain text, so a person sees any comment marker or reference definition in them, and prompts keep it. Only the invisible characters are removed, and line breaks become spaces. Branch names, PR titles and commit messages keep the raw title.
- **Pull request comments by unverified authors** do not start a rework and are not review feedback. `.agent/pr-conversation-context.md` shows who wrote one and when, labelled `[UNVERIFIED]`, without the text, and they are not recorded as brain evidence. To have a reviewer read one, quote it in a comment of your own.
- **Issue comments copied to the PR body** are marked there, with hidden text removed and line breaks turned into spaces, and their mentions do not notify anyone.

Marking reduces the odds that outside text steers a run. It does not prevent it, so read an outside issue before you set the label. Text by verified authors is not changed.

## Issue Dependencies

An `agent:next` issue whose body says `Blocked by`, `Depends on`, `Requires` or `After`, followed by `#N` or a full issue URL on `https://github.com` or `https://gitlab.com`, waits until every referenced issue is closed. Such text inside a fenced code block, inline code or a block quote does not count. The check runs again on every poll cycle, and the label does not change while the issue waits. `#N` means an issue in the same tracker; a recognized URL is checked in the configured tracker it belongs to. An issue in a public repository needs no connection: it is read without credentials, and each answer is kept for 15 minutes. A private repository needs a connection; without one the issue keeps waiting. The connection may belong to any project: a team can wait for another team's issue without access to it. This reveals one thing, whether that issue is closed. An open, a missing and an unreadable issue look the same. When two connections point at the same tracker, the first one answers for the link, so one whose key no longer works keeps the issue waiting until it is repaired or deleted. URLs on other hosts (GitHub Enterprise, self-hosted GitLab) are not recognized and do not block dispatch.

## Closed-Loop Mode

When the pipeline loop is active, it polls for `agent:next` issues automatically:

- Issues are processed FIFO (oldest `CreatedAt` first)
- Issues with `agent:state:error` or `agent:state:needs-refinement` are **skipped** (even if they also have `agent:next`)
- Runs execute in parallel, each in its own Kubernetes Job. Each poll cycle dispatches up to `closedLoopMaxRunsPerCycle` items (0 = no limit). How many run at once is capped by the agent limits, per job template and for all agents, set in the Helm chart and lowered under Settings → Agents → Capacity (see [Configuration — Agent Capacity](configuration.md#agent-capacity)), and by the available credential PVCs; chats count toward the limits too. Decomposition is additionally capped by `MaxConcurrentDecompositions`. Work beyond that capacity waits in the queue (Work page) until a slot frees up
- Configurable poll interval and max runs per cycle. When every enabled template has failed `closedLoopMaxConsecutivePollFailures` polls in a row (default 5), the loop pauses for `closedLoopCircuitBreakerCooldown` (default 5 minutes) or until someone resumes it
- To take queued work back out, remove the label that queued it: `agent:next` from the issue or pull request, `agent:epic`, `agent:epic-approved` or `agent:state:epic` from an epic, `agent:triage` from a triage issue. The label is checked right before the run starts. When it is gone, the work leaves the queue, no agent starts, the run shows as cancelled with the reason in the run history, and the pipeline changes no label. A review whose pull request was closed leaves the queue the same way. Put the label back to queue the work again; the loop takes it once five minutes have passed since it left the queue. Work queued by hand (dispatch drawers, Work backlog, re-dispatch) needs no label: remove it on the Work page
- When `DecompositionEnabled` is true on a template, the loop also polls for `agent:epic` and `agent:epic-approved` issues and dispatches them for decomposition, and polls for `agent:state:epic` epics whose sub-issues are all closed and dispatches them for review
- When a project has an `EpicIssueProviderId` configured, the loop also polls that provider for epics and queues them with the project's first decomposition-enabled template, oldest first, in the same round-robin (see [Epic Decomposition — Epic Scope](epic-decomposition.md#epic-scope-repo-epics-and-project-epics))
- When `TriageEnabled` is true on a template, the loop also polls its tracker for `agent:triage` issues; a project's epic tracker is polled for them too, run by the project's first triage-enabled template. By default, triage is dispatched before all other work types (before Review, Decomposition, and Implementation; the order is the `dispatchOrder` setting, see [Pipeline Orchestration — Dispatch Priority](pipeline-orchestration.md#dispatch-priority)), with no concurrency cap of its own; triage runs count toward the job template and all-agents limits (see [Triage](triage.md))
