# Pipeline Configuration

Pipeline behavior is configured in the web UI (Settings page) and stored in PostgreSQL. Deployment details (images, replicas, chat pods, age-based retention) come from the Helm chart instead.

See also: [Pipeline Orchestration](pipeline-orchestration.md) for how these settings affect the state machine, [Agent Routing](agent-routing.md) for agent profiles, routing and per-stack quality gate and reviewer configuration, and [Projects](projects.md) for per-project settings inheritance.

## Where Settings Live

Each setting has one home:

| Scope | What it holds | Where to edit it |
|-------|---------------|------------------|
| Global settings | Every setting in the [reference](#settings-reference) below: the pipeline's policy defaults, and the loop, retention and delivery settings | Settings → Pipeline defaults, and Settings → System for the loop, issue images, retention and delivery (the model update timeout is under Settings → Agents → Routing → Model lists) |
| Project | Overrides of the settings marked **Project** in the reference, plus secrets, steering and MCP servers | Settings → Projects → (project) |
| Pipeline job template | The issue tracker and repository it binds, brain and CI providers, the workflow switches (implementation, review, decomposition, triage, housekeeping), `BrainReadOnly`, the housekeeping limit, and the repository's stack labels, agent routing rows, secrets, setup steps, steering and commit blacklist | Pipelines page |
| Connection | A repository, issue tracker, CI or brain: type, address, credentials, for a repository or brain the base branch, and the project that owns it. Without an owner it is global (see [Connections of a Project](projects.md#connections-of-a-project)) | Settings → Connections; for a project's own connections also its Pipelines tab |
| Agents | Agent profiles (job template, tool settings, MCP servers), the global routing table (profile, model and effort per task type, with optional light and fallback fields behind the Routing page's Light models and Fallback routes switches), the UI agent limits (see [Agent Capacity](#agent-capacity)) and the pause of each agent credential (see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses)) | Settings → Agents (the limits under Capacity, the pauses under Credentials; global operators also pause and resume from Fleet) |
| Quality catalogs | Quality gate configs and reviewer configs, each chosen by the repository's stack labels | Settings → Quality |
| Notifications | The global message templates (key-value entry `notification-templates`); project destinations and template overrides are part of the project; global destinations are Helm values | Settings → System → Notifications; the project page → Notifications; Helm `notifications.destinations` (see [Notifications](notifications.md)) |
| Deployment | Images, concurrency ceilings per job template and in total, chat pod lifetimes, age-based retention | Helm `values.yaml` and environment variables |

How the layers combine:

- A project override replaces the global value; an empty override inherits it. `codeReview` is merged field by field.
- A template can turn `BrainReadOnly` on, never off.
- Secrets merge by name, and the repository's win over the project's. MCP servers merge by name, and the project's win over the agent profile's. Project and repository steering are both written. The repository's stack labels, routing rows, secrets, setup steps and steering are read from the pipeline job template.
- A repository's blacklist (set on the pipeline job template) replaces the global or project blacklist. `.agent` and `.brain` are always excluded.
- A repository's routing row for a task type replaces the global row for it (see [Agent Routing — Resolution Order](agent-routing.md#resolution-order)). Every quality gate config and reviewer config whose labels match the repository's stack labels applies.

A setting that applies to a whole product is set once on its project. Reviewers and quality gates are chosen by the repository's stack labels (see [Agent Routing](agent-routing.md#stack-labels-quality-gates-and-reviewers)); a project can add its own reviewer, the [project review](pr-review.md#project-review).

### Limits

Every number and duration has a range, listed in the reference. Saving global settings, a project or an import with a value outside its range is refused with a message that names the setting. A project override stored outside its range (saved before this check existed) is skipped when the configuration is resolved: that setting keeps the global value, the project's other overrides still apply, and the log gets a warning.

<!-- settings-reference:start -->
## Settings Reference

Settings are listed by their page: General to Prompts are under Settings → Pipeline defaults, Pipeline Loop, Issue Images and Retention & Delivery under Settings → System. The **Project** column marks the settings a project can override. Durations are written as `[d.]hh:mm:ss`.

### General

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `maxRetries` | 3 | 0–10 | ✓ | Max retry attempts when quality gates fail. The retries end earlier when the fix agent changed nothing twice in a row |
| `agentTimeout` | 00:30:00 | 1 min–1 day | ✓ | Limit for each agent call, in every run type including decomposition. Also the job deadline: Kubernetes stops the job after this value plus 60 seconds. The minimum is the reconciliation canary minimum |
| `maxInfrastructureRetries` | 5 | 0–10 | ✓ | Max retries for transient infrastructure failures; they don't consume the quality gate retry budget |
| `housekeepingConcurrencyLimit` | 1 | 1–20 | | Max PRs per repository in the "update triggered, CI running" state. A template can override it (see [Housekeeping](#housekeeping)) |
| `housekeepingBranchCleanupIntervalMinutes` | 60 | 0–10080 | | How often stale agent branch cleanup runs per repository; 0 runs every poll cycle |
| `housekeepingTriggerCooldownMinutes` | 25 | 1–1440 | | Minimum minutes between branch-update triggers for the same PR |
| `maxAnalysisRetries` | 2 | 0–10 | ✓ | Max retry attempts for the analysis phase (assessment file missing, malformed JSON, or analysis too short) |
| `analysisCommitThreshold` | 30 | 0–1000 | ✓ | Commits on the default branch since the last analysis that trigger a fresh analysis; 0 turns this off |
| `stallWarningInterval` | 00:02:00 | 30 s–1 h | ✓ | Time without agent output before a stall warning is logged |
| `stallPollInterval` | 00:00:30 | 5 s–2 min | | How often to check for agent silence |
| `feedbackTimeoutSeconds` | 60 | 10–600 | ✓ | Limit for the agent call that collects feedback after the PR is opened or after the retries are used up |
| `baselineHealthCheckEnabled` | true | | ✓ | Run a baseline health check (build + tests) after branch creation, next to the analysis and before code generation; flags broken base branches early |
| `blacklistedPaths` | .agent, .brain | | ✓ | Paths excluded from agent commits; the pipeline job template's list replaces it |

### External CI

External CI runs when a Pipeline/CI provider is set on the pipeline job template.

On GitLab, pipelines of the branch and of its merge request are read, merged results pipelines included.

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `externalCiTimeout` | 00:15:00 | 1 min–1 day | ✓ | Max wait for external CI to complete |
| `externalCiPollInterval` | 00:00:30 | 5 s–5 min | ✓ | How often CI status is polled |
| `ciNotStartedTimeout` | 00:10:00 | 1–30 min | ✓ | How long to wait for CI runs to appear before re-pushing, instead of waiting out `externalCiTimeout` |
| `ciNotStartedMaxRetries` | 15 | 0–20 | ✓ | Max re-pushes when CI never starts; each pushes an empty commit |
| `ciCancelledMoveMaxRetries` | 3 | 0–10 | ✓ | Re-polls when CI is cancelled because the branch moved to a new commit, instead of counting a failed gate. The whole wait stays within `externalCiTimeout` |

### Code Review

Implementation runs review their changes before the pull request is opened. PR review runs review a pull request once and never change code. Which reviewers run is set per repository stack label in [Reviewer Configs](agent-routing.md#reviewer-configurations), plus the project's reviewer when its [project review](pr-review.md#project-review) is on; whether a repository's pull requests are reviewed is the pipeline job template's Review switch.

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `codeReview.maxIterations` | 2 | 0–5 | ✓ | Review → fix cycles in implementation runs; 0 turns their review step off. PR reviews are not affected. The review of fixes before the PR is off with it. |
| `codeReview.fixPrompt` | *(empty)* | | ✓ | When set, implementation-run review splits into find-then-fix: this prompt runs only if `[CRITICAL]` findings exist. Empty = single pass |
| `codeReview.inlineComments.enabled` | true | | ✓ | PR reviews post findings as comments on the changed lines, in addition to the review summary |
| `codeReview.inlineComments.severityThreshold` | `Warning` | | ✓ | Minimum severity for inline comments; the other findings appear only in the summary |
| `codeReview.inlineComments.maxInlineComments` | 15 | 1–50 | ✓ | Max inline comments per review; the rest appear only in the summary |
| `codeReview.inlineComments.orderBySeverity` | true | | ✓ | Choose inline comments by severity (Critical → Warning → Suggestion) when there are more than the limit |
| `codeReview.inlineComments.maxRetries` | 1 | 0–5 | ✓ | Re-asks when a reviewer's output lacks file:line references; each is one more LLM call per reviewer |
| `acceptanceCriteriaEnabled` | true | | ✓ | Acceptance criteria check, next to the reviewers when they run in parallel and after them otherwise, reporting criterion by criterion |
| `acceptanceCriteriaPrompt` | *(built in)* | | | Prompt for the acceptance criteria check |

### Decomposition

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `maxDecompositionSubIssues` | 10 | 1–20 | ✓ | Max sub-issues the decomposition agent may propose per epic |
| `maxDecompositionSubIssueFiles` | 12 | 1–30 | ✓ | Max files one sub-issue may create or modify, to keep each within one agent's capacity |
| `maxConcurrentDecompositions` | 2 | 1–10 | | Max decomposition runs at the same time, across all projects |
| `maxOpenIssuesForContext` | 50 | 1–200 | ✓ | Max open issues downloaded as de-duplication context |

### Consolidation

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `maxRefactoringProposals` | 3 | 1–10 | ✓ | Max refactoring proposals per scan; caps both the prompt and the issues created |
| `refactoringReviewEnabled` | true | | ✓ | Discriminator review of refactoring proposals before issues are created |
| `brainConsolidationReviewEnabled` | true | | ✓ | Discriminator review of brain consolidation changes before they are committed |
| `hotspotAnalysisLookback` | 90.00:00:00 | 7–365 days | | Window of commits counted by the hotspot analysis of refactoring scans |
| `refactoringOutcomeLookback` | 90.00:00:00 | 7–365 days | | Window of closed refactoring issues used as feedback |
| `autoBrainConsolidationAfterRuns` | 0 | 0–100 | | Start brain consolidation once this many runs have pushed an inbox file to the brain since its last consolidation. 0 = off |
| `autoRefactoringScanAfterClosedIssues` | 0 | 0–100 | | Start a refactoring scan of a template once this many issues it did not create were closed since its last scan. Automatic scans never add agent:next. 0 = off |
| `brainReadOnly` | false | | ✓ | Runs read the brain but never write to it, and brain consolidation does not run. A project or template can also turn it on (see [Brain Consolidation](feedback-and-consolidation.md#brain-consolidation-per-brain)) |
| `brainPushMaxRetries` | 3 | 0–10 | | Attempts to push brain changes, by runs and by brain consolidation |

### Triage

See [Triage](triage.md). Whether the loop picks up `agent:triage` issues is a template switch (`TriageEnabled`), not a setting.

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `triageReviewEnabled` | true | | ✓ | Discriminator review of a triage's root cause analysis and drafts before the result is reported |
| `triageRetentionDays` | 30 | 1–365 | | Days a triage is kept after its last change; created issues and tracker comments are not affected |

### Prompts

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `analysisPrompt` | *(built in)* | | ✓ | Prompt for the analysis phase |
| `implementationPrompt` | *(built in)* | | ✓ | Prompt for the implementation phase |
| `analysisReviewEnabled` | true | | ✓ | Adversarial analysis review: a second agent reviews the analysis in an isolated session and feeds its findings back before implementation begins |
| `analysisReviewPrompt` | *(built in)* | | ✓ | Prompt for the analysis reviewer |
| `analysisRefinementPrompt` | *(built in)* | | ✓ | Prompt that asks the analysis agent to refine the analysis from the review |

### Pipeline Loop

The pipeline loop polls for `agent:next` issues and PRs, `agent:rework` PRs, `agent:epic` and `agent:epic-approved` epics and `agent:triage` issues, as far as each template's switches allow, and dispatches them. Start and stop it with the loop controls on the Pipelines page. See also: [Issue Workflows — Closed-Loop Mode](github-issue-workflows.md#closed-loop-mode).

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `closedLoopPollInterval` | 00:01:00 | 10 s–10 min | | How often the loop checks for new work when idle |
| `closedLoopMaxRunsPerCycle` | 0 | 0–1000 | | Max dispatches per cycle; 0 = unlimited |
| `minIssueSlots` | 1 | 0–100 | | Slots per cycle held back for implementation issues when PRs and other higher-priority work would take them all. Applies when `closedLoopMaxRunsPerCycle` is 0 or at least 2; 0 = strict priority |
| `dispatchOrder` | Triage, Review, Decomposition, Implementation, Consolidation | | | Order in which work goes to agents, first type first, for all projects. Within a type, higher priority weight goes first, then the oldest. A stored list missing a type gets it appended in default order |
| `closedLoopMaxPagesToFetch` | 10 | 1–100 | | Max pages of issues fetched per poll (100 issues per page) |
| `closedLoopMaxConsecutivePollFailures` | 5 | 1–50 | | Consecutive poll failures before the circuit breaker pauses the loop |
| `closedLoopCircuitBreakerCooldown` | 00:05:00 | 30 s–1 h | | Pause before the circuit breaker resumes polling |
| `orphanedLabelSweepIntervalMinutes` | 30 | 5–1440 | | Minutes between sweeps for issues stuck with an agent label and no active run. Read when the Scheduler starts; restart the Scheduler to apply a change. |
| `queueSweepEnabled` | true | | | After each dispatch pass, cancel Pending work items whose issue or PR is no longer eligible (closed, label removed, or terminal). Work queued by hand (dispatch drawers, Work backlog, re-dispatch) is never cancelled by the sweep; remove it on the Work page. |

### Issue Images

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `enableIssueImageExtraction` | true | | | Download images from issue and PR bodies and give them to the agent |
| `enableNativeImageParts` | true | | | Send downloaded images to the agent as images; when off, the prompt still references the downloaded files |
| `maxIssueImages` | 10 | 0–50 | | Max images per issue or PR |
| `maxImageSizeBytes` | 5242880 | 1–50 MB | | Larger images are skipped (default 5 MB) |
| `maxTotalImageSizeBytes` | 20971520 | 1–200 MB | | Download stops once one issue's images reach this size (default 20 MB) |
| `totalImageDownloadTimeoutSeconds` | 60 | 5–600 | | Time budget for downloading one issue's images |

### Retention & Delivery

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `pipelineRunRetentionCount` | -1 | -1–1000000 | | Completed pipeline runs kept per project by the hourly retention sweep; 0 or -1 keeps all (see [Database Maintenance](#database-maintenance)) |
| `workItemRetentionCount` | -1 | -1–1000000 | | Finished work items kept per project; 0 or -1 keeps all |
| `feedbackCommentOutboxMaxAttempts` | 5 | 1–100 | | Attempts to post a run's feedback comment before giving up on it |

### Routing

Edited under Settings → Agents → Routing, on the Model lists card ([Model Lists](agent-routing.md#model-lists)).

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `modelFetchTimeoutSeconds` | 120 | 30–600 | | How long a model list update waits for its model-fetch Kubernetes Job (`caa-models-*`) to connect; the API waits at most 200 s whatever the value. Increase where image pulls or pod scheduling are slow |

<!-- settings-reference:end -->

### Internal Fields

The stored configuration has five fields that are not settings, and no page offers them:

- `closedLoopAutoStart` records whether the loop should run; Start and Stop set it, and the Scheduler leader starts or stops the loop to match.
- `loopResumeRequestedAt` records when a user last asked the loop to resume after its circuit breaker opened; Resume sets it.
- `pipelineInjectedPaths` is filled in at runtime from the agent provider.
- `transientRetryDelay` is the wait after a short provider rate limit or an overload (30 seconds); tests set it to zero. A used-up quota is not retried: the credential is paused and the work queued again (see below).
- `workspaceBaseDirectory` is where agents create run workspaces: `./workspaces`, which is `/app/workspaces` in the agent images.

### Removed Settings

These settings had no effect and were removed: `issuePageSize`, `lastUsedProviderIds`, `failedWorkspaceRetentionDays`, `agentDisconnectGracePeriod`, `agentBusyProgressTimeout`, `heartbeatSweepIntervalSeconds`, `heartbeatTimeoutSeconds`, `outputBufferCapacity`, `outputLinesCapacity`, `chatHistoryCapacity`, `qualityGateHistoryCapacity`, `retryErrorsCapacity`, `closedLoopMaxBackoffInterval`, `dbRetentionSweepInterval`, `imageDownloadTimeoutSeconds`, `maxConsolidationDispatchRetries` and `codeReview.reviewIsolation`, as well as the agent provider's timeout. Stored configurations and exports that still contain them load normally, and the values are ignored.

`defaultRequiredAgentLabels` was removed with agent routing (spec 053): labels no longer pick agents, and a repository without stack labels gets only the quality gate and reviewer configs without match labels. The configuration move wrote the routes it produced down as routing rows; a configuration or export that still contains it loads normally.

## Agent Capacity

Edited under Settings → Agents → Capacity (global admin). These limits are not part of the pipeline configuration: they are stored in one key-value entry, `agent-capacity`, and are part of the config export and import (bundle field `agentCapacity`).

| Setting | Default | Range | Project | Description |
|---------|---------|-------|---------|-------------|
| `maxConcurrentAgents` | 0 | 0–100 | | Max agents running at once, all job templates together; 0 or empty = no UI limit |
| `maxConcurrentByJobTemplate` | (none) | 0–100 per entry | | Max agents running at once per job template, by template key (for example `dotnet,kiro`); 0 or empty = no UI limit for that template |

How the limits work:

- The Helm chart sets the ceilings: `jobTemplates[].maxConcurrent` per template and `workDistribution.maxConcurrentAgents` for all agents (see [Deployment — Agent Capacity Limits](deployment.md#agent-capacity-limits)). The page shows them next to the UI values, read-only.
- The lowest limit that is set applies. A UI value above the Helm value is saved, but Helm applies; the page shows "capped by the Helm chart at N".
- Running agents are counted from the cluster: every agent Job that has not ended, runs and chats. The page shows them per template ("3 runs · 1 chat"); Refresh reloads them.
- Chats count toward every limit, but only Helm limits refuse a chat. A UI limit only holds pipeline work.
- A change applies at the next dispatch, without a restart. Lowering a limit does not stop running agents; new ones wait until fewer run.
- The page lists only the deployed job templates, and saving writes their values only. An imported limit for a template that is not deployed is kept and ignored.
- Work that waits for a limit shows it on the Work page (Waiting column: "All agents busy"). A template whose credential is paused is marked on the page; its work waits for the credential whatever the limit, unless its row has an available [fallback](agent-routing.md#fallback-routes); work on a fallback counts toward the fallback's job template (see [Credentials and Pauses](agent-routing.md#credentials-and-pauses)).

## Usage Thresholds

Edited under Settings → Agents → Credentials (global admin). They pause the Claude subscription when its usage reaches
them, until the window resets (see [Usage thresholds](agent-routing.md#usage-thresholds-claude-subscription)). Stored
in one key-value entry, `agent-credential-usage-thresholds`, and part of the config export and import (bundle field
`usageThresholds`); a bundle without them leaves the defaults.

| Setting | Default | Range | Description |
|---------|---------|-------|-------------|
| `fiveHourPercent` | 75 | 0–100 | Percent of the 5-hour window at which new work waits or takes its row's fallback; 0 = off |
| `sevenDayPercent` | 90 | 0–100 | Percent of the 7-day window, and of the per-model weekly windows, at which new work waits or takes its row's fallback; 0 = off |

## Notification Templates

Edited under Settings → System → Notifications (global admin). The global overrides are stored in one key-value entry,
`notification-templates`, and are part of the config export and import (bundle field `notificationTemplates`). For each
event a template has a title (1–200 characters) and a text (up to 2000 characters) with `{{placeholders}}` from a fixed
list per event. For a project's own destinations a project template overrides the global one; global destinations
always use the global template, else the built-in default. "Reset to default" removes an override. See
[Notifications](notifications.md) for the full list of events and placeholders.

## Chat Pod Lifecycle

These settings control the lifetime of ephemeral chat session pods. Pod dispatch is handled by `ChatJobDispatcher`; the per-session idle-kill loop and K8s job polling run in `ChatSessionWatcher`; cross-replica heartbeat storage uses `ChatHeartbeatTracker` (only when Redis is configured). Settings map to `workDistribution.dispatch.*` in `values.yaml` and are bound via `WorkDistribution:Dispatch:*` environment variables on the Pipeline API and Job Controller.

| values.yaml key / env var | Default | Description |
|---------------------------|---------|-------------|
| `workDistribution.dispatch.chatJobMaxDurationSeconds` | 7200 | Maximum lifetime (seconds) of a **chat session** K8s Job pod. Sets `activeDeadlineSeconds` on the chat pod spec — the pod is forcibly terminated by Kubernetes when this deadline passes. Minimum: 60s. **Note:** this setting does NOT apply to work-item agent jobs or consolidation jobs; those derive their `activeDeadlineSeconds` from `agentTimeout` (per-project overridable, default 30 min). See [General](#general). |
| `workDistribution.dispatch.chatPodConnectTimeoutSeconds` | 120 | Maximum time (seconds) the dispatcher waits for a chat pod to connect to the hub after the Job is created before aborting and returning an error to the caller. Minimum: 5s. |
| `workDistribution.dispatch.chatTerminationGracePeriodSeconds` | 120 | `terminationGracePeriodSeconds` on the chat pod spec — time Kubernetes allows for graceful shutdown before SIGKILL. Minimum: 5s. |
| `workDistribution.dispatch.chatIdleTimeoutSeconds` | 90 | Seconds a chat pod may remain idle (no client keepalive heartbeat) before `ChatSessionWatcher` terminates it automatically. The Blazor UI sends a heartbeat while the chat window is open; closed or crashed windows are cleaned up within this window. Minimum: 10s. |

> **Note on `api.replicas`:** The `WorkDistribution:Dispatch:ChatReplicaCount` env var is automatically derived from `api.replicas` by the Helm chart — it is not a standalone `workDistribution.dispatch.*` key. When Redis is absent and `api.replicas > 1`, `ChatJobDispatcher` emits a startup warning that keepalive heartbeats may be silently lost on non-watcher replicas (since `ChatHeartbeatTracker` is only instantiated when Redis is configured).

## Quality Gate Settings

Quality gates are configured per-stack via Quality Gate Configurations (see [Agent Routing](agent-routing.md#quality-gate-configurations)). Each QGC has these fields:

| Field | Description |
|-------|-------------|
| `compilationCommand` / `compilationArguments` | Build command that must exit 0 |
| `testCommand` / `testArguments` | Test command that must have 0 failures |
| `processTimeoutSeconds` | Maximum execution time in seconds for quality gate processes (compilation, tests). Default: `600` (10 minutes). Processes exceeding this limit are killed (entire process tree) and the gate is reported as failed. |

### Provider Error Handling in the Retry Loop

The retry loop classifies agent failures into categories to distinguish provider-side transient errors from code-level problems. This affects how retry budget is consumed:

| Error Category | HTTP Status | Retry Budget Consumed? | Behavior |
|----------------|-------------|------------------------|----------|
| `ProviderRateLimit` | 429 | **No** | `RetryCount` is not incremented. The loop waits `TransientRetryDelay` (default: 30 seconds), then retries from the same position without spending a fix attempt. After 10 consecutive transient results the loop stops and the run ends with a draft PR; a normal fix attempt resets the count. |
| `ProviderOverload` | 503 | **No** | Same as `ProviderRateLimit` — waits `TransientRetryDelay`, no budget consumed. |
| `PermanentAuthFailure` | 401/403 | **No** | Loop aborts immediately — credentials cannot be fixed by retrying. The run ends **without** a draft PR; the credential is paused until resumed (see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses)). |
| `ProviderQuotaExhausted` | Claude Code `billing_error` or a usage limit, Kiro's monthly limit, OpenCode's quota error | **No** | Loop aborts immediately and the run ends without a draft PR. A code review, acceptance-criteria check or cleanup call that hits it ends the run the same way, before the PR is marked ready. The credential is paused and the work is queued again (see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses)). Top up the credit, wait for the reset, route the work to another profile, or give its route row a [fallback](agent-routing.md#fallback-routes). |
| `ProviderMisconfigured` | The agent CLI refused its own configuration before doing any work (Kiro, for example an unknown agent name) | **No** | Loop aborts immediately; the run ends with a draft PR as an infrastructure failure. Fix the agent profile's tool settings. |
| `None` (default) | — | **Yes** | Normal code-fix attempt: `RetryCount` incremented, QG re-run after fix. |
| `None`, but the answer is empty (exit code 0, no tokens, no output) | — | **No** | The loop asks again in a new session, without running the gates. After 3 empty answers in a row it stops and the run ends with a draft PR as an infrastructure failure. |

With **Fallback routes** on, a run whose route has a fallback on the same job template (Claude Code, or OpenCode with the same Base URL) does not end on `ProviderQuotaExhausted` or `PermanentAuthFailure`: the agent switches to the fallback in the running pod, repeats the refused call once and goes on, and the refused credential is paused. When the fallback refuses too, the run ends as the table says.

The tools recognize a used-up quota or a rejected login from their own error output: Claude Code from its `result` event (`billing_error`, usage limit, `authentication_failed`), OpenCode from its error event, Kiro only from an `error:` line of a call that failed, so tool output that quotes such a message pauses nothing. A Claude Code profile whose credential is missing from the agent Secret records a rejected login before any agent call. A Kiro credential PVC that is signed out (kiro-cli whoami says "not logged in") records a rejected login before any agent call, which pauses the Kiro credential. The provider's line, masked, is shown as the pause detail.

Before any phase sees a `ProviderRateLimit` or `ProviderOverload` result, the agent call retries it itself: it waits `TransientRetryDelay` and sends the call again, up to 10 times in a row without progress (an attempt that produced output resets the count), and at most 30 times per call, and a call that continues a session gets a note that its previous turn was cut off. This applies to every pipeline agent call (analysis, code generation, the retry loop, reviews, decomposition, triage, and the adversarial review and refinement of analysis, decomposition and triage), not to Agent Chat. Only when those retries are used up does the phase handle the failure as described above; analysis then ends the run as an infrastructure failure. Each retry shows as a "Model provider busy" output line. Refactoring scans and brain consolidation runs retry their agent calls the same way (without stall monitoring); when the retries are used up, the consolidation job fails as before. The run feedback call retries the same way, but only within its own `FeedbackTimeoutSeconds`; when that runs out, the run gets the fallback feedback as before.

> **Operator note:** A sustained 429/503 storm from the upstream LLM provider ends the retry loop after 10 consecutive transient results, and the run finishes with a draft PR. If the job's `agentTimeout` fires first, the timeout ends the run. If you see draft PRs with no code changes, check agent logs for repeated `ProviderRateLimit` or `ProviderOverload` classifications and investigate your LLM provider's rate limits or quota.

## Housekeeping

Housekeeping manages the agent's pull requests for pipeline job templates with `HousekeepingEnabled: true`. On each poll cycle it evaluates the open agent PRs (branch `feature/auto-*`, whatever label the issue carries): it triggers server-side branch updates for PRs that are behind base (fire-and-forget, within the concurrency limit), and re-queues conflicted PRs for rework by swapping the linked issue label back to `agent:next`. Human PRs with auto-merge enabled also get branch updates, after the pipeline's PRs and within the same concurrency limit, on GitHub only; they are never re-queued for rework (see [Pipeline Orchestration — Housekeeping](pipeline-orchestration.md#housekeeping)). It can also delete stale agent branches at an interval. The global settings are `housekeepingConcurrencyLimit`, `housekeepingBranchCleanupIntervalMinutes` and `housekeepingTriggerCooldownMinutes` (see [General](#general)).

Per-template controls (on `PipelineJobTemplate`):

| Field | Default | Description |
|-------|---------|-------------|
| `HousekeepingEnabled` | `false` | Master switch — enables PR mergeability polling and conflict rework for this template |
| `HousekeepingConcurrencyLimit` | `null` | Per-template override for the concurrency limit, within the global setting's range. When `null`, the global `housekeepingConcurrencyLimit` applies |
| `HousekeepingBranchCleanupEnabled` | `false` | When `true`, deletes remote agent branches that have no open PR and whose linked issue carries no active label |

## Pipeline Job Templates

Pipeline Job Templates define which provider combination to use when polling for issues. Each template links an issue provider, repository provider, and optional brain/CI providers. Multiple templates enable round-robin polling across repositories.

Templates are managed on the **Pipelines** page (route `/pipelines`; `/agent-coding` still works as an alias). The page calls them pipelines, and **Add pipeline** creates one: a single form for the repository, its issue tracker, CI, brain, stack labels and workflow switches, with new connections or existing ones (see [Adding a Repository](projects.md#adding-a-repository)). Project admins use the same form for their project. The table shows each template's resolved agent routes in one line.

Editing an existing template happens on its **repository page** at `/pipelines/{templateId}`, reachable by clicking the template name in the Pipelines table or "Edit pipeline" on the project's Pipelines tab. The repository page splits template configuration into two cards:

- **Binding card** (project admins and global admins): brain, brain read-only, CI provider, stack labels and enabled. A project admin can switch Enabled and Triage only when the project owns the repository and the tracker connection. The repository's agent routing rows (see [Agent Routing — Repository Rows](agent-routing.md#repository-rows)) are for global admins only; others see the resolved route per task type.
- **Behaviour card** (editable by project admins and global admins): name, workflow switches, housekeeping, steering instructions, setup steps, secrets (write-only), and commit blacklist.

Changes on the repository page apply from the next poll cycle. A template keeps its id, and with it its run and consolidation history. A template keeps its issue tracker and repository: to use another one, add a new repository. **Move to…** on the project's Pipelines tab (global admin) changes its project; the project connections it uses move with it. Templates can be added, edited, moved and removed while the loop runs.

| Field | Required | Description |
|-------|----------|-------------|
| Name | Yes | Display name for the template |
| Issue Provider | Yes | Which issue tracker to poll for `agent:next` issues. Fixed once the template is saved |
| Repository Provider | Yes | Which repository to clone and push changes to. Fixed once the template is saved |
| Brain | No | Brain repository for knowledge persistence. Shown in the Binding card |
| CI | No | External CI provider for pipeline status checks. Shown in the Binding card |
| ImplementationEnabled | No | Whether this template processes issues for implementation, and [PR rework](pr-review.md#pr-rework) on pull requests labelled `agent:rework` (default: true) |
| ReviewEnabled | No | Whether this template processes PRs for code review (default: true) |
| DecompositionEnabled | No | Whether this template processes epics for decomposition and epic review (default: false) |
| TriageEnabled | No | Whether the loop triages `agent:triage` issues of this template's tracker; the project's first triage-enabled template also runs those of the epic tracker (default: false). Operator triages from the Triage page don't need it. See [Triage](triage.md) |
| HousekeepingEnabled | No | Whether this template manages open agent PRs for branch updates, conflict rework and stale branch cleanup (default: false) |
| BrainReadOnly | No | When `true`, forces brain read-only mode for this template regardless of global and project-level settings: its runs do not write to the brain, and brain consolidation does not run from it. Shown in the Binding card alongside the brain provider. **One-directional override** — can only be set to `true`; a template cannot re-enable brain writes if the project has disabled them. Default: `false`. |

## Allowed Servers

Project admins can connect to `https://api.github.com` and `https://gitlab.com`. Further servers, such as a self-hosted GitLab or GitHub Enterprise, are listed by the operator in the Helm values:

```yaml
connections:
  allowedServers:
    - gitlab.example.com
    - github.example.com:8443   # host:port when the port is not 443
```

- The host, and the port if there is one, must match exactly. There are no wildcards, and an entry with a scheme or a path fails the render. Only `https` addresses are accepted.
- The API sends requests with the credentials a project admin enters to these servers, and follows where they redirect. List only servers you trust.
- Any other server is refused before a request leaves the API: "The server '…' is not allowed. Ask a global admin to add it to the allowed servers." The form shows the allowed addresses.
- Removing a server from the list does not stop connections that already use it. It stops project admins from adding, changing or checking one there.
- Global admins are not limited by the list.

A server inside the cluster also needs a rule in `agentNetworkPolicy.extraEgress`, because agents clone from it (see [Agent network policy](deployment.md#agent-network-policy)).

## Environment Variables

These environment variables are used by the Kubernetes deployment.

### Database

| Variable | Description |
|----------|-------------|
| `Database__Host` | PostgreSQL hostname (required — startup fails if not configured). |
| `Database__Port` | PostgreSQL port (default: `5432`) |
| `Database__Username` | PostgreSQL username |
| `Database__Password` | PostgreSQL password |
| `Database__Name` | PostgreSQL database name (default: `coding_agent_automation`). |
| `Database__SslMode` | Npgsql SSL mode: `Disable`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull`. The application normalizes `Prefer` to `Require` in production environments when no explicit value is set. Use `Disable` for local/in-cluster Postgres without TLS. |

### Config Import/Export

Pipeline configuration is managed via **Settings → System → Import / Export**:

- **Export** — Downloads the full configuration as a single JSON bundle (providers, profiles, quality gates, reviewers, projects, templates, the agent routing table, the agent capacity limits, the usage thresholds and the notification templates)
- **Import** — Uploads a JSON bundle, clears existing config, and inserts from the bundle. The API reads the imported values on its next load, except that notifications can use the old templates for up to 30 s. The Scheduler picks the values up when its config cache expires (60 s by default). UI refreshes automatically.

The bundle format is a flat JSON object with arrays for each entity type. Provider configurations include their inner `configuration` JSON (serialized `ProviderConfig` with full settings including credentials).

API endpoints:
- `GET /api/config/export` — returns the bundle as `application/json`
- `POST /api/config/import` — accepts `multipart/form-data` upload with field `file`

For full request/response examples, authentication details, and query parameters, see the [HTTP API Reference](api-reference.md). For migration scenarios, see [Bootstrap](bootstrap.md).

### Frontend Observability (Grafana Faro)

| Variable | Description |
|----------|-------------|
| `Faro__CollectorUrl` | Grafana Faro collector endpoint for frontend RUM data. Obtain from Grafana Cloud → Frontend Observability → Add App → copy the collector URL. When absent or empty, Faro is disabled and the `faroApi` stub no-ops silently — no errors thrown, no impact on the app. Example: `https://faro-collector-prod-eu-west-0.grafana.net/collect/<your-app-id>`. The URL contains a per-app token and is designed to be public-facing (safe to expose in the browser). Must be an `https://` URL; HTTP values are not validated at startup but will route data to an unintended destination. |

> **Free tier:** Grafana Cloud free tier includes 50,000 frontend sessions/month, which covers this feature at no cost.

> **Air-gapped / firewalled deployments:** When `Faro__CollectorUrl` is set, `faro-init.js` asynchronously loads two bundles from `unpkg.com` (CDN). In environments without outbound internet access, these loads fail silently — the app continues normally, Faro stays as a no-op stub, and there is **no page-load stall** (loading is async, not blocking). If you need Faro in a firewalled environment: download the pinned bundle files locally, copy them to `wwwroot/js/faro/`, and update `SDK_URL` / `TRACING_URL` in `faro-init.js` to relative paths (`js/faro/faro-web-sdk.iife.js`, etc.). The web host's Content Security Policy allows the two bundle URLs on `https://unpkg.com` that `faro-init.js` names (bump `FaroScriptSources` in `SecurityHeadersRegistration.cs` with `FARO_VERSION`) or bundles on the web host itself, and calls to the collector's origin; any other script URL is blocked.

### Web UI

| Variable | Description |
|----------|-------------|
| `LOG_LEVEL` | Serilog log level (default: `Information`) |
| `READINESS_DRAIN_DELAY_SECONDS` | Seconds to wait after marking `/readyz` as 503 before shutting down (default: 15, range: 0–35; the host stops 40 seconds after SIGTERM, so a longer wait is cut off). Used for zero-downtime rolling updates. The Pipeline API reads it too; the Helm values are `web.env.readinessDrainDelaySeconds` and `api.env.readinessDrainDelaySeconds`. |
| `PipelineApi__BaseUrl` | Base URL of the Pipeline API (e.g., `http://my-release-api.coding-agent.svc.cluster.local:8080`). **Required.** The UI clients call its `/api/ui` surface and the pages connect to its UI hub, `{PipelineApi__BaseUrl}/hubs/ui`, as the signed-in user. Set automatically by the Helm chart; override via `api.baseUrl` in `values.yaml` when the API is deployed externally or in a different namespace. |
| `WebUI__BasePath` | The `<base href>` of the host page (default: `./`). Set by the Helm chart from `web.env.basePath`; see [Deployment](deployment.md#key-valuesyaml-settings). |
| `WebUI__HttpsRedirect` | `true` redirects clients that reached the ingress over plain HTTP to HTTPS. The Helm chart sets it to `true` only when the Ingress is enabled, has a `tls` section and `web.ingress.httpsRedirect` is true. |

### Web UI Authentication

The Helm chart sets these from the `auth` values; see [Authentication](authentication.md).

| Variable | Description |
|----------|-------------|
| `Auth__Admin__Password` | Password of the local `admin` account (from the admin Secret). Required while the local admin is enabled. |
| `Auth__Oidc__ClientSecret` | Client secret of the OIDC identity provider. Required when OIDC is enabled. |
| `Auth__ConfigPath` | Path of the auth settings file the chart renders (default: `/app/config/auth.json`). |
| `UserToken__SigningKey` | Key the web host signs user tokens with; the Pipeline API needs the same value (from the user-token Secret). **Required**, at least 32 characters. See [Deployment](deployment.md#user-token-secret). |
| `DataProtection__Key` | The one key of the web host's Data Protection ring (login cookie, antiforgery tokens), from the user-token Secret. **Required**, at least 32 characters; all web replicas need the same value. |

Every other `Auth__*` variable overrides the same setting in the file, for example `Auth__Rbac__DefaultRole=readonly` for a local run.

### Pipeline API

| Variable | Description |
|----------|-------------|
| `AGENT_API_KEY` | Master key of the service surface. The Scheduler and the Job Controller authenticate with it; each agent Job receives its own key, HMAC(master_key, agent_id), from a per-Job Secret, so agents never see the master key. The web host has none (spec 051). |
| `DB_LOG_LEVEL` | EF Core SQL command log level (default: `Warning`). Set to `Information` or `Debug` for SQL query diagnostics. Only consumed by the Pipeline API process, which owns the database connection. |
| `WebUI__PublicUrl` | Public address of the cockpit, e.g. `https://caa.example.com`, used for the "Open run", "Open triage" and "Open credentials" links in notifications. Set by the Helm chart from `web.publicUrl`, on the API pods only; when empty, messages link only to the issue and the pull request. |
| `Notifications__Destinations__{i}__Name` / `__Type` / `__Events__{j}` | Global notification destination number `{i}` (from 0): its name, its type (`teams` or `discord`) and the events it selects (none = all). Set by the Helm chart from `notifications.destinations`, on the API pods only. |
| `Notifications__Destinations__{i}__Url` | The webhook URL of destination `{i}`, from the Secret `notifications.destinations[i].existingSecret` (key `secretKey`, default `url`). The API checks it at startup; an invalid URL skips that destination with an Error log line that names it, and the API still starts. |

### SignalR Backplane (multi-replica)

| Variable | Description |
|----------|-------------|
| `SignalR__Redis__ConnectionString` | Redis connection string. The Pipeline API uses it for the SignalR backplane and shared state (required with more than one API replica). The web host does not use Redis. Format: `host:port,password=xxx` |

### Database Maintenance

The Scheduler triggers a retention sweep every hour (`POST /api/scheduler/maintenance/retention-sweep`); in multi-replica Scheduler deployments, its leader election (`caa-{release}-scheduler-lock`) ensures only one replica triggers it. The sweep deletes old rows in two ways:

| Setting | Default | Where | Description |
|---------|---------|-------|-------------|
| `pipelineRunRetentionCount` | `-1` (keep all) | Settings → System → Retention & delivery | Completed `PipelineRuns` kept per project; 0 or -1 keeps all |
| `workItemRetentionCount` | `-1` (keep all) | Settings → System → Retention & delivery | Terminal `WorkItems` kept per project; 0 or -1 keeps all |
| `WorkDistribution:Reconciliation:StaleRetentionDays` | `7` | Helm `workDistribution.reconciliation.staleRetentionDays` | Days to keep terminal `WorkItems` (`Succeeded`, `Failed`, `Cancelled`); 0 keeps every row |
| `WorkDistribution:Reconciliation:PipelineRunRetentionDays` | `30` | Helm `workDistribution.reconciliation.pipelineRunRetentionDays` | Days to keep completed `PipelineRuns`, which includes consolidation run history; 0 keeps every row |

Both limits apply on each sweep: the counts cap the rows per project, the days cap their age.

The same sweep deletes triages whose last change is older than `triageRetentionDays` (default 30, see [Triage](#triage)), unless an attempt is queued or running; created issues and tracker comments stay.

### OpenTelemetry

| Variable | Description |
|----------|-------------|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | OTLP collector endpoint (e.g., `https://otlp-gateway.grafana.net/otlp`) |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | OTLP protocol: `grpc` (default) or `http/protobuf` |
| `OTEL_EXPORTER_OTLP_HEADERS` | Authentication headers for OTLP endpoint (e.g., `Authorization=Basic xxx`). In agent pods only the worker uses it: the processes the worker starts (agent CLIs, the OpenCode server, quality gates, setup commands, git) do not get the `OTEL_*` variables. The log-tail processes of the OpenCode image get only `PATH`. |
| `OTEL_SERVICE_NAME` | Service name for telemetry (set per process — `coding-agent-web`, `coding-agent-api`, `coding-agent-jobcontroller`, `coding-agent-scheduler`, `coding-agent-worker`). For the web service, configure via `otel.webServiceName` in `values.yaml`. For agent pods, `JobSpecBuilder` sets this to `coding-agent-worker` unconditionally. For the Pipeline API, configure via `otel.apiServiceName` (default `coding-agent-api`). The Job Controller and the Scheduler use fixed names set in their deployment templates. |
| `OTEL_RESOURCE_ATTRIBUTES` | Additional resource attributes (e.g., `deployment.environment=production`) |

### Agent Containers

| Variable | Description |
|----------|-------------|
| `ORCHESTRATOR_URL` | Base URL of the Pipeline API, which hosts the agent hub (`/hubs/agent`) and the work-item endpoints (e.g., `http://my-release-coding-agent-automation-api.coding-agent.svc.cluster.local:8080`). The chart sets it from `api.serviceUrl`, else `api.baseUrl`, else the in-cluster API Service. While `agentNetworkPolicy.enabled` is true, the only in-cluster address agents can reach for it is this release's API pods; another one needs `agentNetworkPolicy.extraEgress` ([Agent network policy](deployment.md#agent-network-policy)). |
| `AGENT_ID` | Unique identifier for this agent instance (falls back to machine hostname if unset) |
| `AGENT_LABELS` | Comma-separated labels for routing (e.g., `kiro,dotnet,dotnet10`) |
| `AGENT_API_KEY` | The agent's own key, `HMAC-SHA256(master key, AGENT_ID)`, used as-is. Every dispatched agent Job (work item, consolidation, chat, model fetch) receives it from its per-Job Secret `caa-key-{job name}`; agent pods never receive the master key. An agent started by hand needs the same derived key. The worker reads it once at startup and then removes it from its own environment, so the processes it starts do not get it. |
| `DOTNET_EnableDiagnostics` | Set to `0` in every agent image, so the worker opens no .NET diagnostics socket. The worker removes it from its own environment at startup, so the processes it starts, such as `dotnet test` in a target repository, do not get it. |
| `AGENT_PROVIDER_TYPE` | Agent backend of a chat pod: the job template's `providerType` (`kiro`, `opencode`, `claude`); `KiroCli`, `OpenCode` and `ClaudeCode` are accepted too. When absent or empty, defaults to Kiro CLI. |
| `KIRO_CLI_PATH` | Override path for the Kiro CLI executable (default: `/home/ubuntu/.local/bin/kiro-cli`) |
| `CLAUDE_CLI_PATH` | Override path for the Claude Code CLI executable (default: `/home/ubuntu/.local/bin/claude`) |
| `AGENT_CLAUDE_API_KEY` | Anthropic API key for Claude Code agents, injected from the agent Secret key `claude-api-key`. Handed to the `claude` process only, as `ANTHROPIC_API_KEY`; the agent's other child processes (quality gates, setup steps, git) do not get it. The CLI's own Bash tool, hooks and MCP servers inherit it from the CLI, an accepted risk: see [decisions](internals/decisions.md#repository-and-project-content-runs-next-to-the-agents-credentials). |
| `AGENT_CLAUDE_OAUTH_TOKEN` | Subscription token (`claude setup-token`) for Claude Code agents, injected from the agent Secret key `claude-oauth-token`. Handed to the `claude` process only, as `CLAUDE_CODE_OAUTH_TOKEN`; as with the API key, the CLI's own tools inherit it. |
| `OPENCODE_BASE_URL` | Override base URL for the OpenCode HTTP API (default: `http://127.0.0.1:4096`) |
| `OPENCODE_CONFIG_CONTENT` | JSON configuration for OpenCode agents (injected as environment variable, not needed for Kiro agents) |
| `OPENCODE_SERVER_PASSWORD` | Password for the OpenCode server. The worker generates one at startup when `OPENCODE_START_SERVER` is `true` and none is set |
| `OPENCODE_START_SERVER` | Set to `true` in the OpenCode image: the worker starts the OpenCode server itself, after removing the agent key and the OpenTelemetry settings from its environment, with the run's project and repository secrets |
| `ANTHROPIC_API_KEY` | Anthropic API key for LLM access (required for OpenCode agents using Claude) |
| `OPENAI_API_KEY` | OpenAI API key for LLM access (optional, for OpenAI-backed agents) |
| `OPENROUTER_API_KEY` | OpenRouter API key for LLM access (optional, for OpenRouter-backed agents) |
| `LOG_LEVEL` | Serilog log level (default: `Information`) |

## Environment Setup Steps

A pipeline job template can define shell commands that run in the agent workspace after clone but before the agent starts. This is useful for package restore, private feed authentication, or tool installation.

Setup steps are configured on the **Pipeline Job Template** in the Pipelines page → (select template) → Repository Settings:

| Field | Type | Description |
|-------|------|-------------|
| `Secrets` | Dictionary | Key-value pairs injected as environment variables into the setup steps and into the agent calls that analyze, write, fix and clean up code, and into every agent call of a refactoring scan or brain review (with OpenCode, whose server holds them for the whole run, into every agent call). Values are plaintext and masked in pipeline output (values ≥ 4 characters are redacted, except `true` and `false`). |
| `SetupSteps` | List | Ordered shell commands executed sequentially via `/bin/bash -c`. Each step has a `Name` (display label) and a `Command` (the shell command). |

### Example Configuration

An excerpt of a template's `configuration` in the [config export](api-reference.md#get-apiconfigexport), decoded; the other fields are left out. In the UI you enter the same values as form fields.

```json
{
  "name": "payments-api",
  "repoProviderId": "...",
  "issueProviderId": "...",
  "secrets": {
    "NUGET_TOKEN": "ghp_xxxxxxxxxxxx",
    "PRIVATE_FEED_URL": "https://nuget.pkg.github.com/my-org/index.json"
  },
  "setupSteps": [
    {
      "name": "Configure NuGet feed",
      "command": "dotnet nuget add source $PRIVATE_FEED_URL --name private --username bot --password $NUGET_TOKEN --store-password-in-clear-text"
    },
    {
      "name": "Restore packages",
      "command": "dotnet restore"
    }
  ]
}
```

### Behavior

- Steps execute in order; if any step returns a non-zero exit code, the run aborts with `Failed`
- Secrets are merged: project-level secrets as base, repo-level secrets overlay (repo wins on key collision)
- Secret values ≥ 4 characters are automatically masked in all subsequent pipeline output. The values `true` and `false` are never masked.
- Secret values are masked in tracker comments and issues a run writes, in the pull request body and its agent-written description, in the brain inbox file, in the files a brain review pushes, in the result a consolidation run reports and in run output. A brain review leaves a value alone that the brain already contains. In the inbox file, in run output, in everything a consolidation run writes or reports and in the logged error text of a failed MCP call, the MCP servers' credentials are masked too: every header value, and the values of environment variables whose name looks like a secret (`TOKEN`, `PASSWORD`, `API_KEY`, ...).
- The step runs in the cloned workspace directory
- The pipeline step `RunningEnvironmentSetup` appears in the UI during execution

## Agent Steering Content

Repository-level steering content is written to the agent workspace before each run. This provides repository-specific conventions, coding guidelines, or architectural context to the agent.

Configure via the Pipelines page → (select template) → Repository Settings → Steering Instructions. The content is written to:
- `.kiro/steering/pipeline-repo.md` for Kiro agents (repository-level steering)
- `/app/workspaces/.opencode/pipeline-repo.md` for OpenCode agents — listed under `instructions` in `/app/workspaces/.opencode/opencode.json`, the parent of every workspace, which OpenCode reads for each workspace below it; outside the workspace, so the repository's own `AGENTS.md` is never touched
- `~/.claude/rules/pipeline-repo.md` for Claude Code agents — a user-level rule the CLI loads in every session, outside the workspace, so it is never committed and does not touch the repository's own `CLAUDE.md` or `.claude/rules/`

Project-level steering (configured on the Project, not the provider) is written to `.kiro/steering/pipeline-project.md` for Kiro agents, `/app/workspaces/.opencode/pipeline-project.md` for OpenCode agents and `~/.claude/rules/pipeline-project.md` for Claude Code agents.

Claude Code also loads what the repository itself provides — `CLAUDE.md`, `.claude/rules/`, `.claude/settings.json` (including hooks) and `.mcp.json` — because the workspace is its working directory.

## Claude Code Agents

Agent profiles on a job template with `providerType: claude` run the Claude Code CLI headless (`claude -p --output-format stream-json`), one process per call, with the prompt on stdin.

| Setting | Where | Description |
|---------|-------|-------------|
| Model | Route (Settings → Agents → Routing, or the repository's rows) | Full model ID to pin a version (e.g. `claude-opus-5-6`, `claude-opus-5-5`), an alias for the latest of a family (`opus`, `sonnet`, `haiku`, `fable`), or `auto` for the CLI default. The picker offers the model list of the profile's credential, which **Update models** fetches: for the subscription from the CLI's `initialize` answer, for the API key from Anthropic's models endpoint ([Model Lists](agent-routing.md#model-lists)); Custom… takes any other ID. When a restriction makes the CLI run another model than a requested full ID, the agent logs "Claude Code ran … instead of …". |
| Effort | Route | `low`, `medium`, `high`, `xhigh`, `max` or `auto` — passed as `--effort`. `auto` leaves it to the CLI, which uses `medium` on Opus 5.6 and Sonnet 5.6. |
| Light model, light effort | Route | Optional, for stages that need little judgement. See [Light Tier](agent-routing.md#light-tier). |
| Auth Mode | Agent profile | `subscription` (the default; the subscription token, credential "Claude subscription") or `apiKey` (the API key, credential "Claude API key"). Exactly that credential reaches the CLI, because an API key always wins over a subscription token in the CLI's precedence order; a missing one pauses its credential on the first run. Spec 056 removed `auto`; profiles that had it run on `subscription`. |

Commands run in the foreground: the pipeline goes on when the agent's turn ends, so a command left in the background would be cut off. A command stops after 10 minutes unless the agent asks for more, up to 60 minutes. A secret named `BASH_DEFAULT_TIMEOUT_MS` or `BASH_MAX_TIMEOUT_MS` (in milliseconds) changes these limits for the calls that receive secrets; other calls, such as the review agents and the feedback call, keep 10 and 60 minutes.

Credentials live in the agent Secret (`claude-api-key`, `claude-oauth-token`; see [Agent Secret](deployment.md#agent-secret)). The subscription token comes from `claude setup-token`, is valid for one year, needs a Pro, Max, Team or Enterprise plan, and expires without warning — renew it before then: change `secrets.claudeOauthToken` and upgrade, or change the key in your `existingSecret`. The CLI runs with `--dangerously-skip-permissions`, the same trust level as Kiro's `--trust-all-tools`; the agent pod is the sandbox. MCP servers from the agent profile are written to `~/.claude/pipeline-mcp.json` and passed with `--mcp-config`; a repository's `.mcp.json` servers load as well.

## OpenCode Agents

Agent profiles on a job template with `providerType: opencode` run OpenCode 2's server in the pod (`OPENCODE_BASE_URL`, default `http://127.0.0.1:4096`, basic auth with `OPENCODE_SERVER_PASSWORD`; the image pins the version in `dockerfiles/agent.Dockerfile`, `OPENCODE_VERSION`) and send each call as a prompt to `POST /api/session/{id}/prompt`. That returns as soon as the prompt is queued; the call then waits until the session, every subagent it started (OpenCode 2 runs subagents in the background, in child sessions that wake their parent when they finish) and every background job have stopped, and reads the reply and the outcome from the session's messages. A timeout, a cancel or a kill interrupts the session and cancels its running subagents.

| Setting | Where | Description |
|---------|-------|-------------|
| Model | Route (Settings → Agents → Routing, or the repository's rows) | `provider/model` as the OpenCode config names it (e.g. `opencode-go/deepseek-v4.1-flash`), set as the session's model; `auto` sets none and uses the config's default. The picker offers the models of `secrets.opencodeConfigContent` ([Model Lists](agent-routing.md#model-lists)). |
| Effort | Route | A variant of the model (e.g. `low`, `high`, `max` for DeepSeek), set as the `variant` of the session's model; `auto` sets none. The picker offers the variants the model list names for the model ([OpenCode Variants](agent-routing.md#opencode-variants)). |
| Light model, light effort | Route | Optional, for stages that need little judgement. See [Light Tier](agent-routing.md#light-tier). |
| Base URL | Agent profile | Overrides the server address; blank keeps the default. |

Where OpenCode's configuration comes from:

- **Operator config** — `secrets.opencodeConfigContent` (providers, models, keys), which the entrypoint writes to `~/.config/opencode/opencode.json`. OpenCode 2 accepts the v1 shape (`provider`, `mcp`, `permission`, …) as well as its native one (`providers`, `mcp.servers`, `permissions`, …); see OpenCode's "Migrate from V1" guide.
- **Pipeline config** — `/app/workspaces/.opencode/opencode.json`, which the agent writes before each job and chat: the steering files under `instructions`, the agent profile's MCP servers under `mcp.servers` (each with `codemode: false`, so their tools are on the model's tool list as `<server>_<tool>`, as in OpenCode 1, instead of behind Code Mode's `execute` tool) and `experimental.todo: true` (OpenCode 2 turns the todo tool off by default). OpenCode 2 reads every `.opencode` directory from a workspace up to `/`, so this one reaches every workspace without touching the repository. It no longer reads `~/.opencode` for a workspace outside the home directory.
- **Repository config** — a repository's own `opencode.json`, `.opencode/` and `AGENTS.md` load too, since the workspace is the session's directory.

The agent answers every permission request with "always" and cancels every question the agent asks (with a message telling it to decide itself): no one is there to answer. OpenCode 2 allows access outside the project (`external_directory`) by default. Tool names changed in OpenCode 2 (`bash` → `shell`, `task` → `subagent`); the run output shows them as OpenCode names them.

## Runtime System Packages

Agent pods run as the non-root `ubuntu` user with all Linux capabilities dropped, so `apt-get install` and `sudo` fail there. The agent images include `user-apt`, which installs Ubuntu packages without root:

```bash
user-apt install libgbm1 libxkbcommon0
. ~/.user-apt/env && <command that needs the packages>
```

`user-apt` resolves the packages and their missing dependencies with apt and downloads them. It unpacks them under `~/.user-apt` with `dpkg -x` and writes `~/.user-apt/env`, which puts their programs and libraries on `PATH` and `LD_LIBRARY_PATH`. Maintainer scripts do not run, so it suits libraries and plain command-line tools, not services. The packages last only as long as the pod.

The images stay free of project-specific tools and versions; a repository's own docs say what its tasks need. To make agents aware of `user-apt`, add a line like this to the project steering content:

> You run as a non-root user without sudo. To install an Ubuntu package (a library or command-line tool), run `user-apt install <package>...`, then prefix the command that needs it with `. ~/.user-apt/env &&`.

## MCP Server Support

The agent CLI supports [MCP (Model Context Protocol)](https://modelcontextprotocol.io/) servers for extending agent capabilities. The Docker images include `uv`/`uvx` (Python) and `npm`/`npx` (Node.js) for running MCP servers.

Configure MCP servers in the agent's settings directory (written at runtime by `WriteMcpConfigStep` to `/home/ubuntu/.kiro/settings/mcp.json`):

```json
{
  "mcpServers": {
    "context7": {
      "command": "uvx",
      "args": ["context7-mcp@latest"],
      "env": {},
      "disabled": false,
      "autoApprove": []
    }
  }
}
```

The agent CLI automatically discovers and starts configured MCP servers during pipeline runs. The MCP config is written outside the workspace, in the agent user's home directory, so it and any credentials it contains are never committed.

### HTTP-Type MCP Servers

For HTTP-based MCP servers, use `"type": "http"` with a `url` field instead of `command`/`args`:

```json
{
  "mcpServers": {
    "my-remote-mcp": {
      "type": "http",
      "url": "https://mcp.example.com/mcp",
      "headers": {
        "Authorization": "Bearer <token>"
      },
      "disabled": false
    }
  }
}
```

The `headers` field passes HTTP request headers to the remote server (e.g., `Authorization` for authenticated endpoints). It is only used for `http` transport — ignored for `stdio` servers.

### SSE-Type MCP Servers

For Server-Sent Events (SSE) based MCP servers, use `"type": "sse"` with a `url` field:

```json
{
  "mcpServers": {
    "my-sse-mcp": {
      "type": "sse",
      "url": "https://mcp.example.com/sse",
      "headers": {
        "Authorization": "Bearer <token>"
      },
      "disabled": false
    }
  }
}
```

SSE transport uses the same `url` and `headers` fields as `http` transport. Use `sse` when the remote server streams events over Server-Sent Events rather than responding to standard HTTP requests.

### Project-Level MCP Servers

MCP servers can be configured at the **agent profile level** (global) or at the **project level** (per-project override). Both are managed in the Settings UI. In the server form, enter one argument per line: each line is passed to the command as one argument, spaces included.

**Merge semantics**: At dispatch time, project-level MCP servers are merged with the resolved agent profile's MCP servers:
- A project server with the same `Name` (case-insensitive) as a profile server **replaces** it
- Project servers with new names are **appended** to the profile list
- `null` project servers = inherit profile list unchanged
- An agent profile with two servers of the same `Name` cannot be saved; in a profile stored before this check, the last one is used

This allows projects to selectively override or augment the profile's MCP configuration without having to redefine the entire list.

**Chat session isolation**: A chat session runs an agent profile: its job template, its tool settings and its MCP servers, with the model and effort chosen on the Agent Chat page. The model list is `auto`, the models the routes name for that profile (fallback routes included while Fallback routes is on; the global rows and the chat project's repository rows) and the stored model list of the profile's credential. The efforts are the tool's; for OpenCode they are the variants the model list names for the chosen model, and a launch with a variant the model does not have is refused. When a project is selected, its MCP servers (merged with the profile's), secrets, steering content, and project identity are sent on the first prompt of the chat session. Subsequent prompts do not re-send secrets or steering content. Repository-level steering and repo secrets are not sent to chat sessions.

