# PR Review Pipeline

The pipeline performs automated code review on pull requests using the same multi-agent infrastructure as the implementation pipeline, but in a read-only mode — agents analyze the diff and post findings without modifying code.

## How to Use

1. Add the `agent:next` label to any open pull request
2. The pipeline picks up the PR on the next poll cycle
3. The agent clones the repo, checks out the PR branch, and runs multi-agent code review
4. Review findings are posted as a PR review comment
5. The label transitions: `agent:next` → `agent:state:in-progress` → `agent:state:done` (or `agent:state:error` on failure)

Draft PRs are included in review dispatch (a warning is shown in the UI). To re-review after changes, remove `agent:state:done` and re-add `agent:next`.

The pipeline records whether the PR's author is on the repository, by the rule in [Verified authors](github-issue-workflows.md#verified-authors).

Before posting, the pipeline dismisses or collapses its earlier reviews, which it finds by the `<!-- agent:pr-review -->` marker. Only reviews and comments by verified authors match (see [Verified authors](github-issue-workflows.md#verified-authors)).

## PR Rework

A PR rework changes an open pull request. An agent makes the changes that its comments ask for and pushes them to its branch as new commits. It works on any pull request of the repository, also one that a person opened. The template needs `ImplementationEnabled`. The changes go through the quality gates and, when the template has a CI connection, through CI. This is not [issue rework](github-issue-workflows.md#flow-6-issue-rework), which starts from an issue.

1. Comment on the pull request and say what to change.
2. Add the `agent:rework` label to the pull request, or start the rework from the pull request drawer in the app.
3. Wait. The pipeline picks up the labelled pull request on the next poll cycle and sets `agent:state:in-progress`. If a run on the pull request ended less than five minutes ago, the rework waits until the five minutes have passed.
4. Read the comment the run posts on the pull request. It lists what the agent did about each request, how the run ended and the quality gate results. The pull request gets `agent:state:done` or `agent:state:error`.

**Which comments count:**

- Comments by people on the repository (see [Verified authors](github-issue-workflows.md#verified-authors)). When two disagree, the later one counts.
- The `[CRITICAL]` and `[WARNING]` findings of the newest agent review, unless a person said otherwise.
- Comments by unverified authors do not count, and neither do resolved threads.

**A PR rework never:**

- rebases the branch or merges the base branch into it
- changes the title, the description or the draft state of the pull request
- changes a pull request from a fork: the pipeline cannot push to it, so the run says so in a comment and ends

**When it cannot finish:**

- **No feedback.** No comment asks for a change: the run says so in a comment and ends with `agent:state:error`.
- **Quality gates still fail after the retries.** Nothing more is pushed, and the run ends with `agent:state:error`. Commits that were pushed for CI stay on the branch.
- **The agent call fails and nothing changed.** The agent reports an error or exits with a non-zero code, and neither the files nor `HEAD` changed: the run says why in a comment and ends with `agent:state:error`, also when the agent wrote a summary. A timeout, a rejected login, a used-up quota or a refused provider configuration ends the run on its own path, without this comment.
- **Merge conflicts.** With a CI connection, CI does not start for a pull request with conflicts. The run pushes its commits, says so and ends. It is not queued again: resolve the conflicts and add `agent:rework` again.

`agent:rework` wins over `agent:next`: a review that `agent:next` queued and that still waits is cancelled for the rework. The request is lost if you add the label while a run works on the pull request, or while a review that you started by hand waits, because that run removes the label. The same happens if the queued review starts before the next poll cycle, or if the queue sweep is off. Add the label again after the run.

To have a review's findings fixed, review with `agent:next`, then add `agent:rework`. To review the result again, remove `agent:state:done` and add `agent:next`.

## Workflow

```
Label PR with agent:next → Pipeline picks up PR → Clone → Checkout PR branch
  → [Brain sync] → Extract linked issues → Code review → Post findings → Done
```

### Draft agent PRs are not reworked

An implementation run reworks only an open, non-draft agent PR. An agent PR's branch is in the repository itself: a PR from a fork is never reworked or closed this way, whatever its branch is called. When the issue is queued again, every open draft agent PR of the issue is closed and the run starts on a fresh branch. To keep the work of a draft PR, mark it ready for review before you add `agent:next`.

### `agent:state:needs-refinement` on Implementation PRs

If you add `agent:next` for review on a PR whose linked issue carries `agent:state:needs-refinement`, the review pipeline runs normally. The `agent:state:needs-refinement` label on the issue does not block PR review dispatch — it only blocks re-dispatching the issue for implementation.

## Comments From Outside the Repository

`.agent/pr-conversation-context.md` labels each comment `[BOT]`, `[HUMAN]`, `[HUMAN/AUTHOR]` or `[UNVERIFIED]`. A comment is `[UNVERIFIED]` when its author is not [verified](github-issue-workflows.md#verified-authors), also when that author opened the pull request. The file shows who wrote such a comment and when, without its text. They do not trigger a rework. To have a reviewer read one, quote it in a comment of your own. An issue the pull request refers to is left out too when its author is outside the repository and no person has accepted it (see [Text From Outside the Repository](github-issue-workflows.md#text-from-outside-the-repository)).

## Inline Review Comments

The pipeline posts code review findings as native inline comments on specific file:line positions in the diff, giving PR authors precise feedback at the exact location of each issue — in addition to the summary body comment.

### Configuration

Inline comments are enabled by default. Configure via the web UI under Settings → Pipeline defaults → Code review ("Enable Inline Review Comments", "Minimum Severity for Inline Posting", "Maximum Inline Comments per Review"), or in pipeline config JSON:

```json
{
  "CodeReview": {
    "MaxIterations": 2,
    "InlineComments": {
      "Enabled": true,
      "SeverityThreshold": "Warning",
      "MaxInlineComments": 15,
      "OrderBySeverity": true,
      "MaxRetries": 1
    }
  }
}
```

Defaults and ranges: [Configuration — Code Review](configuration.md#code-review) (`codeReview.inlineComments.*`). When `Enabled` is false, body-only reviews are posted; `SeverityThreshold` accepts `Suggestion`, `Warning` or `Critical`.

### Behavior

- **When enabled**: Review agents output findings in `[SEVERITY] path/to/file.ext:LINE — message` format. The pipeline parses these, filters by severity threshold, caps at the configured limit, and posts them as inline comments via the Pull Request Reviews API.
- **When disabled**: A single body-level review comment is posted. No parsing or prompt enhancement occurs.
- **Graceful degradation**: If structured output parsing fails or the API rejects inline comments (HTTP 422), the pipeline falls back to body-only submission. Inline comments never fail the pipeline.
- **Notices**: The review body says how many inline comments were posted, that they could not be posted, or that the follow-up for missing line references was skipped.
- **Findings without location**: Findings that don't reference a specific file:line appear only in the body summary.

## Template Configuration

`ReviewEnabled` defaults to `true`. All workflow switches are listed in [Configuration — Pipeline Job Templates](configuration.md#pipeline-job-templates).

Set `ReviewEnabled: false` to disable PR review for a template, or `ImplementationEnabled: false` to create a review-only template. See [Pipeline Orchestration](pipeline-orchestration.md) for the full technical reference.

## Acceptance Criteria Compliance

The pipeline runs an acceptance criteria compliance check in each code review iteration, in implementation runs and in PR review runs. Where the reviewers run in parallel, it runs next to them; otherwise it runs after the code reviewers of that iteration have finished. A dedicated agent evaluates whether the implementation satisfies the acceptance criteria from the original issue. In an implementation run, when the quality gate fixes or the cleanup changed code after the code review, the check runs once more in the review of fixes before the PR, and its report replaces the earlier one.

### How It Works

1. The AC agent reads issue context (`.agent/issue-context.md` or linked issue files) and the code changes
2. It produces a structured JSON report at `.agent/acceptance-criteria.json`
3. Non-compliant criteria are injected as `[CRITICAL]` findings. In implementation runs they go into the fix prompt. PR review runs never fix, so they raise the `[CRITICAL]` count and make the review request changes.
4. The report is rendered in the PR body (implementation runs) or in the review body (PR review runs) as a compliance table

### Configuration

| Setting | Type | Default | Description |
|---------|------|---------|-------------|
| `acceptanceCriteriaEnabled` | bool | `true` | Enable/disable the compliance check |

The AC check runs on every review iteration. In implementation runs, non-compliant criteria are re-injected as `[CRITICAL]` findings into the fix prompt, and the compliance table in the PR body reflects the updated code state after each pass. When the last iteration's fix was for a non-compliant criterion, the check runs once more after that fix, sends no further fix, and its report is the one in the PR body.

### Output Format

The agent writes `.agent/acceptance-criteria.json`:

```json
{
  "criteria": [
    {
      "criterion": "Description of the requirement",
      "status": "compliant|non_compliant|not_applicable",
      "evidence": "What satisfies this criterion",
      "reasoning": "What is missing (for non_compliant)"
    }
  ],
  "summary": "X of Y criteria addressed."
}
```

Status values: `compliant`, `non_compliant`, `not_applicable`.

### PR Body Rendering

The compliance report appears in the PR body (implementation runs) as below, and in the review body (PR review runs) with the same table under the heading `### 📋 Acceptance Criteria Compliance`:

```
## Acceptance Criteria Compliance
| Status | Criterion | Notes |
|--------|-----------|-------|
| ✅ | Criterion text | Evidence |
| ❌ | Criterion text | Reasoning why it's not met |
| ⚠️ | Criterion text | Not applicable reasoning |
```

### Footer: Model and Cost

The review body ends with the same footer as the PR body: `---` and then `*Model: X · Cost: $1.23 · Automated code review via pipeline*` (PR body: `*Model: X · Cost so far: $1.23 · Automated implementation via pipeline*`). The analysis comment, the gate comments, the decomposition plan and summary, the triage result and the issue feedback comment end with the same footer, built by AgentPostFooter; their cost part says "Cost so far", except the issue feedback comment, which is posted after the run finished. The model is the run's routed model, or the fallback route's model once the run has switched to it; a review whose agents used another model (light tier) still shows only that one. When the provider reports a cost (Claude Code, OpenCode), the cost part appears. Subscription-billed runs show `≈ $1.23`, because that figure is the API-price equivalent and not money spent. Kiro reports no cost, so the cost part is left out for it. The PR footer is written when the PR is created or finalized, so agent calls after that (PR description, reflection, CI fixes) are not in the figure; the run page shows the final cost.

## Parallel Review Execution

Review agents execute in parallel when conditions are met, reducing review latency for multi-agent configurations.

### Conditions for Parallel Execution

Both must be true:
1. More than 1 review agent is configured
2. The agent provider supports parallel execution (`SupportsParallelExecution = true`)

The Kiro CLI, OpenCode and Claude Code providers all support parallel execution. When the conditions aren't met, agents run sequentially.

### Isolation Model

All review agents unconditionally run in isolated sessions (`UseResume = false`) with no shared context from the code generation phase. This prevents self-attribution bias — a phenomenon where models evaluate their own output as more correct.

A fix round for [CRITICAL] findings resumes the code generation session, as it may need the implementation's reasoning. A fix round with only [WARNING] findings runs in a fresh session: it fixes quick wins and marks the rest with a `NOTE [WARNING]` comment, which refactoring scans pick up. In the review of fixes before the PR it leaves the rest unmarked.

### Output Isolation

Each agent writes findings to a separate file: `.agent/review-findings-{agent-name}.md`, where the agent name is lower-cased and spaces and slashes become hyphens (for example `.agent/review-findings-securityreviewer.md`). Pre-computed diff artifacts (`.agent/diff-stat.txt`, `.agent/full-diff.txt`) are shared read-only across all agents.

### Failure Isolation

Individual agent failures are contained — if one agent crashes or times out, the remaining agents continue executing. Failed agents are logged and their findings are omitted from the review. When every agent fails, no review is posted and the run ends Failed with `agent:state:error` on the pull request. The same happens when the review cannot be posted after its fallbacks (body only, Comment instead of Request changes). An implementation run whose agents all fail logs a warning and continues to its quality gates.

## Reviewer Configurations

Reviewer Configurations define per-stack review agents. They map a repository's stack labels to groups of specialized reviewers, enabling different code review strategies per technology stack. Stack labels pick no agent: see [Agent Routing](agent-routing.md).

### Configuration Model

| Field | Type | Default | Description |
|-------|------|---------|-------------|
| `Id` | string | auto-generated GUID | Unique identifier |
| `DisplayName` | string | (required) | Human-readable name |
| `MatchLabels` | string[] | `[]` | The stack labels it applies to. Empty = applies to every repository |
| `Agents` | ReviewAgent[] | (required) | Ordered list of review agents |
| `Enabled` | bool | `true` | Whether this config participates in resolution |
| `ExecutionOrder` | int | `0` | Ordering priority (lower = first) |

Each `ReviewAgent` has:
- `Name` — Agent display name (e.g., "Correctness", "SecurityReviewer")
- `Prompt` — The review prompt sent to the agent

### Resolution Logic

1. All enabled configs whose `MatchLabels` intersect with the repository's stack labels are selected (ANY match)
2. Configs with empty `MatchLabels` always match (global fallback)
3. Results sorted by `ExecutionOrder` ascending, then `DisplayName` alphabetically
4. Agents from all matching configs are flattened into a single ordered list

### Default Configuration

When no custom reviewers are configured, the system uses two built-in configurations. **Default Reviewers** applies to every repository:
- **Correctness** — Logical correctness, edge cases, error handling
- **SecurityReviewer** — Security vulnerabilities, injection risks, auth issues
- **TestQualityReviewer** — Test coverage, test quality, assertion completeness

**.NET Reviewers** applies to repositories labelled `dotnet`:
- **DotNetSpecialist** — .NET-specific patterns, performance, API usage

Reset to defaults via Settings → Quality → Reviewers → "Reset collection to defaults" (asks for confirmation). Saved reviewer prompts do not change on upgrade; "Reset collection to defaults" picks up new defaults.

### Project Review

Labels describe a repository's tech stack, so they cannot pick a reviewer that knows the product. A project with the project review on (Settings → Projects → *project* → Project Review, see [Projects — Project Review](projects.md#project-review)) adds its own reviewer to every code review of its repositories:

- **When:** in implementation runs (subject to `CodeReview.MaxIterations`, like the other reviewers) and in PR review runs. It is added after the label-matched reviewers and runs concurrently with them; its findings go through the same inline comments, retries and fix rounds. A project reviewer whose name another reviewer already has gets a number, as each reviewer writes its findings to a file named after it.
- **What it reads:** right before the review, the agent clones the project's other repositories (the enabled templates other than the run's own) into `.agent/project-repos/<folder>/`, where the folder is the template name with every character other than an ASCII letter, digit, `-`, `_` or `.` replaced by `_`. The pipeline appends their list to the project reviewer's instructions, under "Project repositories"; the list gives the exact path of each clone. The other reviewers and the coding agent are not told about them.
- **What it is told:** the default instructions check the change against the rest of the project: contracts between the repositories (endpoints, schemas, events, configuration keys), breaking changes, duplicated rules that now disagree, the project's decisions, its documentation, and the lessons in the brain (`.brain/`). One brain can serve several projects, so the reviewer checks that a lesson concerns this project. It explores the connected MCP servers (for example the ticketing system or the wiki with the architecture decision records) and checks how current each source is before relying on it, as documentation is often outdated. A break this change can avoid is `[CRITICAL]`; a fix that belongs in another repository is `[WARNING]`, naming the repository and file, so fix rounds do not chase it. In a project with a single repository, the reviewer checks the change against the project's decisions, documentation and the brain's lessons only.
- **Read-only clones:** the clones are inside the agent's metadata directory, which is in the workspace's `.gitignore`, so they never show up in the diff or a commit. A GitHub App repository is cloned with a read-only token. A GitLab or personal-access-token repository is cloned with its own token, as tokens of those kinds cannot be narrowed; after the clone, the agent removes the token from the remote URL, `FETCH_HEAD` and the reflogs, and sets a push URL that is no repository, so a push fails. A clone that cannot be made read-only is removed. The token itself still reaches the agent pod, as the token of the run's own repository does, so with the project review on, a run holds the tokens of the project's other GitLab repositories as well: give them project access tokens with a short expiry.
- **Cost:** with the project review on, each code review clones the project's other repositories and runs one more reviewer per round.

