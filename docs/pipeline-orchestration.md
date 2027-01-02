# Pipeline Orchestration

The pipeline is a state machine that progresses through a fixed sequence of steps, with decision points that can branch to terminal states. There are five pipeline workflows:

1. **Implementation pipeline** — Processes issues through analysis, code generation, quality gates, and PR creation
2. **PR review pipeline** — Processes pull requests through code review and posts findings (see [PR Review Pipeline](#pr-review-pipeline) below)
3. **Epic decomposition pipeline** — Processes epics through a three-phase workflow: analysis, sub-issue creation and epic review (see [Epic Decomposition Pipeline](#epic-decomposition-pipeline) below)
4. **Triage pipeline** — Investigates a problem report and reports a root cause analysis with issue drafts (see [Triage Pipeline](#triage-pipeline) below)
5. **Consolidation pipeline** — Brain consolidation runs and refactoring scans. Started by hand (Consolidation page, or a repository's page for a scan) or automatically when a threshold is reached, not by the label-based loop. See [Feedback & Consolidation](feedback-and-consolidation.md) for details.

The first four workflows share the same dispatch mechanism, label lifecycle, and agent infrastructure. Consolidation jobs are created as `WorkItem` rows by `ConsolidationService.TriggerAsync` and dispatched by the Scheduler's `WorkItemDispatchLoop` in the Consolidation tier of the `dispatchOrder` setting (by default the last, after Triage, Review, Decomposition and Implementation; see [Dispatch Priority](#dispatch-priority)). Consolidation jobs do not go through the label loop.

## Dispatch Mode

The pipeline dispatches work via Kubernetes Jobs. `DispatchOrchestrationService` prepares each request (resolves providers, vends tokens), then `KubernetesWorkDistributor` creates a Pending `WorkItem` row through `POST /api/work-items`. Code that runs inside the Pipeline API uses `ApiWorkDistributor` instead, which creates the row in-process through `WorkItemStore`, the same code behind `POST /api/work-items`. The Scheduler's leader-elected `WorkItemDispatchLoop` polls `GET /api/work-items/pending` and calls `POST /api/work-items/{id}/dispatch` for each item; the Pipeline API's `DispatchLifecycleService` checks capacity and creates the K8s Job. The resulting ephemeral agent pod picks up the full assignment via `GET /api/work-items/{id}/assignment` and reports terminal status via `POST /api/work-items/{id}/status`. The PipelineRun is created by the Pipeline API's `POST /api/work-items` handler. The Job Controller only reconciles Jobs after dispatch (timeouts, Job status sync, orphan cleanup).

**Payload snapshot:** When `POST /api/work-items` creates the row, `WorkItems.Payload` holds identity fields (issue identifier, provider config IDs, run ID, task type) and the context that is fetched at dispatch and not again: the linked issues, a review's pull request details, and the project context of a decomposition or triage. The dispatch adds the resolved agent route, which the claim uses. Mutable configuration — provider settings, quality gate configs, steering content, MCP servers — and the issue's own description and comments are **not** stored at enqueue time. Instead, `GET /api/work-items/{id}/assignment` fetches all mutable config fresh via `AssignmentEnricher` at the moment the agent pod claims the job. This means configuration changes take effect immediately for queued but not-yet-claimed work items (a routing change until the item is dispatched), with no risk of serving stale credentials or settings to long-queued jobs.

**K8s Job naming** uses three formats:

- **Work items** (implementation, review, decomposition, triage and consolidation runs), created by the Pipeline API's `DispatchLifecycleService`: `caa-{8 hex chars}` — the first 12 characters of `"caa-" + workItemId.ToString("N")` (e.g. `caa-7f3a9b2e`). The Job name also serves as the agent's `AGENT_ID`.
- **Model-fetch runs** dispatched by the Pipeline API's `ModelFetchJobService` for a model list update (any tool): `caa-models-{8 hex chars}` (e.g. `caa-models-7f3a9b2e`), from a freshly generated GUID.
- **Chat sessions** dispatched by `ChatJobDispatcher`: `caa-chat-{8 hex chars}`, from a freshly generated GUID.

### Dispatch Priority

When multiple WorkItems are pending and an agent becomes available, the Scheduler's `WorkItemDispatchLoop` selects the highest-priority item first. The Pipeline API sorts pending items by the `dispatchOrder` setting (Settings → System → Pipeline loop; `WorkItemDispatchOrderExtensions.ApplyDispatchOrder`) when the Scheduler fetches them. The default order:

| Dispatch Order | Run Type | Notes |
|----------------|----------|-------|
| 1st (highest) | Triage | [Triage](triage.md) runs |
| 2nd | Review | PR reviews and PR rework |
| 3rd | Decomposition / DecompositionAnalysis / EpicReview | All three epic decomposition phases |
| 4th | Implementation | Standard issue implementation |
| 5th (lowest) | Consolidation | Brain consolidation runs and refactoring scans |

Items that wait for something only an operator ends (a paused credential, a missing route, profile or job template, or a job template without a known tool; see [Agent Routing — Resolution Order](agent-routing.md#resolution-order)) sort behind all other pending items, so they never fill the dispatch window. A task type's tier is its position in the setting; it does not follow the `WorkItemTaskType` enum values (`Implementation=0, Review=1, Decomposition=2, Consolidation=3, Triage=4, Rework=5`). A PR rework has no place of its own in the setting: it shares Review's. Within a tier, items with a higher `PriorityWeight` go first (manual dispatches get 100, closed-loop dispatches 0, and operators can change it on the Work page), then the oldest enqueue time.

**Queue label check:** Right before the API creates the Job of an item the loop queued, when its route, the agent limits and the Kiro credential PVC allow the start, `QueueLabelGuard` reads the issue (a review or PR rework: the pull request) and looks for the label that queued it: `agent:next`, `agent:rework`, `agent:epic`, `agent:epic-approved`, `agent:state:epic` or `agent:triage`.

- Label there, or `agent:state:in-progress` (left over when a requeue could not swap it back): the item starts.
- Label gone, or the pull request no longer open: the item is cancelled and its run goes to the history as cancelled with the reason. No label is written and no notification is sent. The next item can start in the same dispatch cycle.
- Tracker not readable (error, rate limit, no answer within 5 seconds): the item stays Pending and says so on the Work page. The API asks that tracker again after a minute; until then its other items wait without a request behind the other queued work, so they never fill the dispatch window, and the work of other trackers starts. After the minute they are back in their turn. When the tracker answers that the issue does not exist, only that item waits, and it is tried again after 10 minutes.

Manual and consolidation work is not checked. The queue sweep (`queueSweepEnabled`) removes such items earlier, once per loop cycle; the check also holds when the sweep is off.

> **Note:** Consolidation `WorkItem` rows carry `PipelineRunType.Consolidation`. The Consolidation page lists them through `IUiRunClient.GetRunHistoryAsync` (the `/api/ui` run history) with `RunType = PipelineRunType.Consolidation`.

A single ID flows end-to-end:

```
PipelineRun.RunId = WorkItem.Id = hub GetRun(jobId)
```

The K8s Job name is a **truncated derivative** of the WorkItem ID (not the full GUID) and also serves as the agent's `AGENT_ID`. Hub methods (`RequestTokenRefresh`, `ReportStepTransition`, `ReportJobCompleted`) look up the PipelineRun by the agent's `jobId` (= WorkItem ID). If these don't match, the hub returns "No active run found". For `RequestTokenRefresh`, the hub also looks up the run type by this ID, to decide the token's scope.

See also: [Configuration](configuration.md) for all pipeline settings, and [Issue Workflows](github-issue-workflows.md) for how users interact with the pipeline via labels.

```mermaid
stateDiagram-v2
    direction TB

    [*] --> Created
    Created --> CloningRepository
    CloningRepository --> RunningEnvironmentSetup
    RunningEnvironmentSetup --> SyncingBrainRepoPreRun
    SyncingBrainRepoPreRun --> CreatingBranch
    CreatingBranch --> VerifyingBaseline
    VerifyingBaseline --> AnalyzingCode
    AnalyzingCode --> ReviewingAnalysis
    ReviewingAnalysis --> PostingAnalysis

    state ConfidenceGate <<choice>>
    PostingAnalysis --> ConfidenceGate
    ConfidenceGate --> GeneratingCode : ready
    ConfidenceGate --> AwaitingBaseline : ready, baseline still running
    AwaitingBaseline --> GeneratingCode
    ConfidenceGate --> Completed : not_ready (needs-refinement)
    ConfidenceGate --> Completed : wont_do (wont-do)
    GeneratingCode --> ReviewingCode
    ReviewingCode --> RunningQualityGates

    state QualityGateDecision <<choice>>
    RunningQualityGates --> QualityGateDecision
    QualityGateDecision --> PreparingForPullRequest : all passed
    QualityGateDecision --> GeneratingCode : failed, retries remaining
    GeneratingCode --> RunningQualityGates : gates re-run after a gate fix, without a review
    QualityGateDecision --> FinalizingPullRequest : failed, retries exhausted (draft PR)
    QualityGateDecision --> ConflictRestart : dirty PR, no retry consumed
    QualityGateDecision --> PrMerged : PR merged during CI wait
    QualityGateDecision --> PrClosed : PR closed during CI wait

    state FinalQualityCheck <<choice>>
    PreparingForPullRequest --> FinalizingPullRequest : cleanup changed nothing, code unchanged since the review
    PreparingForPullRequest --> FinalQualityCheck : quality gates re-run after a cleanup that changed code
    PreparingForPullRequest --> ReviewingCode : cleanup changed nothing, gate fixes changed code since the review
    FinalQualityCheck --> ReviewingCode : passed after the cleanup, code changed since the review
    ReviewingCode --> FinalQualityCheck : the review of fixes changed code
    ReviewingCode --> FinalizingPullRequest : the review of fixes changed nothing
    FinalQualityCheck --> FinalizingPullRequest : passed, no review of fixes left
    FinalQualityCheck --> GeneratingCode : failed, retries remaining
    GeneratingCode --> FinalQualityCheck : final gates re-run after a gate fix
    FinalQualityCheck --> FinalizingPullRequest : failed, retries exhausted (draft PR)

    FinalizingPullRequest --> ReflectingOnRun : brain repo configured and writable
    FinalizingPullRequest --> Completed : no writable brain repo
    FinalizingPullRequest --> Failed : draft PR (retries exhausted), no writable brain repo
    FinalizingPullRequest --> SyncingBrainRepoPostRun : draft PR, evidence only
    ReflectingOnRun --> SyncingBrainRepoPostRun
    SyncingBrainRepoPostRun --> Completed
    SyncingBrainRepoPostRun --> Failed : draft PR

    Completed --> [*]
    Failed --> [*]
    Cancelled --> [*]
    ConflictRestart --> [*]
    PrMerged --> [*]
    PrClosed --> [*]

    note right of Created
        Label swapped to agent in-progress on job acceptance
    end note
    note right of ConfidenceGate
        blockingIssues non-empty forces not_ready
    end note
    note right of QualityGateDecision
        Agent gets error feedback and fixes before re-check
    end note
    note left of FinalizingPullRequest
        Normal PR swaps to agent:state:done.
        agent:state:error is applied both when retries are exhausted (draft PR path)
        and when an unexpected exception escapes the pipeline boundary.
    end note
    note left of ReflectingOnRun
        Only if brain repo configured and not read-only.
        Feedback is collected afterwards in its own agent call.
    end note
```

## Pipeline Steps

```
Created → CloningRepository → RunningEnvironmentSetup → SyncingBrainRepoPreRun → CreatingBranch
  → VerifyingBaseline → AnalyzingCode → ReviewingAnalysis → PostingAnalysis → [Confidence Gate] → [AwaitingBaseline, only while the baseline still runs]
  → GeneratingCode → CheckingDroppedIdentifiers → ReviewingCode → RunningQualityGates → [Quality Gate Decision]
  → PreparingForPullRequest → [Final Quality Gate, only if the cleanup changed code] → [Review of fixes, only if the code changed since the review → Final Quality Gate, only if that review changed code]
  → FinalizingPullRequest → ReflectingOnRun → SyncingBrainRepoPostRun → Completed
```

Each step is represented by the `PipelineStep` enum. The pipeline tracks both the current step and a `HighWaterMark` (highest step ever reached), which the UI uses to show revisited steps during retries.

The workspace baseline's build and tests run next to the analysis (`AnalyzingCode` to `PostingAnalysis`). Code generation starts only after the baseline ended; while the run waits for it, the run is in the `AwaitingBaseline` step (shown as "Waiting for Baseline"). A run that the analysis stops cancels the baseline.

## State Descriptions

| Step | What Happens |
|------|-------------|
| **Created** | Run initialized, providers resolved and validated. Label swapped to `agent:state:in-progress` when the agent accepts the job (before any pipeline steps execute) |
| **CloningRepository** | Repository cloned to a fresh workspace directory |
| **RunningEnvironmentSetup** | Runs the repository's setup steps (e.g., package restore, auth configuration) with the project's and the repository's secrets injected; the repository's value wins for the same key. A step that exits non-zero fails the run, and later steps do not run. Skipped when neither has secrets and the repository has no setup steps |
| **SyncingBrainRepoPreRun** | Brain repository synced into workspace (if configured). Non-fatal on failure |
| **CreatingBranch** | Feature branch created from default branch (format: `feature/auto-{issueNumber}-{slug}-{runId[..8]}` — the run ID is truncated to its first 8 characters) |
| **VerifyingBaseline** | Agent health check (a failure stops the run), then the baseline health check starts: build and tests on the branch before the agent writes code. It flags broken base branches on the run page and does not stop the run. It continues next to the analysis, so this step ends after the agent health check. Skipped when `BaselineHealthCheckEnabled` is false |
| **AnalyzingCode** | Agent analyzes the issue and codebase, writes `analysis.md` and `analysis-assessment.json`. Before analysis begins, the pipeline downloads images from the issue/PR body (if `EnableIssueImageExtraction` is true and the agent model supports vision input) and checks for analysis staleness — if the issue body changed, the agent previously errored, or enough commits landed since the last analysis (`AnalysisCommitThreshold`), a fresh analysis is forced. The issues linked to the issue (its native parent and the issues it mentions, fetched at dispatch) are written to `.agent/linked-issue-{id}.md` before this step; the analysis and implementation prompts call them optional context. |
| **ReviewingAnalysis** | Adversarial review of the analysis — validates completeness, flags gaps (when `AnalysisReviewEnabled` is true) |
| **PostingAnalysis** | Analysis comment posted to the GitHub issue |
| **AwaitingBaseline** | Code generation waits for the workspace baseline started in VerifyingBaseline. Entered only when the baseline is still running after the analysis; the sidebar shows it only while the run waits or when the run ended there |
| **GeneratingCode** | Agent implements the changes. Also used during quality gate retries |
| **CheckingDroppedIdentifiers** | Post-codegen verification that identifiers present in force-resolved conflict files were re-applied during code generation. A file that is missing afterwards is reported as a whole. Non-blocking — always continues regardless of outcome. |
| **ReviewingCode** | Multi-agent code review: each review agent writes findings, then a fix agent addresses `[CRITICAL]` items. The acceptance criteria check runs next to the review agents when the provider supports parallel runs, and after them otherwise. After all review iterations complete, an AI-generated change summary and verdict (approve/request-changes) is produced. PR review runs post it with their findings; implementation runs keep it on the run only, and their PR body shows the acceptance-criteria table. If the last iteration's fix was for a non-compliant acceptance criterion, the check runs once more after it. After the quality gates passed, one more iteration reviews only the changes that the gate fixes and the cleanup made (see PreparingForPullRequest). |
| **RunningQualityGates** | Build, tests, and external CI checks run. Fixes made here are reviewed once before the PR, together with the cleanup's changes (see PreparingForPullRequest). Fixes made after that review, or after failed post-PR CI, are not reviewed again. When the PR body is written, a note under the acceptance-criteria table names how many fix attempts no review covered. |
| **PreparingForPullRequest** | Agent cleans up the working directory (removes debug artifacts, unused code, formatting). Quality gates run one final time if the cleanup changed the commit or the working tree, or if that cannot be determined. Otherwise the earlier passing result stands. Then, if the code changed since the code review, one review iteration with the same reviewers covers only those changes, and its acceptance criteria check replaces the earlier one; if it changes code, the quality gates run once more. |
| **FinalizingPullRequest** | PR created (normal or draft). Blacklisted file detection happens here. For a normal PR the agent then writes a structured PR description (non-fatal on failure) and the PR is marked ready for review last |
| **ReflectingOnRun** | Agent proposes lessons from the run: at most 5 lines in `.agent/brain-candidates.md` (if a brain repo is configured and not read-only). It does not edit `.brain/`. After reflection and the brain sync, every non-draft run collects feedback in a separate agent call (standalone feedback prompt, `FeedbackTimeoutSeconds`, default 60 s), with or without a brain repo |
| **SyncingBrainRepoPostRun** | The run's inbox file (evidence and the proposed lessons) is written to the brain repository through the provider's API. A draft PR run writes it too, with evidence only |
| **Completed** | Terminal state — run succeeded, or the confidence gate stopped it (`not_ready` or `wont_do`) |
| **Failed** | Terminal state — unrecoverable error or retries exhausted |
| **Cancelled** | Terminal state — user cancelled the run |
| **PrMerged** | Terminal state — the run's PR was merged while the run was active (found at run start by `CreateBranchStep` or during CI polling). The run ends Succeeded without further commits, and the label becomes `agent:state:done` |
| **PrClosed** | Terminal state — the run's PR was closed without merging while the run was active. The run ends Cancelled, and the label becomes `agent:state:cancelled` |
| **ConflictRestart** | Terminal-like state — PR branch became conflicted with main during CI polling (GitHub holds all CI checks in "Expected" state for dirty PRs). The pipeline terminates immediately without consuming a retry slot. `FinalLabel = agent:next` causes `PostCompletionBookkeepingAsync` to swap the issue label to `agent:next` automatically, re-queuing the run. If the PR was already marked ready, the re-dispatched run enters `RunMode.Rework`, rebases (main wins), and re-enters the full pipeline. If the PR is still the early draft, the run closes it and starts again on a fresh branch. No human action required. A [PR rework](pr-review.md#pr-rework) is not queued again: its run ends Failed with the reason on the pull request. |

When the workspace baseline fails, its failure lines are added to the code generation prompt with instructions to fix them as part of the change, or to report them in the PR description if they are clearly environmental. The baseline never stops the run.

## Confidence Gate

After the analysis phase, the pipeline evaluates the agent's structured assessment (`analysis-assessment.json`):

```mermaid
flowchart TD
    PA[PostingAnalysis] --> CG{Confidence Gate}
    CG -->|ready| GC[GeneratingCode]
    CG -->|not_ready| N[Completed\nagent needs-refinement]
    CG -->|wont_do| C[Completed\nagent wont-do]
```

- **`ready`** — proceed to code generation
- **`not_ready`** — abort, label `agent:state:needs-refinement`, post blocking issues to GitHub
- **`wont_do`** — mark Completed, label `agent:state:wont-do`, post reasoning to GitHub

Override rule: if `blockingIssues` is non-empty, the gate forces `not_ready` regardless of the recommendation value. Unknown recommendation values (e.g. typos) are treated as `not_ready` (fail-closed design) — this prevents accidental progression on malformed assessments.

## Quality Gate Retry Loop

After code generation and review, quality gates run. If they fail, the pipeline enters a retry loop:

```mermaid
flowchart TD
    RQG[RunningQualityGates] --> GP{Gates Passed?}
    GP -->|yes| PREP[PreparingForPullRequest\nagent cleanup]
    GP -->|no| RL{retries remaining?}
    RL -->|yes| GC[GeneratingCode\nagent gets error feedback]
    RL -->|no| FF[CollectFailureFeedback\n60s agent call]
    FF --> DPR[Draft PR\nagent error label]
    GC --> RQG2[RunningQualityGates\nre-validate]
    RQG2 --> GP
    PREP -->|cleanup changed code| FQG[RunningQualityGates\nfinal pass]
    PREP -->|cleanup changed nothing| RF{Code changed since\nthe code review?}
    FQG -->|pass| RF
    RF -->|no, or already reviewed again| PR[FinalizingPullRequest]
    RF -->|yes| RC[ReviewingCode\nreview of fixes, once]
    RC -->|changed nothing| PR
    RC -->|changed code| FQG
    FQG -->|fail| RL2{retries remaining?}
    RL2 -->|yes| GC2[GeneratingCode\nagent gets error feedback]
    GC2 --> FQG
    RL2 -->|no| FF
    GP -->|PR conflicted| CR[ConflictRestart\nno retry consumed]
```

Quality gates checked (in order):
1. **Compilation** — Build command must succeed with 0 errors
2. **Tests** — Test command must have 0 failures
3. **External CI** — External CI pipeline must pass (if enabled). Requires commit + push before checking

> **Coverage enforcement:** The built-in coverage threshold gate was retired. To enforce coverage minimums, pass the appropriate flag via the `TestArguments` field on the QGC (e.g., `--minimum-coverage 80` for a test runner that supports it, or `--coverage-fail-below 80` for pytest-cov). The test command will fail with a non-zero exit code if the threshold is not met, which the Tests gate will catch.

External CI is only evaluated after local gates (compilation, tests) pass. If any gate (including external CI) fails, the pipeline enters the retry loop — the agent gets error feedback and attempts to fix the code. After all retries are exhausted, the run falls back to a draft PR. Infrastructure-level CI failures (runner crashes, network errors) are counted separately via `MaxInfrastructureRetries` and do not consume the agent's code-fix retry budget. An error while reading the CI status (for example a provider API 5xx) is polled again up to `MaxInfrastructureRetries` times and never costs a code-fix retry; if it persists, the gate fails as an infrastructure failure without an LLM retry.

Before a fix round starts for a completed but failed External CI run (local gates passed and a pipeline provider is configured), the pipeline re-runs CI once on the unchanged code using the same empty-commit re-push. A retry loop allows at most 2 such CI re-runs. If the re-run passes, no fix round runs and the retry budget is not consumed. If it fails again, the fix agent runs with a prompt that starts with `CI failed again on a re-run of unchanged code, so the failure is real.` CI timeouts, status-read errors, refused workflow pushes, and infrastructure failures are not re-run this way.

**No-progress stop:** The pipeline compares the commit and the changed files before and after every fix-agent call. After a round that changed nothing the gates still run again, because that also re-runs a flaky check. When a second round in a row changes nothing, the retries stop before the gates run again, and the run ends as if all retries were used: draft PR, failure feedback, `FailureCategory = QualityGateExhausted`. A round that only waited for the model provider or got an empty answer, and a CI re-run on unchanged code, neither count nor reset the count. Each retry loop (before the PR, final gates, post-PR CI) counts on its own.

**Post-PR CI:** When external CI is configured, the pipeline waits after `FinalizingPullRequest` for CI on the PR's head commit: runs that already ran on that commit count, and after a short grace period (`ExternalCiPollInterval`) runs that marking the PR ready triggers are waited for too. A result from an older commit never counts. If they fail, the retry loop runs again: a passing retry ends the run Completed; when the retries run out, the PR is finalized as a draft and the run ends Failed with `FailureCategory = QualityGateExhausted`.

**Conflict-restart short-circuit:** Before each empty-commit re-trigger push (and before the final exhaustion failure), `PollCiWithNotStartedRetryAsync` checks the PR's mergeability via `IsPullRequestBehindBaseAsync`. If the PR branch is `Conflicted` (dirty) with main, GitHub holds all required CI checks in "Expected — Waiting for status to be reported" state and will not schedule them regardless of how many commits are pushed. When a conflict is detected, the pipeline returns `ConflictRestart` status immediately without pushing any empty commit, without entering the retry loop, and without creating a draft PR. `run.FinalLabel = agent:next` is set, causing the issue to be automatically re-labelled `agent:next` and re-dispatched. When the conflict is found after the PR was marked ready, the re-dispatched run enters `RunMode.Rework`, rebases (main wins), and re-enters the full pipeline. When it is found by the CI poll before that, the PR is still the early draft: the re-dispatched run closes it and starts again on a fresh branch from the base branch. This avoids exhausting the 15-attempt retry budget (150+ minutes) on a branch that GitHub will never build.

The retry prompt includes the full gate failure details and points the agent to diagnostic output files. Each retry attempt is a `--resume` call, so the agent has full conversation history.

If all retries are exhausted, or the fix agent changed nothing twice in a row, a **draft PR** is created with the failing code and the issue label is set to `agent:state:error`. The pipeline completes with `FailureCategory = QualityGateExhausted`. When external CI failed for an infrastructure reason, it completes with `FailureCategory = InfrastructureFailure` instead. The same applies when the fix agent's model provider is misconfigured, answers 10 consecutive rate-limit/overload responses, or returns 3 empty answers in a row (exit code 0, no tokens, no output); none of these costs a retry. A used-up quota or rejected credentials end the run Failed (`InfrastructureFailure`) without failure feedback and without a draft PR: the API pauses the credential and queues the work again, unless the route's fallback runs on the same job template (Claude Code, or OpenCode with the same Base URL): then the run continues on the fallback in its pod (see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses)). The same applies when any other agent call of the run (code review, acceptance-criteria check, cleanup) hits a used-up quota or rejected credentials before the PR is marked ready. A run that has already marked its PR ready finishes normally, with one exception: when CI on the ready PR fails and the fix agent then hits the limit, the PR goes back to a draft and the run ends Failed (`InfrastructureFailure`). `agent:state:error` is applied both when retries are exhausted (draft PR path) and when an unexpected exception escapes the pipeline's error boundary (e.g., unhandled infrastructure failure) — in both cases the issue requires human attention before the next run.

## Label Transitions

```mermaid
stateDiagram-v2
    direction LR
    state "no label" as none
    state "agent next" as next
    state "agent in-progress" as ip
    state "agent done" as done
    state "agent needs-refinement" as nr
    state "agent wont-do" as wd
    state "agent error" as err
    state "agent cancelled" as cancel

    none --> next : user adds label
    next --> ip : pipeline starts
    ip --> done : success
    ip --> nr : not_ready
    ip --> wd : wont_do
    ip --> err : error / timeout
    ip --> cancel : user cancels
    ip --> next : conflict restart (automatic)
    ip --> next : credential paused, no same-image fallback (automatic requeue)
    ip --> done : PR merged during run
    ip --> cancel : PR closed without merge
    done --> next : user requests rework
    err --> next : user re-queues
    nr --> next : user refines issue
    wd --> next : user disagrees
    cancel --> next : user re-queues
```

To re-queue an issue in closed-loop mode, add `agent:next`. The loop skips an issue that still carries `agent:state:error` or `agent:state:needs-refinement`, so remove that label as well; a leftover `agent:state:wont-do` or `agent:state:cancelled` does not stop it. A manual dispatch from the issue drawer works from any of these labels and replaces the old label with `agent:next` first; a re-dispatch from the run page leaves the label until the run starts.

The `ip → next` conflict-restart transition is automatic and does not require human action. It fires when `PollCiWithNotStartedRetryAsync` detects a conflicted PR branch during CI polling. The re-dispatched run reworks a PR that was already marked ready (`RunMode.Rework`, rebased onto the base branch); a PR that is still the early draft is closed, and the run starts on a fresh branch. A PR rework has no such transition: a conflict ends it, because it only adds commits to the branch, and the user adds `agent:rework` again after resolving the conflicts. A run whose agent credential hit its quota or was rejected also returns to `agent:next` automatically, unless it continues on a fallback on the same job template; its work waits in the queue until the credential is resumed, or runs on its row's fallback (see [Agent Routing — Fallback Routes](agent-routing.md#fallback-routes)).

## Housekeeping

`HousekeepingService` is a per-poll-cycle orchestrator that manages open agent PRs (branch `feature/auto-*` in the repository itself, whatever label the issue carries) and stale agent branches. A PR from a fork is never an agent PR, whatever its branch is called; one whose branch starts with `feature/auto-` gets no housekeeping at all. It is enabled per template via `HousekeepingEnabled: true` on the `PipelineJobTemplate`. Two extracted collaborators handle the concrete work: `IssueReworkService` (conflict rework) and `StaleBranchCleaner` (stale branch deletion).

### What it does each poll cycle

1. **Conflict rework** — `IssueReworkService.TriggerConflictReworkAsync` handles every open agent PR that is merge-conflicted: extracts linked issues, swaps the issue's label back to `agent:next` so the pipeline dispatches a rework run. Skips issues already carrying an active label (`agent:next`, `agent:state:in-progress`, `agent:epic`, `agent:state:review`, `agent:epic-approved`, `agent:state:epic`) or an abandonment label (`agent:state:wont-do`, `agent:state:cancelled`). Only an issue that carries `agent:state:done`, `agent:state:error` or `agent:state:needs-refinement`, the labels a finished run leaves, is re-queued: an issue without an agent label, or one in triage, stays as it is, even when the PR's text or a mention of the PR links it.

2. **Automated branch updates** — For every open agent PR that is behind its base branch: triggers a server-side branch update (fire-and-forget). Respects the `effectiveConcurrencyLimit` (template-level `HousekeepingConcurrencyLimit` or global fallback) — at most N updates are in-flight per repository at any time. Draft PRs and branches with active runs are skipped. PRs whose required checks failed on the head commit come last, after all other PRs, human ones included: merging the base branch rarely repairs them, and an update holds the slot. This works on GitHub; for a private repository the GitHub App needs read access to Checks and Commit statuses. Without it, and on GitLab, the checks do not change the order.

   Human PRs with auto-merge enabled also receive branch updates, at lower priority than pipeline PRs. Pipeline PRs have first claim on the free concurrency slots; human PRs use whatever slots remain after pipeline PRs are processed. A human PR that already has an in-flight update keeps its slot until the CI run finishes — these in-flight slots count against the shared limit so that the total CI load stays bounded. Human PRs are only updated on providers whose update adds a merge commit and preserves the author's branch history (GitHub); providers that rebase the branch (GitLab) would rewrite history and diverge the author's local copy, so human PRs are skipped on GitLab. Human PRs never trigger conflict rework — a conflicted human PR is silently skipped.

3. **Stale branch cleanup** (when `HousekeepingBranchCleanupEnabled: true`) — `StaleBranchCleaner.RunIfDueAsync` runs on a configurable interval (`HousekeepingBranchCleanupIntervalMinutes`, default 60 min): lists all `feature/auto-*` branches, skips any that have an open PR or whose linked issue carries an active label, deletes the rest. When the open PRs are not fully known, because the poll failed or reached `ClosedLoopMaxPagesToFetch`, it deletes nothing and tries again in the next cycle.

### Configuration

See [Configuration — Housekeeping](configuration.md#housekeeping) for all settings and their defaults.

## Error Handling

Any step can transition to `Failed` on error. The pipeline catches exceptions at each phase boundary and records the failure reason. Specific behaviors:

- **Clone failure** — immediate fail, no retry
- **Analysis failure** — retries up to `maxAnalysisRetries` (assessment file missing, malformed JSON, analysis too short); on exhaustion, the run fails with `agent:state:error` (the gate never ran, so this is not a verdict on the issue)
- **Agent timeout** — fail with exit code 124
- **Blacklisted files** — excluded from commits with a warning logged
- **External CI timeout** — treated as gate failure, enters retry loop
- **Push refused for workflow files** — the agent is told to rebase onto the base branch (or revert its own `.github/workflows` change); a second refusal in a row ends the retries as an infrastructure failure.
- **Someone pushed to the branch during the run** — the next push first merges their change into the run's branch and continues. If the two conflict, the push is refused, no fix agent is started, and the run fails with `agent:state:error` and the reason. Their commits stay on the branch; the run's commits since its last push are lost. The push is refused in the same way when the branch history was rewritten during the run, that is, the commit the run last checked out or pushed, or a commit the run merged since and still holds, is no longer part of it: an amend, a reset or a rebase, including "Update branch" with rebase on GitHub and a merge request rebase on GitLab. A merge would bring back what was removed. Known limit: if the run merged a commit, that push failed, and the run has since rebased and then edited or deleted part of that change, a removal of the commit is not detected, and the next push can bring its content back.
- **Cancellation** — `OperationCanceledException` caught at top level, label set to `agent:state:cancelled`

When Kubernetes marks an agent Job failed because its pods crashed or ran out of memory, the agent cannot report its outcome. The Job Controller then records the failure category and the last 100 lines of the last failed pod's log on the run, and the run page shows them under "Agent pod log". The log is capped and secrets that look like `token=…` are masked. The Job Controller needs `get` on `pods/log` for this; the Helm chart grants it.

### Failure diagnosis

Every failed run is diagnosed on page render by `RunDiagnoser.Diagnose` (in `CodingAgent.Pipeline.Services`). The diagnosis is a verdict, a title, an explanation, a next step, and up to three evidence lines. It is computed from the run summary and the recent run history — **nothing is stored** — so it appears on page load without any extra pipeline work.

The run page shows the diagnosis as a card below the failure callout. The Attention page shows `{Verdict}: {Title}` as the subline on each failed run row.

#### Verdicts

| Verdict | Meaning |
|---------|---------|
| `Transient` | A platform hiccup; re-dispatching is enough |
| `Configuration` | A deployment setting must change (memory, timeout, credentials) |
| `Repository` | The repository is the cause (a gate that fails across runs) |
| `Agent` | The agent crashed or could not finish the change |
| `Unknown` | No rule matched |

#### Rules (first match wins)

| # | Condition | Verdict |
|---|-----------|---------|
| 1 | Platform category and ≥ 3 other failed runs with a platform category and a different issue within 10 minutes | Transient |
| 2 | `ExitCodeFailure` and reason contains `OOMKilled` or `exit code 137` | Configuration |
| 3 | `TokenRefreshFailure` | Configuration |
| 4 | `Timeout` | Configuration |
| 5 | `InfrastructureFailure` | Transient |
| 6 | `ExitCodeFailure` (non-OOM) | Agent |
| 7 | Quality gate failed and ≥ 2 other runs of the same repo failed the same gate in the last 24 hours | Repository |
| 8 | Quality gate failed (cross-run condition not met) | Agent |
| 9 | Anything else | Unknown |

`RunDiagnoser.Diagnose` returns `null` for non-failed runs and for `GateRejected` runs (the gate comment already explains the outcome).

## Orphaned Label Recovery

The `OrphanedLabelRecoveryService` (in `CodingAgent.Scheduler`) is a background service that detects issues stuck with the `agent:state:in-progress` label when no corresponding active run exists in the orchestrator. This can happen when:

- The orchestrator crashes mid-run and restarts
- A run is cleaned up from memory but the label swap to a terminal state fails
- An agent pod exits unexpectedly and the orchestrator's disconnect handler completes before the run label is swapped to a terminal value

### Behavior

1. **Grace period** — On startup, waits 60 seconds before the first sweep to allow agents to reconnect after a pod restart
2. **Initial sweep** — Runs immediately after the grace period
3. **Periodic sweeps** — Repeats at the configured `orphanedLabelSweepIntervalMinutes` interval (default: 30 min)

### Sweep Logic

Each sweep:
1. Collects the trackers of all pipeline job templates and the epic tracker of every enabled project, without duplicates. Only the leader Scheduler replica sweeps.
2. For each issue provider, queries for open issues with the `agent:state:in-progress` label
3. Skips an issue whose WorkItem is still active or ended in the last 5 minutes (`IPipelineApiWorkItemClient.IsIssueDistributedAsync`), then re-reads its labels.
4. If it now carries two or more status labels, keeps one by `AgentLabels.DualLabelResolutionPrecedence`; if it already carries a terminal label, leaves it.
5. Otherwise, if the issue's latest work item Succeeded (its completion report was lost), swaps the label to that item's final label (for example `agent:next` after a conflict restart), else `agent:state:done`. If it was Cancelled, the label becomes its final label, else `agent:state:cancelled`.
6. Otherwise swaps the label to `agent:state:error`.
7. Then scans open `agent:state:done`, `agent:state:error` and `agent:state:needs-refinement` issues and resolves any that carry a second status label (left behind by a label swap whose remove step failed) to one label, by `AgentLabels.DualLabelResolutionPrecedence`.
8. Pull requests with `agent:state:in-progress` in the templates' repositories are checked in the same order; their review and rework work items are keyed by the repository. A pull request whose work item is still active or ended in the last 5 minutes is left alone. Its labels are then re-read, and it is skipped when the read fails, it is no longer open or `agent:state:in-progress` is gone.
   - With two or more status labels, `agent:rework` is kept when it is one of them: a swap removes all other status labels, so the request would be lost. This also starts a rework again when the run that picked it up has died before the label was removed.
   - Else the label that comes first by `AgentLabels.DualLabelResolutionPrecedence` is kept, if it is a final one: `agent:state:done`, `agent:state:error`, `agent:state:needs-refinement`, `agent:state:wont-do`, `agent:state:cancelled` or `agent:state:review`.
   - In every other case the pull request gets the label of the latest work item's outcome, as in steps 5 and 6.

   Unlike issues (step 7), pull requests without `agent:state:in-progress` are not scanned.

### Error Handling

- Individual sweep failures are logged as warnings and retried on the next interval
- A sweep that is cancelled while the Scheduler keeps running (the leader lease is lost, or a call times out) is logged as interrupted; the service goes on, and only stopping the Scheduler ends it
- Individual issue label-swap failures are logged and skipped (other issues continue processing)
- Provider configuration lookup failures are logged and the provider is skipped

### Configuration

| Setting | Default | Description |
|---------|---------|-------------|
| `orphanedLabelSweepIntervalMinutes` | 30 | Minutes between recovery sweeps |

See [Configuration](configuration.md) for the full settings reference.

---

## PR Review Pipeline

The PR review pipeline is a parallel workflow that processes pull requests for automated code review. It reuses the same dispatch mechanism (`agent:next` label polling), the same step execution pattern, and the same agent execution infrastructure — but with a shorter step sequence that skips analysis, code generation, and quality gates.

### Overview

```mermaid
flowchart TD
    A[PipelineLoopService] -->|Poll cycle| B{Template ReviewEnabled?}
    B -->|Yes| C[ListOpenPullRequestsAsync]
    B -->|No| D[Skip PR polling]
    C --> E{PRs found?}
    E -->|Yes| F[Filter: skip in-progress]
    F --> G[DispatchScheduler.DispatchPrRoundAsync]
    G --> H[Agent picks up job]
    H --> S1

    subgraph Steps["PR Review Step Sequence"]
        S1[1. CloneRepository]
        S1b[2. EnsureAgentGitignore]
        S1c[3. WriteMcpConfig]
        S1d[4. WriteSteering]
        S2[5. CreateBranch]
        S3[6. SyncBrainPreRun]
        S3a[7. WriteBrainSkills]
        S3b[8. DownloadIssueImages]
        S4[9. ExtractLinkedIssues]
        S4b[10. CloneProjectReviewRepositories]
        S5[11. ReviewCode]
        S6[12. PostReviewFindings]

        S1 --> S1b --> S1c --> S1d --> S2 --> S3 --> S3a --> S3b --> S4 --> S4b --> S5 --> S6
    end
```

### Review Step Sequence

| # | Step | Description |
|---|------|-------------|
| 1 | `CloneRepositoryStep` | Clone the repository to a fresh workspace |
| 2 | `EnsureAgentGitignoreStep` | Ensure `.agent/` is in `.gitignore` |
| 3 | `WriteMcpConfigStep` | Write MCP server configuration for the agent |
| 4 | `WriteSteeringStep` | Write pipeline steering content to the workspace |
| 5 | `CreateBranchStep` | Check out the PR branch (rework path, skip merge from base) |
| 6 | `SyncBrainPreRunStep` | Sync brain repository if configured (non-fatal on failure) |
| 7 | `WriteBrainSkillsStep` | Write (or remove) the brain skills steering file for the agent tool; runs even without a brain |
| 8 | `DownloadIssueImagesStep` | Download images from the PR body and linked issues for review agents |
| 9 | `ExtractLinkedIssuesStep` | Extract linked issues, write context files, write PR conversation context |
| 10 | `CloneProjectReviewRepositoriesStep` | Clone the project's other repositories read-only when the project has its own reviewers |
| 11 | `ReviewCodeStep` | Resolve reviewer configs and execute multi-agent code review |
| 12 | `PostReviewFindingsStep` | Format findings and post as PR review comment |

### Review Run State Machine

```mermaid
stateDiagram-v2
    [*] --> Created
    Created --> CloningRepository
    CloningRepository --> CreatingBranch
    CreatingBranch --> SyncingBrainRepoPreRun : if brain configured
    CreatingBranch --> ExtractingLinkedIssues : no brain
    SyncingBrainRepoPreRun --> ExtractingLinkedIssues
    ExtractingLinkedIssues --> ReviewingCode
    ReviewingCode --> PostingFindings
    PostingFindings --> Completed
    
    CloningRepository --> Failed
    CreatingBranch --> Failed
    ReviewingCode --> Failed
    PostingFindings --> Failed : the review cannot be posted
    Created --> Cancelled
```

> **Note:** Infrastructure steps (EnsureAgentGitignore, WriteMcpConfig, WriteSteering) execute between Clone and CreateBranch but do not have dedicated `PipelineStep` enum values — they run transparently within the `CloningRepository` phase. WriteBrainSkills, which runs right after SyncBrainPreRun, likewise has no `PipelineStep` value of its own.

### Rework Step Sequence

A [PR rework](pr-review.md#pr-rework) run has no analysis, code review or pull request creation:

| # | Step | Description |
|---|------|-------------|
| 1 | `CloneRepositoryStep` | Clone the repository to a fresh workspace |
| 2 | `EnsureAgentGitignoreStep` | Ensure `.agent/` is in `.gitignore` |
| 3 | `WriteMcpConfigStep` | Write MCP server configuration for the agent |
| 4 | `WriteSteeringStep` | Write pipeline steering content to the workspace |
| 5 | `RunEnvironmentSetupStep` | Set up the build environment |
| 6 | `SyncBrainPreRunStep` | Sync brain repository if configured (non-fatal on failure) |
| 7 | `WriteBrainSkillsStep` | Write (or remove) the brain skills steering file for the agent tool |
| 8 | `DownloadIssueImagesStep` | Download images from the PR body and linked issues |
| 9 | `PrepareReworkStep` | Write the PR, its comments and linked issues to files; end the run for a fork or when no comment asks for a change |
| 10 | `CreateBranchStep` | Check out the PR branch, without a merge or rebase from base |
| 11 | `VerifyBaselineStep` | Start the baseline build and tests |
| 12 | `AwaitBaselineStep` | Wait for the baseline result |
| 13 | `GenerateReworkStep` | The agent makes the changes the comments ask for; a run that changed nothing ends here |
| 14 | `RunQualityGatesStep` | Run the quality gates and CI, push the changes and post the rework comment |

### PR Label Lifecycle

PR review runs follow the same label lifecycle as implementation runs:

```mermaid
stateDiagram-v2
    direction LR
    state "agent next" as next
    state "agent in-progress" as ip
    state "agent done" as done
    state "agent error" as err
    state "agent cancelled" as cancel

    next --> ip : review starts
    ip --> done : review succeeds
    ip --> err : review fails
    ip --> cancel : user cancels
    ip --> next : quota used up or login rejected, no same-image fallback (automatic requeue)
    done --> next : user requests re-review
    err --> next : user re-queues
```

- **Dispatch**: `agent:next` → `agent:state:in-progress`
- **Success**: `agent:state:in-progress` → `agent:state:done`
- **Failure**: `agent:state:in-progress` → `agent:state:error`
- **Cancellation**: `agent:state:in-progress` → `agent:state:cancelled`
- **Quota used up or login rejected**: `agent:state:in-progress` → `agent:next`; the credential is paused and the review is queued again, where it waits for the credential or runs on the row's fallback; with a fallback on the same job template (Claude Code, or OpenCode with the same Base URL) the review continues instead (see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses))

Re-review is always explicitly triggered by the user (remove `agent:state:done`, re-add `agent:next`). New commits alone do NOT trigger re-review.

A PR rework is triggered by `agent:rework`, also on a pull request that carries `agent:state:done`, `agent:state:error` or `agent:state:cancelled`:

- **Dispatch**: `agent:rework` → `agent:state:in-progress`
- **Success**: `agent:state:in-progress` → `agent:state:done`
- **Failure** (no feedback, failing quality gates, merge conflicts, a failed agent call that changed nothing): `agent:state:in-progress` → `agent:state:error`
- **Cancellation**: `agent:state:in-progress` → `agent:state:cancelled`
- **Quota used up or login rejected**: `agent:state:in-progress` → `agent:rework`; the rework is queued again

### Loop Mode Configuration

Each `PipelineJobTemplate` has five independent toggles controlling which work types it processes:

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `ImplementationEnabled` | `bool` | `true` | Template polls for issues and dispatches implementation jobs, and polls for PRs labelled `agent:rework` and dispatches PR rework |
| `ReviewEnabled` | `bool` | `true` | Template polls for PRs and dispatches review jobs |
| `DecompositionEnabled` | `bool` | `false` | Template polls for epics and dispatches decomposition jobs |
| `HousekeepingEnabled` | `bool` | `false` | Template evaluates open agent PRs for branch updates, conflict rework, and stale branch cleanup |
| `TriageEnabled` | `bool` | `false` | Template polls for `agent:triage` issues and dispatches triage jobs |

The existing `Enabled` property acts as a master switch — when `false`, all work types (implementation, review, decomposition, triage and housekeeping) are disabled regardless of individual flags.

#### Configuration Examples

**Both enabled (default):**
```json
{
  "Name": "Full Pipeline",
  "Enabled": true,
  "ImplementationEnabled": true,
  "ReviewEnabled": true
}
```

**Review-only template** (dedicated to PR reviews, no implementation):
```json
{
  "Name": "Review Only",
  "Enabled": true,
  "ImplementationEnabled": false,
  "ReviewEnabled": true
}
```

**Implementation-only template** (no PR reviews):
```json
{
  "Name": "Implementation Only",
  "Enabled": true,
  "ImplementationEnabled": true,
  "ReviewEnabled": false
}
```

Settings are read at the start of each poll cycle, allowing runtime changes via the configuration UI without restarting the loop.

### Poll-Cycle Scheduler Priority

When multiple work types are queued in the same poll cycle, the loop uses a priority order — not round-robin — to decide which queue to serve first. The poll-cycle queue selection uses the same `PipelineConfiguration.DispatchOrder` setting as the Scheduler's `WorkItemDispatchLoop` (Settings → System → Pipeline loop); by default both order work as Triage > Review > Decomposition > Implementation > Consolidation:

| Priority | Work Type | Notes |
|----------|-----------|-------|
| 1 (highest) | Triage | `agent:triage` issues; no concurrency cap of its own, but counts toward the job template and all-agents limits |
| 2 | Pull Requests (Review) | PR reviews and PR rework. A template's next rework goes before its next review |
| 3 | Decomposition | All three epic phases: analysis, creation and epic review |
| 4 | Issues (Implementation) | Dispatched last |

The scheduler iterates this order on each turn, selecting the first queue with eligible work. If the highest-priority queue has nothing to dispatch, it falls through to the next. Consolidation jobs are queued as `WorkItem` rows and dispatched in the Consolidation tier (by default the last) by the Scheduler's `WorkItemDispatchLoop`. They do not participate in the closed-loop scheduler.

### Dispatch Budget Sharing

All active queues share the `ClosedLoopMaxRunsPerCycle` budget.

- Total dispatches per cycle never exceed `ClosedLoopMaxRunsPerCycle`
- Queues are served in strict priority order. Only issues have a floor: when issues are waiting and the budget is at least 2, `MinIssueSlots` (default 1) slots of the cycle's budget are kept for them. Decomposition has no reserved slot.
- PRs are processed in FIFO order (oldest `CreatedAt` first)
- Draft PRs are included in review dispatch (a warning is shown in the UI)
- Reviews skip PRs with `agent:state:error`, `agent:state:in-progress`, `agent:state:done`, or `agent:state:cancelled`. A PR rework skips only PRs with `agent:state:in-progress`
- When a template of the repository has `ImplementationEnabled`, a PR with both `agent:rework` and `agent:next` is queued for rework only
- Decomposition dispatch is additionally gated by `MaxConcurrentDecompositions`

### Issue Dependency Tracking

Issues referencing `Blocked by #N`, `Depends on #N`, `Requires #N`, or `After #N` in their body are automatically held until all referenced issues are closed. See [Issue Workflows](github-issue-workflows.md) for the user-facing patterns.

### Linked Issue Extraction

The review pipeline extracts linked issues from the PR to provide requirements context to the review agent. This enables the reviewer to evaluate the PR against the original acceptance criteria.

Linked issues are found at dispatch time by `FetchLinkedIssueContextsAsync` in `DispatchOrchestrationService`, which parses the PR title and description. `ExtractLinkedIssuesStep` (agent-side) parses nothing: it writes the pre-fetched issues to the workspace, or falls back to the PR title and description when there are none.

#### Close Line of a Pipeline PR

The issue tracker and the code repository of a template can be different repositories, and GitHub and GitLab resolve a bare `#N` in the repository of the PR. The pipeline therefore writes the close line from the issue's URL (`IRepositoryProvider.FormatCloseReference`):

| Issue | Close line |
|-------|------------|
| In the code repository, or its URL is unknown | `Closes #N` |
| GitHub code repository, issue in another repository on the same host | `Closes owner/repo#N` |
| Anything else | `Closes <issue URL>` (on a foreign host this is only a link) |

#### Recognized Patterns

The patterns below apply at dispatch time, parsed by `FetchLinkedIssueContextsAsync` in `DispatchOrchestrationService`.

- Closing keywords: `closes #N`, `fixes #N`, `resolves #N` (and all verb forms: `close`, `fixed`, `closed`, `resolve`, `resolved`) — recognized by `ParseAllClosingKeywords`, which also accepts `GH-N` after a closing keyword
- A closing keyword followed by a reference that names its repository — `owner/repo#N`, or an issue URL with `/issues/N`, `/-/issues/N` or `/-/work_items/N` — recognized by `ParseQualifiedClosingReferences`. It counts only when it points to the run's tracker: the loaded issue's URL has the same repository path and number, and for a URL the same host.
- `https://github.com/owner/repo/issues/N` — full GitHub issue URL (HTTP or HTTPS, optional `www.` prefix) — recognized by `ParseIssueUrls`, with or without a keyword, whatever the repository
- Standalone `#N` and bare `GH-N` references, and `owner/repo#N` without a closing keyword, are not recognized, to avoid false positives on markdown prose.

Conflict rework (`IssueReworkService`) reads the same repository-naming forms from the PR description, in addition to the references the repository provider extracts.

#### How Context is Provided

When linked issues are found:
1. Issue details (title, body) are fetched at dispatch time (orchestrator-side)
2. Pre-fetched issue context is included in the job assignment message
3. The agent writes each linked issue as `.agent/linked-issue-{id}.md` in the workspace
4. The review agent reads these files alongside the PR diff for requirements-aware review

When no linked issue is found, the review proceeds normally using PR metadata (title, description) as context. This is non-blocking — reviews work with or without linked issue context.

#### Multiple Issues

When multiple issue references are found, ALL are retrieved and written as separate files. The review agent infers which issue(s) are most relevant based on the PR title, description, and diff. At most 5 issues are linked per dispatch, from at most 15 looked-up numbers (both caps apply to the combined set of keyword, repository-naming and URL references); a number that links nothing, such as a reference to a foreign repository, does not count toward the 5. Closing references are fetched first and listed first: the first issue is the review's primary one.

#### Implementation Runs

Implementation runs get the same kind of context, fetched at dispatch by `FetchIssueRunLinkedIssueContextsAsync` in `DispatchOrchestrationService`: first the issue's native parent (`IIssueProvider.GetParentIssueAsync`; on GitHub the issue it is a sub-issue of), then the issues its description mentions as `#N` or `GH-N`, in order of appearance (`IssueReferenceParser.ParseMentionedIssueNumbersInOrder`). The issue itself is skipped, and `owner/repo#N` and full issue URLs are not followed. At most 5 issues are included, the parent counted; a failed lookup is skipped and counted, and a failure to collect them at all does not stop the dispatch. The agent writes them in `WriteLinkedIssueContextStep` with `LinkedIssueFileWriter`, the same writer the review pipeline uses. The analysis and implementation prompts point at them as optional context, and the acceptance-criteria check of an implementation run evaluates only the run's own issue.

#### Observability

| Metric | Description | Tags |
|--------|-------------|------|
| `pipeline.dispatch.linked_issues_resolved` | Issues successfully fetched per dispatch, emitted after the fetch loop | `source=closing_keyword\|issue_url\|parent\|issue_body` |
| `pipeline.dispatch.linked_issue_fetch_failed` | Non-fatal `GetIssueAsync` failures per issue number | (none) |

`source` values are a closed set defined in `PipelineTelemetry.LinkedIssueSource`: `closing_keyword` for issues found via closing-keyword forms, `issue_url` for issues found via GitHub issue URLs, `parent` for an implementation run's native parent issue, `issue_body` for issues mentioned in an implementation run's issue description. Only emitted when count > 0 for a given source.

### Review Findings Format

Review findings are posted as a PR review comment with the following structure:

```markdown
<!-- agent:pr-review -->
## 🤖 Automated Code Review

**Changes**: [AI-generated change summary, when there is one]

**Review verdict**: [AI-generated verdict, when there is one]

**Review Agents**: Correctness, Security

| Severity | Count |
|----------|-------|
| [CRITICAL] | 2 |
| [WARNING] | 5 |
| [SUGGESTION] | 3 |

<details>
<summary>Correctness</summary>

[Agent findings here]

</details>

<details>
<summary>Security</summary>

[Agent findings here]

</details>

### 📋 Acceptance Criteria Compliance

[Table of the acceptance criteria, when the check ran]

[Notice about the inline comments: how many were posted, that they could not be posted, or that a follow-up was skipped]

[Footer with the model and the cost]
```

The `<!-- agent:pr-review -->` marker identifies the pipeline's earlier reviews. On a re-review the pipeline dismisses the previous review (providers with inline review comments) or collapses it into a "Superseded by newer review" details block, then posts the new review.

When no issues are found, the review body states: "✅ No issues found."

When no reviewer configuration matches the repository labels, a comment is posted indicating no applicable reviewers were found, and the run completes with `agent:state:done`.

### Error Handling (Review Runs)

Review runs follow the same error handling principles as implementation runs:

- **Clone failure** — immediate fail, label set to `agent:state:error`
- **Checkout failure** — immediate fail, label set to `agent:state:error`
- **Brain sync failure** — non-fatal, review continues without brain context
- **Review agent failure or timeout** (each agent runs with `AgentTimeout`) — that agent's findings are missing and the review continues with the others; when every review agent failed, the run fails, the label is set to `agent:state:error` and no review is posted
- **Posting failure** — when the inline comments cannot be posted, the review is posted without them; when that fails too, the run fails (`InfrastructureFailure`) and the label is set to `agent:state:error`, so the PR does not read as reviewed
- **Cancellation** — label set to `agent:state:cancelled`


---

## Epic Decomposition Pipeline

The epic decomposition pipeline is a three-phase workflow that transforms high-level epics (GitHub issues labeled `agent:epic`) into implementation-ready sub-issues, and reviews the code against the epic's goals once all sub-issues are closed.

### Project Context in Decomposition

When a project has an `EpicIssueProviderId` configured, epics from that provider are project epics and are decomposed with **cross-repository routing**. Sub-issues can specify a `targetRepository` to route creation to a different template's issue provider, and the other project repositories are cloned into the workspace. Epics in a template's own tracker are repo epics: their sub-issues stay in that tracker. Both kinds are dispatched in the same decomposition priority tier, and each run is bound to the tracker its epic lives in.

See [Epic Decomposition — Epic Scope](epic-decomposition.md#epic-scope-repo-epics-and-project-epics) and [Projects — Multi-Repo](projects.md#use-case-multi-repo-cross-repo-decomposition) for the full workflow and configuration details.

### Overview

```mermaid
flowchart TD
    A[PipelineLoopService] -->|Poll cycle| B{Template DecompositionEnabled?}
    B -->|Yes| C[ListOpenIssuesAsync]
    B -->|No| D[Skip decomposition polling]
    C --> E{Epics found?}
    E -->|Yes| F[Filter: skip in-progress, error, done]
    F --> G{Label type?}
    G -->|agent:epic| H[Dispatch Phase 1]
    G -->|agent:epic-approved| I[Dispatch Phase 2]
    G -->|agent:state:epic, all sub-issues closed| P3[Dispatch Phase 3]
    H --> J[Agent picks up job]
    I --> J
    P3 --> J
    J --> K{Phase routing}
    K -->|Phase 1| L[Analysis Pipeline]
    K -->|Phase 2| M[Creation Pipeline]
    K -->|Phase 3| N[Epic Review Pipeline]

    subgraph "Phase 1: Analysis"
        L --> P1S1[Clone + Brain sync]
        P1S1 --> P1S2[Download open issues]
        P1S2 --> P1S3[Agent explores + generates plan]
        P1S3 --> P1S4[Adversarial review]
        P1S4 --> P1S5[Post plan comment]
    end

    subgraph "Phase 2: Creation"
        M --> P2S1[Clone + Brain sync]
        P2S1 --> P2S1b[Download open issues]
        P2S1b --> P2S2[Agent generates sub-issues]
        P2S2 --> P2S3[Create issues on tracker]
        P2S3 --> P2S4[Post summary comment → Label: agent:state:epic]
    end

    subgraph "Phase 3: Epic Review"
        N --> P3S1[Clone + Brain sync]
        P3S1 --> P3S2[Write sub-issues of the epic]
        P3S2 --> P3S3[Agent compares goals with code]
        P3S3 --> P3S4[Adversarial check]
        P3S4 --> P3S5[Post review comment → agent:state:done or agent:state:review]
    end
```

### Label State Machine

```mermaid
stateDiagram-v2
    [*] --> AgentEpic : User labels issue
    AgentEpic --> AgentInProgress : Phase 1 dispatched
    AgentInProgress --> AgentReview : Phase 1 success
    AgentInProgress --> AgentError : Phase 1 failure
    AgentInProgress --> AgentCancelled : User cancels the run
    AgentInProgress --> AgentEpic : credential paused, no same-image fallback (Phase 1, automatic requeue)
    AgentInProgress --> AgentEpicApproved : credential paused, no same-image fallback (Phase 2, automatic requeue)
    AgentReview --> AgentEpic : User requests re-analysis
    AgentReview --> AgentEpicApproved : User approves plan
    AgentEpicApproved --> AgentInProgress : Phase 2 dispatched
    AgentInProgress --> AgentEpicInProgress : Phase 2 success
    AgentEpicInProgress --> AgentInProgress : Every sub-issue closed, Phase 3 dispatched
    AgentInProgress --> AgentDone : Phase 3 success, all goals met
    AgentInProgress --> AgentReview : Phase 3 success, goals not met
    AgentInProgress --> AgentEpicInProgress : credential paused, no same-image fallback (Phase 3, automatic requeue)
    AgentReview --> AgentEpicInProgress : User wants another review
    AgentError --> AgentEpic : User retries Phase 1
    AgentError --> AgentEpicApproved : User retries Phase 2
    AgentError --> AgentEpicInProgress : User retries Phase 3
```

| Label | Purpose |
|-------|---------|
| `agent:epic` | Triggers Phase 1 (analysis + plan generation) |
| `agent:state:review` | Plan or review posted, awaiting human approval |
| `agent:epic-approved` | Triggers Phase 2 (sub-issue creation) |
| `agent:state:epic` | Sub-issues are being built; when every one is closed, Phase 3 (epic review) is triggered |

### Phase 1: Analysis

| # | Step | Description |
|---|------|-------------|
| 1 | Clone + Brain sync | Clone repository, sync brain if configured |
| 2 | Download open issues | Fetch existing issues for deduplication context |
| 3 | Agent analysis | Agent explores codebase, generates decomposition plan |
| 4 | Adversarial review | Validates plan quality, triggers refinement if needed |
| 5 | Post plan | Post/update plan comment on epic, swap label to `agent:state:review` |

Pipeline steps: `CloningRepository` → (`RunningEnvironmentSetup`) → (`SyncingBrainRepoPreRun`) → `DownloadingOpenIssues` → `ExploringCodebase` → `GeneratingPlan` → `ReviewingPlan` → `PostingPlan`. Steps in parentheses run only when configured.

### Phase 2: Creation

| # | Step | Description |
|---|------|-------------|
| 1 | Clone + Brain sync | Clone repository, sync brain if configured |
| 2 | Download open issues | Fetch existing and recently closed issues for deduplication context |
| 3 | Agent generation | Agent produces sub-issue JSON files |
| 4 | Create issues | Parse JSON, resolve dependencies, create issues sequentially |
| 5 | Post summary | Post summary comment listing created/failed issues, swap label |

Pipeline steps: `CloningRepository` → (`RunningEnvironmentSetup`) → (`SyncingBrainRepoPreRun`) → `DownloadingOpenIssues` → `GeneratingSubIssues` → `CreatingIssues` → `PostingSummary`.

### Configuration

| Property | Type | Default | Description |
|----------|------|---------|-------------|
| `DecompositionEnabled` | `bool` | `false` | Enable decomposition polling for this template |
| `MaxDecompositionSubIssues` | `int` | `10` | Maximum sub-issues per epic (range: 1–20) |
| `MaxDecompositionSubIssueFiles` | `int` | `12` | Maximum files a single sub-issue may create or modify (range: 1–30) |
| `MaxConcurrentDecompositions` | `int` | `2` | Maximum simultaneous decomposition runs |
| `MaxOpenIssuesForContext` | `int` | `50` | Issues downloaded for deduplication context (decomposition runs give about a quarter to recently closed issues) |

Decomposition has no timeout of its own: each agent call, including the adversarial review, runs with `AgentTimeout`, like every other agent call.

### Partial Failure Handling

| Scenario | Behavior |
|----------|----------|
| Phase 1 agent error/timeout | Label → `agent:state:error` |
| Phase 2 individual sub-issue creation failure | Transient errors: up to 3 attempts. After that, and at once for any other error, skip and continue |
| Phase 2 creation timeout (5 min) | Mark remaining as failed, proceed to summary |
| Phase 2 all creations failed | Label → `agent:state:error`, summary lists failures |
| Phase 2 partial success | Label → `agent:state:epic`, summary lists successes and failures |

### Phase 3: Epic Review

When every linked sub-issue of an epic carrying `agent:state:epic` is closed, the epics are dispatched for review. An epic without linked sub-issues never starts, and a failed sub-issue read waits for the next poll without dropping other candidates.

| # | Step | Description |
|---|------|-------------|
| 1 | Clone + Brain sync | Clone repository, sync brain if configured |
| 2 | Download open issues | Fetch existing issues for context |
| 3 | Write epic parts | Write the epic's linked sub-issues and their index |
| 4 | Review | Agent compares the merged code with the epic's goals |
| 5 | Adversarial check | Independent check of the review result |
| 6 | Post review | Post the review comment and swap the label to `agent:state:done` (all goals met) or `agent:state:review` |

Pipeline steps: `CloningRepository` → (`RunningEnvironmentSetup`) → (`SyncingBrainRepoPreRun`) → `DownloadingOpenIssues` → `WritingEpicParts` → `ReviewingEpic` → `CheckingEpicReview` → `PostingEpicReview`.

Already-created sub-issues are never rolled back.

### Re-run Support

To re-run Phase 1 after providing feedback:

1. Post a comment on the epic with your feedback
2. Remove `agent:state:review` and add `agent:epic`
3. The pipeline picks up the epic on the next poll cycle
4. The agent receives the full comment thread (including previous plan + your feedback) as context
5. The current plan comment is updated (not duplicated) with the revised plan, unless it is an epic review's comment, in which case a new plan comment is posted

### Error Recovery

| Error State | Recovery Action |
|-------------|----------------|
| Phase 1 failed (`agent:state:error`) | Remove `agent:state:error`, add `agent:epic` → re-runs Phase 1 |
| Phase 2 failed (`agent:state:error`) | Remove `agent:state:error`, add `agent:epic-approved` → re-runs Phase 2 |
| Phase 2 failed (`agent:state:error`) | Remove `agent:state:error`, add `agent:epic` → re-runs from Phase 1 |
| Phase 3 failed (`agent:state:error`) | Remove `agent:state:error`, add `agent:state:epic` → re-runs Phase 3 |


## Triage Pipeline

A `Triage` run investigates a problem report and reports a root cause analysis with issue drafts; people create the issues in the app. See [Triage](triage.md) for the user-facing flow.

### Step Sequence

```
Created → CloningRepository (executor + read-only project repositories) → RunningEnvironmentSetup → SyncingBrainRepoPreRun
  → DownloadingOpenIssues (issue-context.md, triage-context.md, open and recently closed issues of every project tracker; text by unverified authors is marked, or left out when no person accepted it)
  → Investigating → ReviewingRca (when TriageReviewEnabled) → ReportingRca → Completed
```

- `Investigating` runs the agent (phase `triage`), reads `.agent/triage-result.json` and fails the run on a missing or unknown verdict or a file over 100 KB.
- `ReviewingRca` runs the adversarial review (phase `triage_review`) and, on CRITICAL or WARNING findings, a refinement pass (phase `triage_refinement`); a broken refined result keeps the first one. Deterministic validation runs after it.
- `ReportingRca` sends the result to the API with the `ReportTriageResult` hub method (critical). For a label triage it then posts or updates the RCA comment (critical) and sets `agent:state:review` (best effort). An operator triage (identifier `triage:{id}`, tracker `triage`) has no issue: every tracker operation is skipped.

### Labels and Errors

| Situation | Label |
|---|---|
| Result reported (any verdict) | `agent:state:review` |
| Run failed | `agent:state:error` — re-run by setting `agent:triage`, or from the app |
| Run cancelled | `agent:state:cancelled` — re-run by setting `agent:triage`, or from the app |
| Dispatch failed | back to `agent:triage` (never `agent:next`) |
| Credential paused (quota used up or login rejected) | back to `agent:triage`; the attempt is queued again and waits for the credential or runs on the row's fallback; with a fallback on the same job template (Claude Code, or OpenCode with the same Base URL) the run continues instead |
| Issues created in the app | `agent:state:done` |
| Dismissed in the app | `agent:state:wont-do` |

A triage run cannot create issues through the hub (`RequestCreateIssue`, `RequestCreateIssueForProvider`); it may list the open and closed issues of every enabled tracker of its project.
