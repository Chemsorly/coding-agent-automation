# Agent Feedback Loops & Consolidation

## Agent Feedback Loops

After every pipeline run, the agent provides structured feedback about what went well and what didn't. This feedback is grounded in external signals (compiler errors, test failures, retry history) rather than pure introspection.

See also: [Pipeline Orchestration](pipeline-orchestration.md) for where feedback collection fits in the pipeline flow (after the ReflectingOnRun and SyncingBrainRepoPostRun steps; it has no step of its own).

### How It Works

- **Success path** — After the PR is marked ready, a separate agent call (`CollectFeedbackAsync`, resuming the run's session) collects the feedback with its own prompt. It runs after the reflection and brain sync, and also when the template has no brain. The agent reports what caused retries, what context was missing, and what could be improved.
- **Failure path** — A dedicated agent call collects feedback after max retries are exhausted, before creating the draft PR. Both paths time out after `FeedbackTimeoutSeconds` (default 60, range 10-600, overridable per project).

### Feedback Schema

Each run produces a `RunFeedback` record with two sections:

- **Harness Feedback** — For the pipeline team: category label, stuck reason, missing context, missing capabilities, prompt issues, suggestions
- **Issue Feedback** — For the issue author: category label, description of what's wrong, affected files, human action needed

### Where Feedback Appears

- **Run page** — Collapsible "Feedback (n)" section at the bottom of the run's page (`/runs/{id}`), showing all fields. The Runs list has a "Feedback only" filter
- **Insights page** — the "Harness feedback" and "Issue feedback" cards rank the feedback categories of the selected project and time window by the number of runs that reported them. Each category opens to its runs, with one line of text each and a link to the run page.
- **GitHub issue** — If issue feedback has a description, a comment is posted with the `<!-- agent:issue-feedback -->` marker. The scan reads this feedback only from comments by verified authors.

### Category Reuse

The feedback prompt of an implementation run lists the category labels of the newest 50 runs of the same project that have feedback, so the agent reuses a label instead of inventing a new one each time. The API reads the labels when an agent claims the work and sends them with the assignment. Labels of other projects are never sent, and a label that is not plain text (letters, digits, spaces and `- _ / & . , '`, up to 50 characters) is left out.

## Consolidation Loops

Two maintenance loops that review accumulated state and produce improvements. Each is triggered from the **Consolidation** page, or automatically (see Automatic Start). A refactoring scan can also be started on the repository's page ("Scan for refactorings"), by an operator of its project, and the review of a brain that a project owns on the project's Pipelines tab ("Review now"), by an admin of the project.

### Brain Consolidation (per brain)

Dispatches an agent to review the brain knowledge repository. Several repositories usually feed one brain, so brain consolidation works on the brain, not on a template:

- **Global and project brains:** a global brain can be selected for the repositories of every project, by that project's admins too. A brain that a project owns can be used by that project only (see [Connections of a Project](projects.md#connections-of-a-project)). A repository uses one brain at a time.
- **Who can read and write a global brain:** every project admin can read it by selecting it, and the runs of their repositories write inbox files to it, which the review may turn into lines for everybody. Give a brain that not every team may read to its project. To let a project's runs only read, turn on the project's Brain Read-Only. Use a separate token for each brain.
- **Trigger:** from the brain's row on the Consolidation page, by a global operator. An admin of the project that owns a brain can start its review from the project's Pipelines tab.
- **What it runs with:** the review of a project's brain belongs to the project: it runs with the project's settings, MCP servers, steering and secrets, and the Consolidation route of the template it starts from, and the project's members see it with its counts. The review of a **global brain belongs to no project**: it runs with the global settings and the global Consolidation route, gets nothing of a project, and only global users see or cancel it. No team's tools can then change the lines every team gets. The template it is started from only decides whether the brain is writable. Both get a token for the brain only, none for a repository.
- **One run per brain at a time:** the page shows one row per brain, with one running state and one last run, and a second trigger for the same brain is rejected as already running.
- **Read-only brains:** brain consolidation writes to the brain, so it does not run from a template whose brain is read-only (the template's `BrainReadOnly`, or the global `BrainReadOnly` with the project's override). The review of a global brain does not run while the global `BrainReadOnly` is on, even when a project overrides it. The page starts the review from a pipeline that may write to the brain; the button is disabled with the reason only when the brain is read-only for every pipeline that uses it. The trigger refuses a review started from a template whose brain is read-only. For GitHub App brain providers, runs get a read-only token (`contents: read`) when the brain is read-only, so a misbehaving agent cannot push to it even if it tries.

It runs the brain review (see [Brain consolidation v2 review prompt](#brain-consolidation-v2-review-prompt)): the agent reads `.agent/brain-review-input.md`, which lists the recent inbox files and the current skill files, promotes causes that recur across runs or repositories into the skill files (`projects/<repository>/SKILL.md`, `technology/<label>/SKILL.md`, `general/SKILL.md`), and writes `.agent/brain-review-summary.json`.

After the agent produces changes, an **adversarial review** pass evaluates the diff summary (`.agent/brain-consolidation-diff.md`). The reviewer checks that an inbox file or a pending entry backs every promoted line and every added issue reference, that the promotion rules are met, that technology and general lines name no repository, URL or file path, and that no line was removed without a reason. If CRITICAL or WARNING findings are found, a refinement pass revises the skill files.

Changes are committed and pushed to the brain's base branch automatically. Git history provides rollback. Runs of the other repositories keep pushing their lessons to the brain while a consolidation works on its clone. When the push is rejected because the brain moved on, the consolidation is merged on top of it: the consolidated files are kept, and the lines the other runs added to them are appended, so nothing they learned is lost. A file the consolidation deleted comes back with only those lines. The next consolidation folds them in. The push is tried up to `BrainPushMaxRetries` times (default 3), like the runs' own brain pushes; no force push is used.

Configuration: `BrainConsolidationReviewEnabled` (default: `true`) controls whether the adversarial review runs.

### Refactoring Scan (per template)

Dispatches agents to analyze the codebase holistically for architectural drift using a multi-phase, multi-agent pipeline. Produces up to `MaxRefactoringProposals` (default: 3) GitHub issues with bounded refactoring proposals. Each issue includes:

- **Problem** — what goes wrong or what it costs (for a bug: the failure scenario)
- **Before You Start** — how to check that the problem still exists (the Scope search or the quoted evidence), and to report `wont_do` when it is already fixed
- Category, estimated effort, risk level and named refactoring technique
- **Suggested Approach** — one concrete change
- Prerequisites (e.g., "add characterization tests before refactoring")
- Affected files
- **Scope** — the search that lists every instance the change must cover, when the problem is a repeated pattern
- **Evidence** — the decisive code or tool output, quoted verbatim, and how it was found
- Acceptance criteria (a bug without criteria defaults to a reproduction test)
- The commit the analysis ran against, which the line numbers refer to
- Labels: `agent:generated`, plus `agent:next` when the scan is started with the "auto-dispatch created issues" option in the Refactoring Scan dialog, so the pipeline picks the issues up without further approval

The finding categories are one list from detection to issue (`RefactoringCategories`): `duplication`, `structural-drift`, `complexity`, `over-engineering`, `todo`, `dead-code`, `bug`, `stale-documentation`, `naming-inconsistency`, `primitive-obsession`, `test-gap`.

**Execution flow (phased):**

1. Clone code repo (+ brain repo for architectural context if configured)
2. Query the open issues (up to 100, any label or age) for deduplication context. The scan's own issues are recognized by the footer sentence every one of them carries, not by a label.
3. Run git hotspot analysis (frequently-changed files within `HotspotAnalysisLookback` window, default 90 days). Pipeline scratch space (`.agent/`, `.brain/`), Markdown files, lock files and deleted files are left out. Commits that implement the scan's own issues (open, from step 2, and closed within the window) are left out too, so a scan does not rank the files it just refactored.
4. Query closed refactoring issues (within `RefactoringOutcomeLookback`, default 90 days) for outcome feedback — categorizes past proposals as implemented (`agent:state:done`) or rejected (`agent:state:wont-do`/`agent:state:cancelled`). The query uses `agent:generated`; the footer keeps decomposition sub-issues, which carry the same label, out. `agent:state:done` only means an agent completed the issue, so implemented items are not re-proposed rather than encouraged. For each of these issues, the latest issue-quality feedback comment (`<!-- agent:issue-feedback -->`) that the implementing agent posted is added as "Implementer Feedback", e.g. "partial scope: the outer catch was missed". Both contexts are also written to `.agent/refactoring-issue-context.md` for the review step.
5. **Phase 0: Context Extraction** — Agent extracts project conventions, layer rules, intentional patterns, and known debt into `.agent/refactoring-conventions.json`. This grounds subsequent phases and prevents flagging idiomatic patterns as smells. Inline TODO comments are not known debt: Agent B checks each of them. Phase 0 also prepares the tool evidence: it checks its available MCP tools for additional data sources, runs the project's own build, lint and analysis commands once (saving the output in `.agent/refactoring-tool-output/`), runs the tests once with code coverage when the project has tests (stopped after 20 minutes), and lists all of them under `availableTools`. Consolidation runs get the MCP servers of their agent profile and project, like pipeline runs; no particular tool or service is required.
6. **Phase 1: Parallel Focused Detection** — Four sub-agents run concurrently. They use the tool output and MCP tools Phase 0 found, and do not run builds themselves, since they share the workspace. Each writes its `findings` and the areas it did not check (`notChecked`). A focused scan runs only the agent of its focus.
   - **Agent A (Structural Debt)** — Duplicated logic, structural drift, complexity, over-engineering
   - **Agent B (Correctness & Hygiene)** — TODOs/FIXMEs, dead code, obvious bugs, stale documentation
   - **Agent C (Design Consistency)** — Naming inconsistencies, primitive obsession
   - **Agent D (Test Gaps)** — Production code no test checks, proven by the coverage report or by a search that finds no test referencing it
7. **Phase 2a: Scoring** — One scoring agent per Phase 1 agent of the focus that succeeded runs in parallel and condenses that agent's findings into compact candidates in `.agent/refactoring-phase2a-<area>.json` (output prefixed `[2a-A] `, `[2a-B] `, `[2a-C] `; the test-gaps scorer has no prefix). If every scoring agent fails, the run fails. Runs at effort `high` (see [Agent Routing](agent-routing.md)).
8. **Phase 2b: Aggregation** — Synthesizes the candidates: deduplicates, filters against project conventions, applies a per-category evidence gate (a hotspot rank is never evidence), ranks bugs first and the rest by hotspot frequency × evidence strength × scope feasibility, keeps at most one proposal per primary file, and produces final ranked proposals (capped at `MaxRefactoringProposals`) in `.agent/refactoring-proposals.json`, or `[]` when every finding was dropped. The analysis log goes to `.agent/refactoring-analysis.md`. Runs at effort `high` (see [Agent Routing](agent-routing.md)).
9. **Adversarial review** (if `RefactoringReviewEnabled`) — Evaluates proposals for non-existent file paths, unsupported or unquoted evidence, incomplete scope (instances of the pattern the proposal misses), bugs without a reproduction, overlap with existing issues, scope exceeding single-agent capacity (>30 files), and bundled concerns. If CRITICAL/WARNING found, refinement re-generates proposals.
10. **Validation** — Deterministic checks drop a proposal that names a file in `.agent/`, `.brain/` or `.git/`, names no file that exists, names more than 30 files, has an unknown category or an empty title, or has the title of an open issue, a recently closed one, or an earlier proposal of the batch. Dropped proposals are logged and counted in the run summary.
11. Create GitHub issues (capped at `MaxRefactoringProposals`)

**Partial failure handling:** If some Phase 1 agents fail but at least one succeeds, the pipeline continues with partial results. If ALL Phase 1 agents fail, the run fails. The same applies to the Phase 2a scoring agents: the run continues while at least one succeeds and fails when all fail. If Phase 2b exits successfully without writing a proposals file, the aggregation runs once more with the same prompt; if that also writes no file, the run fails with "The aggregation step wrote no refactoring-proposals.json"; an empty array ends it as succeeded with "No refactoring opportunities identified".

Configuration: `RefactoringReviewEnabled` (default: `true`) controls the adversarial review step. `MaxRefactoringProposals` (default: 3, per-project overridable) caps both the prompt instruction and issue creation count. `HotspotAnalysisLookback` (default: 90 days) controls the git history window for hotspot analysis. `RefactoringOutcomeLookback` (default: 90 days) controls the window for querying past proposal outcomes.

### Consolidation Dispatch

Consolidation jobs are triggered via `ConsolidationService.TriggerAsync`, which creates a pending `WorkItem` through the standard `IWorkDistributor` path. The Scheduler's `WorkItemDispatchLoop` dispatches consolidation `WorkItem` rows in the Consolidation tier of the `dispatchOrder` setting, which is the last tier by default (see [Pipeline Orchestration — Dispatch Priority](pipeline-orchestration.md#dispatch-priority)). Like every work item, a consolidation Job is named `caa-{8 hex chars}`.

- **Agent:** A refactoring scan and the review of a project's own brain run on the Consolidation route of the template that triggered the run (its repository's Consolidation row, else the global Consolidation row, else the default route); the automatic review uses the first template of the brain group. The review of a global brain uses the global rows only. When no route resolves or the route cannot run now (its credential is paused and the row has no available fallback, for example), the run is still queued and waits; the trigger's message says why (spec 056). See [Agent Routing](agent-routing.md).
- **Deduplication:** Each consolidation work item has a fixed key `{type}:{scope}`. The scope is what the run works on: the brain (by brain provider ID) for brain consolidation, the template (and so its repository) for a refactoring scan. A partial unique index on `(IssueIdentifier, IssueProviderConfigId)` for non-terminal WorkItem statuses ensures that a second trigger for the same key is rejected as already running.
- **Timeout:** The job's timeout is the `AgentTimeout` its agent runs with: the current global value with the template's project override. The review of a global brain uses the global value.
- **Dispatch retries:** There are no dispatch retries for consolidation jobs. If the Scheduler's dispatch loop fails to dispatch a consolidation `WorkItem`, the item remains in `Pending` status and will be picked up on the next poll cycle.

### Automatic Start

The Scheduler checks every 15 minutes whether any consolidation type has crossed its threshold. Two counters drive automatic triggers:

| Type | Counter (since last successful run of the same scope) | Scope | Setting (0 = off) |
|---|---|---|---|
| Brain consolidation | Runs that pushed an inbox file to the brain (`BrainUpdatesPushed` and `BrainInboxFile` are set, and `BrainProviderConfigId` = the brain). A run whose push failed does not count | Per brain | `AutoBrainConsolidationAfterRuns` |
| Refactoring scan | Closed issues of the template's tracker that the scan did not create | Per template | `AutoRefactoringScanAfterClosedIssues` |

**Anti-churn rules for the refactoring scan:**

1. **Only work the scan did not create counts toward its trigger.** The counter excludes issues the scan itself filed (identified by the footer they carry), so the scan's own issues never trigger another scan.
2. **Automatic runs never add `agent:next`.** `TriggerAutomaticAsync` always passes `autoDispatch: false`; a human decides what gets implemented.
3. **Backpressure:** No automatic scan runs while the template still has at least `MaxRefactoringProposals` open scan issues. Only issues by a verified author count as scan issues, here and in rule 1.

**Pause-after-failure:** When a consolidation run ends in failure, that scope's automatic start is paused until a later run of the same scope succeeds. This prevents retry storms without a cooldown setting. A run whose route is refused when an agent claims it (for example, its profile was deleted after the run was dispatched) fails, so it pauses the scope too, until a successful run. A run that ends because its credential's quota is used up or its login was rejected does not count: it is queued again and waits for the credential or runs on the row's fallback (spec 056, spec 061). An automatic start is never refused for routing: without a route the run is queued and waits, and the deduplication key keeps a second one from being queued.

Automatic runs record `InitiatedBy = "consolidation:auto"`, visible in the Initiated by column of the Runs page and filterable there.

### Consolidation Page

The page is reached through the "Consolidation" item in the sidebar navigation. The page follows the project switcher: with a project selected it shows that project's pipelines and runs, and a shared brain shows up for every project that uses it. It displays:

- A Brains table (one row per brain: who uses it, last review, automatic start, button)
- A Refactoring scans table (one row per pipeline with its project)
- Automatic-start counters per row, with the reason when an automatic start is paused or waiting (see Automatic Start)
- Run history table across all consolidation types

A refactoring scan opens a dialog that shows the run parameters (max issues, hotspot lookback, adversarial review), the auto-dispatch option and the focus before it starts. The "Scan for refactorings" button of a repository page opens the same dialog and, after the start, shows the API's answer. Reading the run parameters needs a global role: without one the dialog says that they could not be loaded, and the scan can still be started. A focused scan (Structure, Correctness, Design or Tests) runs only that detection agent and proposes only its categories; Phase 0 runs the test coverage only for the All and Tests focus.

### Progress on the run page

Consolidation runs report their steps and stream their agent output the same way implementation runs do: each step the run enters is sent to the orchestrator (`HubMethodNames.ReportStepTransition`) and agent output lines are batched through `OutputBatcher`. The run page's step ladder therefore follows the run in real time.

**Brain consolidation steps** (in order):

1. `CloningRepository` — brain repo cloned into the run workspace
2. `ConsolidatingKnowledge` — the agent runs the brain review prompt: it reads `.agent/brain-review-input.md`, edits the skill files and writes `.agent/brain-review-summary.json`
3. `ReviewingBrainChanges` — if the adversarial review is enabled, the diff summary is generated and reviewed; then the changes are validated
4. `PushingBrainChanges` — changes committed and pushed to the brain repo

**Refactoring scan steps** (in order):

1. `CloningRepository` — code repo (and optionally brain repo) cloned
2. `AnalyzingHotspots` — git log analysed for frequently-changed files
3. `ReadingIssueContext` — past-outcome issues queried (the open issues were read before the hotspot analysis)
4. `ExtractingConventions` — Phase 0 agent extracts project conventions and coverage data
5. `DetectingFindings` — Phase 1 agents run in parallel (1–4 agents depending on focus)
6. `AggregatingProposals` — Phase 2a scoring agents and the Phase 2b aggregation agent rank and prioritise findings
7. `ReviewingProposals` — adversarial review validates proposals (if enabled and proposals non-empty)
8. `CreatingRefactoringIssues` — validated proposals are created as GitHub issues

The four Phase 1 detection agents produce prefixed output: `[A] ` (Structural Debt), `[B] ` (Correctness & Hygiene), `[C] ` (Design Consistency). The test-gaps agent (Agent D, focus `All` or `Tests`) produces output without a letter prefix. When a run has no proposals after Phase 2b, steps 7 and 8 are skipped.

### Retention

Consolidation runs and their work items are pruned by the same retention sweep as every other run (see [Configuration — Database Maintenance](configuration.md#database-maintenance)). The last successful run of a scope is read from the run records, so what is pruned no longer counts.

## Brain Knowledge Base v2 (spec 054)

The brain is a central git repository of curated lessons shared across pipeline runs.

### How it works

Every successful implementation run proposes up to 5 candidate lessons by writing `.agent/brain-candidates.md` (spec 054, req 3.3). The pipeline then composes an **inbox file** (`inbox/YYYY-MM-DD_<runId>.md`) from the candidates and the recorded evidence (gate failures, CI logs, review findings, comments by verified people) and writes that one file to the brain repository through the provider's API, not local git. The run's `.brain/` clone is read context only: nothing in it reaches the brain repository, and the run's own inbox file does not appear in it.

Runs that end with a draft PR (the quality gates or the post-PR CI still fail after the retries) write evidence-only inbox files (no candidates).

After enough runs have contributed inbox files, a brain review (brain consolidation run of type `BrainConsolidation`) reads them and promotes causes that recur across multiple runs or repositories into short, curated **skill files** (`projects/<name>/SKILL.md`, `technology/<label>/SKILL.md`, `general/SKILL.md`).

### Skills injection

Before each run starts, `SyncBrainPreRunStep` clones the brain and reads the repository's skill file, one technology skill file per stack label and the general skill file, up to 16 KB in all. The assembled text is written to the agent's steering directory (`pipeline-brain.md`) via `WriteBrainSkillsStep`, so the agent sees it as part of its always-on instructions without any extra prompt construction.

### Brain consolidation v2 review prompt

The review agent reads `.agent/brain-review-input.md` (which lists the newest inbox files, up to 100, the skill lines those runs were given, and the current skill files with their line counts), edits skill files directly, and writes `.agent/brain-review-summary.json` with the changes it made. The pipeline validates the changes with `BrainReviewValidator` before committing and pushing. The changes are the working tree compared with the commit the run cloned (after its own archive commit), recorded before the agent starts; HEAD, the branch and the index of the clone do not count, because the agent can change them. Before committing, the worker points the base branch back at that commit and rebuilds the index from it, so a commit, branch move or staged file of the agent is dropped, and the pushed review commit holds exactly the validated changes on top of the cloned commit. Validation always reads the workspace directory: a working tree the agent configured elsewhere (`core.worktree`) is removed before the commit, and when it cannot be removed the commit fails. A changed file that is not a regular file (a symbolic link, say) refuses the review with `validation_error`. Both the review prompt and the refinement prompt state the skill line format (`BrainLineFormat.SkillFileFormatRules`); a refusal for a malformed or shared-content line logs the file and the line. The review prompt also states the two rules for `review/pending.md`: its first line is the marker `<!-- brain:v2 pending -->`, and at most 200 non-blank lines follow (`BrainLayout.PendingMarker`, `BrainLayout.PendingMaxLines`). When the refusal is a format problem in one skill file or in `review/pending.md`, or a skill file lost more than half of its lines (`shrank`; a reworded line counts as removed), the agent gets one repair round with a prompt that names the refused file and, when known, the line, and the changes are validated again. Only the repair round for `pending_invalid` may edit `review/pending.md`; when the file is over the limit, the agent removes the oldest entries. An accepted review deletes the inbox files it was given in the same commit; files that other runs pushed meanwhile stay. A review that is still refused pushes nothing and fails the run; the inbox stays for a later run. The run's summary names the refused file, except for a refusal about the text of a line or a failed validation; there only the agent's log has the detail. When the validation itself fails (for example git cannot list the changes), the review is refused with `validation_error` the same way.

### Observability

Brain v2 metrics (`pipeline.run.brain_updates`, `pipeline.run.brain_skills`, `pipeline.brain.review.*`) are listed in [Observability — Metrics](observability.md#metrics), and the brain span tags on `SyncBrainPreRun`, `Reflection` and `BrainSyncPostRun` in [Observability — Pipeline Spans](observability.md#pipeline-spans).
