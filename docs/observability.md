# Observability

Pipeline telemetry is built on [OpenTelemetry](https://opentelemetry.io/) for .NET, exporting metrics and distributed traces via OTLP.

See also: [Pipeline Orchestration](pipeline-orchestration.md) for how pipeline steps relate to trace spans, and [Configuration](configuration.md) for general pipeline settings.

## Metrics

Custom metrics live on three meters. Agent pods (K8s Jobs) export **no metrics**: they are short-lived, and Prometheus `increase()` cannot see the first increment of a series that starts in a new process. Everything an agent measures is reported to the API over the hub (`ReportStepTransition`, `ReportQualityGateResult`, `ReportPipelineRunEvent`, the completion payload) and recorded there.

| Meter | Defined in | Registered in |
|-------|------------|---------------|
| `CodingAgent.Pipeline` | `PipelineTelemetry.cs` (`src/CodingAgent.Infrastructure.Common/Telemetry/`) | API, Scheduler, Job Controller, Web |
| `CodingAgent.WorkDistribution` | `WorkDistributionTelemetry.cs`, `ChatTelemetry.cs` (same folder) | API, Scheduler, Job Controller, Web |
| `CodingAgent.GitHub` | `GitHubTelemetry.cs` (`src/CodingAgent.Infrastructure.Providers/GitHub/`) | API, Scheduler, Job Controller |

Every host also exports the built-in ASP.NET Core, `HttpClient` and `System.Runtime` (.NET runtime) meters; the API also exports `Npgsql`. All metric readers use cumulative temporality (Grafana Cloud drops delta histograms).

### Run metrics (API)

Recorded by the API when an agent reports a step, a quality gate result, a pipeline event, or the run's terminal status (`WorkItemStatusTransitionService`, `AgentJobLifecycleService`, `AgentHub.Lifecycle`).

| Metric | Type | Unit | Tags | Description |
|--------|------|------|------|-------------|
| `pipeline.run.outcomes` | Counter | `{run}` | `run_type`, `outcome`, `failure_reason`, `pipeline.project_name`, `provider`, `model` | Terminal run outcomes, once per terminal transition. `provider` is the tool of the work item's pinned route and `model` the route's model, not the model the agent reports: `auto` stays `auto`. Both are `unknown` for work created before agent routing. For a run that switched to its fallback part-way, `provider` and `model` show the fallback, the route it ended on. See [Outcome mapping](#outcome-mapping) |
| `pipeline.routing.refusals` | Counter | `{refusal}` | `task_type`, `stage`, `reason` | Agent routing refusals at the claim (`stage`: `claim`; spec 056 removed `create` and `dispatch`: creation never refuses and a route that cannot run at dispatch makes the item wait, counted on `workdistribution.dispatch.attempts`); `reason`: `no_route`, `profile_unavailable`, `no_tool`, `template_changed`, `config_collision`. Not pre-initialized: the series appears with the first refusal. See [Routing](#routing) |
| `pipeline.routing.fallbacks` | Counter | `{fallback}` | `task_type`, `stage`, `reason`, `from_credential`, `to_credential` | Work routed to its row's fallback: one per new pin of a work item to its fallback at dispatch (`stage` `dispatch`, `reason` the pause reason) and one per switch inside a run (`stage` `in_run`, `reason` the failure category). Recorded by the API only. Not pre-initialized: the series appears with the first fallback. See [Fallback routes](#fallback-routes) |
| `pipeline.run.duration` | Histogram | s | `run_type`, `outcome` | Dispatched → terminal |
| `pipeline.run.step.duration` | Histogram | s | `run_type`, `step` | Duration of each step visit, recorded on every step transition. VerifyingBaseline covers only the agent health check. The time a run waits for the baseline after the analysis is recorded as AwaitingBaseline; the Step AwaitBaseline span shows it too. |
| `pipeline.run.sub_issues` | Counter | `{issue}` | `result` (`created`, `failed`) | Sub-issues per decomposition run, once per run |
| `pipeline.run.brain_updates` | Counter | `{run}` | `result` (`pushed`, `failed`, `none`) | Brain update result per non-consolidation run with a brain provider |
| `pipeline.run.brain_skills` | Counter | `{run}` | `result` (`injected`, `empty`, `truncated`, `skipped_invalid`, `no_brain`, `unknown`), `run_type` | Brain skills injection result per non-consolidation run with a brain provider |
| `pipeline.brain.review.lines` | Counter | `{line}` | `action`, `scope` (`repository`, `technology`, `general`, `other`) | Skill lines a brain review promoted, appended, retired or marked missed again |
| `pipeline.brain.review.refusals` | Counter | `{run}` | `reason` (a `BrainReviewRefusalReasons` value, otherwise `other`) | Brain reviews refused by validation |
| `pipeline.run.tokens` | Counter | `{token}` | `run_type`, `phase`, `provider`, `model` | LLM tokens per phase, at terminal time |
| `pipeline.run.cost_usd` | Counter | `{usd}` | `run_type`, `phase`, `provider`, `model` | LLM cost per phase, at terminal time |
| `pipeline.run.agent_sessions` | Counter | `{session}` | `run_type`, `phase`, `provider`, `model` | Agent CLI invocations per phase |
| `pipeline.run.agent_time` | Counter | s | `run_type`, `phase`, `provider`, `model` | Agent execution time per phase |
| `pipeline.run.token_usage` | Counter | `{token}` | `run_type`, `provider`, `token_type` | Tokens by type (`input`, `output`, `reasoning`, `cache_read`, `cache_write`); `output` excludes `reasoning`. No `phase` tag, to keep series bounded. Reported by OpenCode and Claude Code |
| `pipeline.run.billing_cost_usd` | Counter | `{usd}` | `run_type`, `provider`, `billing` | Provider-reported cost by how it is paid: `api` is billed per token, `subscription` is the CLI's estimate under a flat Claude plan (not a bill), `unknown` otherwise |
| `pipeline.run.agent_turns` | Counter | `{turn}` | `run_type`, `provider` | Model round trips per run (Claude Code, OpenCode) |
| `pipeline.run.web_search_requests` | Counter | `{request}` | `run_type`, `provider` | Web searches the model made per run (Claude Code) |
| `pipeline.run.rate_limit_events` | Counter | `{event}` | `provider`, `window`, `status` | Latest subscription rate-limit reading per window seen in a run (Claude Code `rate_limit_event`). `window`: `five_hour`, `seven_day`, `seven_day_opus`, `seven_day_sonnet`, `overage`, `other`. `status`: `allowed`, `allowed_warning`, `rejected`, `other` |
| `pipeline.run.rate_limit_utilization` | Histogram | `1` | `provider`, `window`, `status` | Fraction (0–1) of the window used, when the CLI reports it |
| `pipeline.run.context_peak_tokens` | Histogram | `{token}` | `phase`, `provider` | Largest context one model call sent in a phase: input + cache read + cache write tokens of the main conversation (subagents excluded). The maximum over the phase's sessions, so auto-compaction does not hide it. Claude Code, OpenCode and Kiro. Kiro prints no figures in `--no-interactive` mode; its peak is the largest `context_usage_percentage` of the call's turns in kiro-cli's session file (`~/.kiro/sessions/cli/<id>.json`) times the window, so it is accurate to the turn, not the model call. Parallel Kiro calls in one workspace (parallel reviewers) whose session is not known report nothing rather than each other's context |
| `pipeline.run.context_peak_utilization` | Histogram | `1` | `phase`, `provider` | `context_peak_tokens` as a fraction (0–1) of the model's context window. Claude Code and Kiro (OpenCode does not report the window) |
| `pipeline.run.quality_gate.results` | Counter | `{evaluation}` | `run_type`, `gate`, `result`, `infrastructure_failure` | Quality gate evaluations: for each report the agent sends, one `compilation` and one `tests` evaluation for each such check that ran in a configured quality gate (a failed compilation skips the gate's tests, and a failed gate skips the later ones; without a matching gate, one of each), plus one `external_ci` evaluation when the report has a CI result. Reports are sent for the first run, each fix round, final run after cleanup, final run after the review of fixes and CI re-run. The CI re-run on unchanged code runs only external CI, but its report repeats the earlier compilation and tests results, so these are counted again. `gate`: `compilation`, `tests`, `external_ci` |
| `pipeline.run.ci.not_started_retriggers` | Counter | `{retrigger}` | `run_type` | Empty commits pushed to restart CI that never started |
| `pipeline.run.ci.wait` | Histogram | s | `run_type`, `stage`, `result` | Push → CI conclusion. `stage`: `pre_pr`, `post_pr`; `result`: `pass`, `fail` |
| `pipeline.run.agent_stalls` | Counter | `{stall}` | `run_type`, `phase`, `kind` | Agent killed for silence (`stall_kill`), agent process died (`process_death`), or a quality gate process timed out (`process_timeout`). The API maps the agent-reported phase and kind onto the closed sets |

### Dispatch and work distribution

| Metric | Type | Unit | Tags | Recorded by | Description |
|--------|------|------|------|-------------|-------------|
| `workdistribution.dispatch_latency_seconds` | Histogram | s | `agent_selector` | API | WorkItem creation (or original enqueue) → dispatched |
| `workdistribution.dispatch.attempts` | Counter | `{attempt}` | `result`, `reason` | API | Outcome of every `POST /api/work-items/{id}/dispatch`. `result`: `dispatched`, `deferred`, `cancelled`, `transient`; `reason`: `none`, `concurrency_limit`, `global_concurrency_limit`, `not_pending`, `no_template`, `no_route`, `profile_unavailable`, `no_tool`, `credential_paused`, `pvc_unavailable`, `tracker_unavailable`, `queue_label_removed`, `routing_error`, `lock_timeout`, `agent_count_unavailable`, `k8s_error`. Every hold is `deferred` and the item stays Pending with the reason as its hold (spec 056): the routing holds (`no_route`, `profile_unavailable`, `no_tool`, `no_template`), `credential_paused`, the limits (`concurrency_limit`, `global_concurrency_limit`), `pvc_unavailable` (no free Kiro credential PVC; `transient` before spec 056) and `tracker_unavailable` (the tracker cannot be read, so the queue label is not confirmed). `cancelled` has the one reason `queue_label_removed`: the label that queued the item is gone, so the item left the queue. `agent_count_unavailable` (the agent Jobs could not be listed, so no agent starts), `routing_error`, `lock_timeout` and `k8s_error` are `transient`. `no_template` drives `WorkItemNoJobTemplate` (see [Alerts](#alerts)) |
| `workdistribution.pod_start_seconds` | Histogram | s | — | API | Dispatched → the agent's first `GET /assignment` |
| `workdistribution.credential_pool_available` / `_claimed` | ObservableGauge | `{pvc}` | `pool` | Scheduler leader | Kiro credential PVCs, polled every 10 s by the Scheduler leader. Emits nothing before the first successful poll and on non-leaders |
| `workdistribution.agents.running` | ObservableGauge | `{agent}` | `agent_selector`, `kind` | Scheduler leader | Running agents: agent Jobs that have not ended, from `GET /api/agents/capacity` every 10 s. `agent_selector` is the job template key, or `none` for Jobs of a template that is not deployed; `kind` is `run` or `chat`. Every deployed template and both kinds are emitted, zeros included; `none` only when above 0. Emits nothing before the first successful poll, after a failed poll, when the API cannot list the Jobs, and on non-leaders |
| `workdistribution.agents.limit` | ObservableGauge | `{agent}` | `agent_selector`, `source` | Scheduler leader | The agent limit that applies (the lowest set; see [Configuration — Agent Capacity](configuration.md#agent-capacity)). `agent_selector` is the job template key, or `all` for the all-agents limit; `source` is `helm` or `ui`. Only where a limit applies. Same poll as `agents.running`; emits nothing before the first successful poll, after a failed poll, and on non-leaders |
| `workdistribution.pvc_pool_exhaustions` | Counter | `{event}` | — | API | A dispatch found no free credential PVC |
| `workdistribution.progress_write_failures` | Counter | `{failure}` | — | API | Failed `LastProgressAt` writes; sustained failures risk false-positive timeouts |
| `workdistribution.dispatcher_polls` | Counter | `{poll}` | — | Scheduler | Dispatch poll cycles |
| `workdistribution.dispatcher_last_poll_epoch_seconds` | ObservableGauge | s | — | Scheduler | Epoch seconds of the last dispatch poll; drives `DispatcherStalled` |
| `workdistribution.workitems_by_status` | ObservableGauge | `{item}` | `status`, `agent_selector` | Scheduler | Current WorkItem counts |
| `workdistribution.pending.oldest_age_seconds` | ObservableGauge | s | — | Scheduler | Age of the oldest Pending WorkItem; absent when none is pending |
| `workdistribution.timeout_execution_age_seconds` | Histogram | s | `agent_selector` | Job Controller | Execution age when a timeout is enforced. If p10 clusters near zero, the timeout anchor is wrong |
| `workdistribution.timeout_canary_violations` | Counter | `{violation}` | `agent_selector` | Job Controller | Timeouts skipped by the canary invariant; any non-zero value is a timestamp bug |
| `workdistribution.agent_timeouts` | Counter | `{job}` | `agent_selector` | Job Controller | Agent jobs killed by the session timeout |
| `workdistribution.agent_pod_failures` | Counter | `{pod}` | `reason` | Job Controller | Agent pods that failed while their Job retried or before it succeeded, once per pod; `reason` is the container's termination reason (`OOMKilled`, `Error`, …). A Job that ends Failed is not counted here; its last pod is in the work item's error. Each pod is also logged as a warning "Agent pod … failed: …" |
| `workdistribution.chat.*` | Histogram / UpDownCounter / Counter | — | `agent_selector`, `pool` | API | Chat pods: `dispatch_latency_seconds`, `sessions_active`, `session_duration_seconds`, `pod_connect_timeouts`, `pod_force_terminations`, `pvc_utilization`. Note: `session_duration_seconds` carries `agent_selector` and `outcome` (values: `completed`, `shutdown`, `faulted`, `force_deleted`); `pvc_utilization` carries only `pool`. |
| `workdistribution.chat.launch_refusals` | Counter | `{launch}` | `agent_selector`, `reason` | API | Chat launches refused before a Job was created. `reason`: `helm_template_limit`, `helm_global_limit` (a Helm agent limit is reached; the launch answers `409`), `credential_paused` (the profile's credential is paused, for OpenCode that of the chosen model's backend; `409`, before the agent limits are checked), `agent_count_unavailable` (the agent Jobs could not be listed; `502`). `agent_selector` is underscore-encoded, as on every chat instrument. UI limits never refuse a chat |
| `pipeline.db_retention.pipeline_runs_deleted` / `.work_items_deleted` | Counter | `{row}` | — | API | Rows removed by the per-project retention sweep |
| `pipeline.agent_credential.pauses` | Counter | `{pause}` | `credential`, `reason`, `source` | API | A credential changed from available to paused (spec 056). `reason`: `quota_exhausted`, `auth_failed`, `usage_threshold`, `manual`; `source`: `auto` (an agent's report), `manual`. A pause that only extends a paused credential is not counted |
| `pipeline.agent_credential.resumes` | Counter | `{resume}` | `credential`, `source` | API | A paused credential became available. `source`: `manual` (a resume), `reset` (the end time passed) |
| `pipeline.agent_credential.paused` | ObservableGauge | `{credential}` | `credential` | Scheduler leader | 1 while the credential is paused, 0 otherwise, for every credential in use (profiles' and routes', OpenCode per backend, e.g. `opencode:commandcode`; those of light models and fallbacks only while their switch is on) and any paused one; from `GET /api/agents/credentials` every 10 s. Emits nothing before the first successful poll and on non-leaders |
| `pipeline.mcp.tool_calls` | Counter | `{call}` | `tool`, `outcome` | API | Tool calls the read-only MCP server answered. `tool`: `find_runs`, `get_run`, `get_queue`, `get_status`, or `unknown` for a name that does not exist; `outcome`: `ok`, `refused` (a bad argument, nothing found, or no access), `error`, `cancelled` (the caller went away) |

### Scheduler loop, housekeeping and GitHub

| Metric | Type | Tags | Recorded by | Description |
|--------|------|------|-------------|-------------|
| `pipeline.loop.polls` | Counter | `result` (`success`, `partial_failure`, `failure`) | Scheduler | Closed-loop poll cycles. `partial_failure` means some but not all templates failed to poll |
| `pipeline.loop.issues_found` | Counter | — | Scheduler | Issues/PRs/epics discovered per poll |
| `pipeline.loop.dispatch_decisions` | Counter | `decision` | Scheduler | `dispatched`, `skipped_already_processing`, `skipped_dependency_blocked`, `skipped_no_agent`, `skipped_max_runs`, `skipped_filtered_by_label` |
| `pipeline.loop.backoff_events` | Counter | — | Scheduler | Template polls that failed (a rate-limited poll is not counted). The loop has no backoff: it polls the template again at the normal interval |
| `pipeline.loop.circuit_breaker_trips` | Counter | — | Scheduler | All templates failing |
| `pipeline.queue_sweep.cancelled` / `.skipped` / `.failed` | Counter | — | Scheduler | Stale WorkItems cancelled, skipped (fail-open), or unexpected sweep failures |
| `pipeline.dispatch.linked_issues_resolved` | Counter | `source` (`closing_keyword`, `issue_url`, `parent`, `issue_body`) | Scheduler, API (dispatches from the UI) | Linked issues resolved during dispatch enrichment |
| `pipeline.dispatch.linked_issue_fetch_failed` | Counter | — | Scheduler, API (dispatches from the UI) | Linked issue lookups that failed (non-fatal) |
| `pipeline.housekeeping.triggered` / `.succeeded` / `.failed` | Counter | `repo_provider_id` | Scheduler | Server-side branch updates. `.triggered` also carries `pr_origin` (`pipeline` or `human`) to distinguish pipeline-created PRs from human PRs with auto-merge enabled. `.succeeded` and `.failed` do not carry this tag. |
| `pipeline.housekeeping.skipped` | Counter | `repo_provider_id`, `skip_reason` | Scheduler | PRs skipped during candidate selection |
| `pipeline.housekeeping.evicted` | Counter | `repo_provider_id` | Scheduler | In-flight entries removed (CI resolved, PR merged or closed, or PR still blocked after the trigger cooldown) |
| `pipeline.housekeeping.slot_exhausted` | Counter | `repo_provider_id` | Scheduler | Cycles that hit the in-flight slot limit |
| `pipeline.housekeeping.pr_evaluated` | Counter | `repo_provider_id`, `mergeability_status` | Scheduler | PRs evaluated per mergeability status |
| `pipeline.housekeeping.reprobe_triggered` / `.reprobe_resolved` | Counter | `repo_provider_id` (+ `resolved_state`) | Scheduler | Re-probes for PRs whose mergeability came back unknown |
| `pipeline.housekeeping.conflict_rework_triggered` | Counter | `repo_provider_id` | Scheduler | Issues re-queued because their PR has a merge conflict |
| `pipeline.housekeeping.branch_deleted` | Counter | `repo_provider_id` | Scheduler | Stale agent branches deleted |
| `pipeline.pull_requests.closed` | Counter | `outcome` (`merged`, `closed_unmerged`) | Scheduler | Agent PRs merged or closed, once per PR per leader instance. Only GitHub repositories with housekeeping on. A PR counts when it is missing from a complete list of the open PRs; after a failed poll, or when the list reached `ClosedLoopMaxPagesToFetch`, nothing is counted until the next complete list |
| `pipeline.pull_requests.time_to_merge` | Histogram (s) | — | Scheduler | PR creation → merge (merge time approximated by the poll time) |
| `label_swap_remove_exhausted_total` | Counter | `label`, `identifier` | API, Scheduler | Label swaps that could not remove the old `agent:*` label after 3 attempts (dual-label state) |
| `github.api.requests` | Counter | `operation`, `outcome` | API, Scheduler, Job Controller | GitHub API attempts, retries included. `outcome`: `success`, `not_found`, `rate_limited`, `error` |
| `github.rate_limit.remaining` | ObservableGauge | `resource` (`core`, `graphql`) | API, Scheduler, Job Controller | Remaining rate-limit quota; only emitted after the process made a GitHub call |
| `pipeline.notifications.deliveries` | Counter | `event`, `target`, `scope`, `outcome` | API | Notification deliveries (unit `{delivery}`): one per event and destination, at its end, retries included in the one count. `outcome`: `delivered`, `failed`, `rejected`, `rate_limited`. See [Notifications](#notifications) |
| `pipeline.notifications.dropped` | Counter | `event`, `reason` | API | Notifications not sent (unit `{event}`), one per event: `reason` `queue_full` (the replica's queue of 500 was full) or `shutdown` (still queued when the replica stopped). See [Notifications](#notifications) |

### Agent connections and hub metrics

| Metric | Type | Tags | Description |
|--------|------|------|-------------|
| `agent.jobs.active` | ObservableGauge | — | Agent jobs currently executing, polled from the agent registry by the Scheduler leader |
| `agent.connections.total` | ObservableGauge | — | Agents registered with the hub, polled from the agent registry by the Scheduler leader |
| `agent.hub.auth_rejections` | Counter | `reason` | Hub calls rejected: `reconnect_race`, `not_registered`, `job_mismatch`. A `DeregisterAgent` from a connection that is not registered is skipped, not rejected. Emitted by API. |
| `token_vending.failures` | Counter | — | Token vending failures. Emitted by API. |
| `token_vending.scope_refused` | Counter | `permission` | Token refreshes that asked for a permission the run may not have, and got the token without it. Today `permission` is always `issues`. Expected value 0: a non-zero value means a job asked for something the pipeline's own code never asks for on that run. Emitted by API. |

A refused git credentials callback is a log line, since agents record no metrics: `Refused git credentials for remote host {RefusedRemoteHost}` at Warning. It means a git operation in the workspace pointed at a server other than the repository's provider. No credentials were sent. On the code repository the run fails with a message that says so. Elsewhere, the operation's usual failure handling applies.

When External CI fails on a completed run, the pipeline may re-run CI once on unchanged code before starting a fix round. That re-run emits the Information log line `Pipeline {RunId} CI re-run on unchanged code: {Result}` (`Result` is `passed` or `failed`) and adds one `pre_pr` sample to `pipeline.run.ci.wait`, also for a re-run during post-PR CI.

### Tag Schema

| Tag | Values | Description |
|-----|--------|-------------|
| `run_type` | `implementation`, `review`, `rework`, `decomposition`, `decompositionanalysis`, `consolidation`, `triage` | Lowercase run type, from `PipelineRunEntity.RunType` (falls back to `WorkItemEntity.TaskType`) |
| `outcome` | `cancelled`, `conflict_restart`, `needs_refinement`, `wont_do`, `requeued`, `pr_created`, `draft_pr`, `succeeded`, `timeout`, `failed` | Terminal run outcome — see [Outcome mapping](#outcome-mapping) |
| `failure_reason` | `none`, `timeout`, `infrastructure_failure`, `agent_error`, `token_refresh_failure`, `exit_code_failure`, `quality_gate_exhausted`, `gate_rejected`, `provider_unavailable` | Snake-case `FailureReason`; `none` for every non-failure outcome |
| `pipeline.project_name` | project display name | From the run's `PipelineRuns` row, or else the WorkItem's project. `unknown` only when neither resolves, which includes work that belongs to no project, such as the review of a global brain |
| `step` | `PipelineStep` enum name | PascalCase, only on `pipeline.run.step.duration` |
| `phase` | `analysis`, `analysis_review`, `codegen`, `review`, `quality_gate`, `acceptance_criteria`, `pr_description`, `reflection`, `decomposition`, `other` | One closed set for every `phase` tag and the `pipeline.phase` span attribute — see [Phase normalization](#phase-normalization) |
| `provider` | `kiro`, `opencode`, `claude`, `unknown` | Agent provider; anything else is recorded as `unknown`. On `pipeline.run.outcomes` it is the tool of the pinned route |
| `model` | model name, or `auto` | On `pipeline.run.tokens`, `pipeline.run.cost_usd`, `pipeline.run.agent_time` and `pipeline.run.agent_sessions`: the phase's own model when set, otherwise the run's pinned route model (`unknown` for work created before agent routing); on `pipeline.run.outcomes` the pinned route's model (`unknown` for work created before agent routing) |
| `task_type` | `Implementation`, `Review`, `Rework`, `Decomposition`, `Triage`, `Consolidation` | On `pipeline.routing.refusals` and `pipeline.routing.fallbacks` |
| `reason` | `no_route`, `profile_unavailable`, `no_tool`, `template_changed`, `config_collision` | On `pipeline.routing.refusals`. On `pipeline.routing.fallbacks` the values are `quota_exhausted`, `auth_failed`, `usage_threshold` and `manual` (only the first two for a switch inside a run). `workdistribution.dispatch.attempts` and `workdistribution.chat.launch_refusals` have their own `reason` sets |
| `from_credential` / `to_credential` | `kiro`, `claude-subscription`, `claude-api-key`, `opencode`, `opencode:<backend>`, `unknown` | Only on `pipeline.routing.fallbacks` |
| `credential` | `kiro`, `claude-subscription`, `claude-api-key`, `opencode`, `opencode:<backend>` | Only on `pipeline.agent_credential.*` |
| `token_type` | `input`, `output`, `reasoning`, `cache_read`, `cache_write` | Only on `pipeline.run.token_usage` |
| `billing` | `api`, `subscription`, `unknown` | Only on `pipeline.run.billing_cost_usd` |
| `gate` / `infrastructure_failure` | `compilation`, `tests`, `external_ci` / `true`, `false` | Only on `pipeline.run.quality_gate.results`; an infrastructure failure is an OOM or container kill rather than a code failure |
| `stage` | `pre_pr`, `post_pr` / `claim` / `dispatch`, `in_run` | `pre_pr`, `post_pr` on `pipeline.run.ci.wait`; `claim` on `pipeline.routing.refusals`; `dispatch`, `in_run` on `pipeline.routing.fallbacks` |
| `kind` | `stall_kill`, `process_death`, `process_timeout` / `run`, `chat` | `stall_kill`, `process_death`, `process_timeout` on `pipeline.run.agent_stalls`; `run`, `chat` on `workdistribution.agents.running` |
| `source` | `helm`, `ui` / `auto`, `manual`, `reset` | `helm`, `ui` on `workdistribution.agents.limit` (where the limit that applies is set); `auto`, `manual`, `reset` on `pipeline.agent_credential.*` |
| `repo_provider_id` | provider config UUID | Only on `pipeline.housekeeping.*` |
| `event` | `run.failed`, `run.needs_refinement`, `run.pr_ready`, `plan.ready`, `triage.needs_you`, `credential.paused`, `credential.resumed`, `test` | Only on `pipeline.notifications.*`; `test` is a "Send test" from a settings page |
| `target` / `scope` | `teams`, `discord` / `global`, `project` | Only on `pipeline.notifications.deliveries` |
| `outcome` (notifications) | `delivered`, `failed`, `rejected`, `rate_limited` | On `pipeline.notifications.deliveries`, instead of the run outcomes above |
| `reason` (notifications) | `queue_full`, `shutdown` | On `pipeline.notifications.dropped` |

#### Outcome mapping

`outcome` is decided by `RunOutcomeResolver.Resolve` (`src/CodingAgent.Contracts/Models/RunOutcomeResolver.cs`) from the deserialized `JobCompletionPayload`, `request.Status` and `FailureReason`, and mapped to the tag below:

| Priority | Condition | `outcome` | `failure_reason` |
|----------|-----------|-----------|-----------------|
| 1 | `status == Cancelled` | `cancelled` | `none` |
| 2 | `payload.FinalStep == ConflictRestart` | `conflict_restart` | `none` |
| 3 | `payload.AnalysisRecommendation == WontDo` | `wont_do` | `none` |
| 4 | `payload.AnalysisRecommendation == NotReady` | `needs_refinement` | `none` |
| 4a | `failureReason == ProviderUnavailable` | `requeued` | `provider_unavailable` |
| 5 | `payload.PullRequestUrl` set, `!IsDraftPr` and `status == Succeeded` | `pr_created` | `none` |
| 6 | `payload.PullRequestUrl` set and `IsDraftPr` | `draft_pr` | `none` |
| 7 | `failureReason == Timeout` | `timeout` | `timeout` |
| 8 | `status == Succeeded` | `succeeded` | `none` |
| 9 | fallthrough | `failed` | snake_case `FailureReason` or `none` |

`needs_refinement` and `wont_do` both carry `FailureReason.GateRejected` (set by `AgentPhaseExecutor`) and arrive as `Succeeded` (older agents sent `needs_refinement` as `Failed`); checking `AnalysisRecommendation` first forces `failure_reason=none` for them.

Hub-completed runs (where the agent's SignalR connection reports terminal status before the HTTP callback) emit only `succeeded`, `failed` (with a `failure_reason` tag), `timeout`, `cancelled` or `requeued`; PR-specific outcomes (`pr_created`, `draft_pr`, `wont_do`, `needs_refinement`, `conflict_restart`) are available only via the HTTP completion path.

`requeued` (spec 056) is recorded on every completion path when an agent reports that its credential's quota is used up or its login was rejected: the run ends, the credential is paused and the same work is queued again as a new work item. It wins over a pull request an external CI step opened. The ended item counts once as `requeued`; the new item counts its own outcome when it ends. A run that switches to its same-image fallback is not ended or queued again at that point: the refused call is repeated on the fallback, and the API moves the item and pauses the refused credential (see [Fallback routes](#fallback-routes)).

#### Phase normalization

`PipelineTelemetry.NormalizeRunPhase` maps the raw phase key of an agent invocation (the `PhaseBreakdown` key) onto the closed `phase` set. Invocations without a phase key are mapped from their description by `NormalizePhaseDescription`.

| Raw phase key | `phase` |
|---------------|---------|
| `analysis` | `analysis` |
| `analysis_review` | `analysis_review` |
| `codegen`, `code_gen`, `code generation` | `codegen` |
| `review`, `code_review`, `review_{reviewer}`, `review_summary`, `follow_up_{reviewer}`, `fix`, `fix_critical`, `fix_warnings` (review fix iterations) | `review` |
| `quality_gate` (quality gate fix agent and gate processes), `qgc_retry_agent` (older agents) | `quality_gate` |
| `acceptance_criteria` | `acceptance_criteria` |
| `pr_description` | `pr_description` |
| `reflection` | `reflection` |
| `decomposition`, `decomposition_*` | `decomposition` |
| `{phase}_fallback` (calls of a phase paid another way after an in-run switch between the Claude subscription and the API key) | the value of `{phase}` |
| anything else, empty, null (incl. `unknown` from older agents, `cleanup`, the run feedback call `feedback`, and the triage phases `triage`, `triage_review`, `triage_refinement`, which `run_type=triage` already separates) | `other` |

#### Counting events exactly

Counters are not seeded at startup. Seeding every closed-tag combination with `Add(0)` produced about 1,600 zero-value series per API replica and about 200 per Scheduler and Web replica. Every restart created them again under a new `service_instance_id`, and Grafana Cloud kept counting the old copies for 1–3 h, so the daily deploy pushed the stack over its in-memory series limit and metrics were dropped for hours. Do not add `Add(0)` seeding for new counters.

`increase()` and `rate()` miss the first increment of a series that starts in a new process. To count events exactly, take each instance's maximum in the window minus its value at the window start, which is 0 for a series that started inside the window:

```promql
sum by (outcome) (
  max by (run_type, outcome, failure_reason, pipeline_project_name, provider, model, service_instance_id) (max_over_time(pipeline_run_outcomes_total[$__range]))
  - (
    max by (run_type, outcome, failure_reason, pipeline_project_name, provider, model, service_instance_id) (last_over_time(pipeline_run_outcomes_total[6h] offset $__range))
    or
    max by (run_type, outcome, failure_reason, pipeline_project_name, provider, model, service_instance_id) (max_over_time(pipeline_run_outcomes_total[$__range])) * 0
  )
)
```

The inner `max by (…, service_instance_id)` must list every tag of the counter. It only merges the copies of one instance that arrive with and without `k8s_*` labels.

#### Histogram buckets

| Metric | Boundaries |
|--------|-----------|
| `pipeline.run.duration` (s) | 60, 300, 600, 1200, 1800, 2700, 3600, 5400, 7200, 10800, 14400, 21600, 28800, 43200 |
| `pipeline.run.step.duration` (s) | 5, 15, 30, 60, 120, 300, 600, 900, 1200, 1800, 2700, 3600, 5400, 7200, 10800 |
| `pipeline.run.ci.wait` (s) | 60, 300, 600, 900, 1800, 3600, 7200, 14400 |
| `pipeline.run.rate_limit_utilization` | 0.1, 0.25, 0.5, 0.75, 0.9, 0.95, 1.0 |
| `pipeline.run.context_peak_tokens` | 32000, 64000, 128000, 200000, 400000, 1000000 |
| `pipeline.run.context_peak_utilization` | 0.25, 0.5, 0.75, 0.9, 1.0 |
| `pipeline.pull_requests.time_to_merge` (s) | 300, 600, 1800, 3600, 7200, 14400, 28800, 43200, 86400, 172800, 345600, 604800 |
| `workdistribution.dispatch_latency_seconds` | 5, 10, 30, 60, 120, 300, 600, 900, 1800, 3600, 7200, 14400, 28800, 43200, 86400 |
| `workdistribution.timeout_execution_age_seconds` | 30, 60, 120, 300, 600, 900, 1200, 1800, 2700, 3600, 5400, 7200, 10800, 14400, 18000, 21600 |
| `workdistribution.pod_start_seconds` | 5, 10, 20, 30, 60, 120, 300, 600 |

The chat histograms use the SDK's default buckets.

### Prompt Cache and Per-Phase Token Data

Each `PipelineRun` accumulates token and cost data beyond the simple totals. This richer data is available on `PipelineRunSummary` objects returned by `GET /api/pipeline-runs` and `GET /api/export/runs.json`, and is shown on the Run page.

| Field | Description |
|-------|-------------|
| `CacheReadTokens` | Tokens served from the upstream LLM's prompt cache across all agent invocations in this run |
| `CacheWriteTokens` | Tokens written into the prompt cache across all agent invocations in this run |

Cache token fields are populated for **OpenCode** and **Claude Code** agents. Kiro CLI does not report token or cost data at all (verified 2026-09-29: `KiroCliAgentProvider` returns `Usage = null` and `Cost = null`), so `pipeline.run.tokens` and `pipeline.run.cost_usd` stay at zero for Kiro runs while `agent_sessions` and `agent_time` (measured by the agent harness) are populated.

A phase without its own provider or model (adversarial review and refinement calls, consolidation calls) is tagged with the run's route; consolidation usage is recorded from the agent's HTTP completion.

**Claude Code usage:** the provider reads the `result` event of `claude -p --output-format stream-json` and reports, per call, input / output / reasoning / cache tokens, the CLI's cost estimate (`total_cost_usd`), turns, API time, web searches, a per-model breakdown and subscription rate-limit readings (`rate_limit_event`). A resumed session reports the whole conversation's totals, so the provider subtracts what it saw at the end of the previous call. The per-model breakdown and rate-limit readings are logged per call (`Claude Code model usage` / `Claude Code rate limit` log lines); the totals feed the counters above.

`PipelineRunSummary.PhaseBreakdown` is keyed by the raw phase key (e.g. `analysis`, `codegen`, `review_correctness`, `quality_gate`). Each entry carries `Tokens` and `Cost`; the Run page (`/runs/{id}`) renders it as the "Cost & token breakdown" table. It is `null` for runs recorded before the feature existed. The run page also shows the tool calls per server ("MCP & web tools") and per phase (the "Tools" column).

### MCP tool calls

Each phase entry in `PipelineRunSummary.PhaseBreakdown` also carries:

- **`ToolCalls`** — a `Dictionary<string, McpCallCounts>` keyed by `server/tool` (e.g. `"sonarqube/get_issues"`, `"web/search"`). Each value holds the total call count and the count of failed calls split by cause: `FailedConnection`, `FailedAuth`, `FailedOther`, `FailedUnknown`. Built-in web tools use the `web` server prefix (`web/search`, `web/fetch`). Built-in file and shell tools are not counted.
- **`UnavailableMcpServers`** — a `Dictionary<string, string>` mapping server name to a `McpServerStatuses` value (`"failed"` or `"needs-auth"`).

`PipelineRunSummary.McpServers` holds the names of the MCP servers that were configured (and enabled) for the run, regardless of whether they were called. This lets the UI show a server that was configured but never called.

**Claude Code** populates these fields from `tool_use` blocks in `assistant` events (calls), `tool_result` blocks in `user` events (failures), and the `mcp_servers` array of the `init` system event (unavailable servers).

Agent pods emit two Warning log lines (Kiro only the first, because it reports no server status):

| Event | Message template | Properties |
|---|---|---|
| Failed MCP call | `MCP call failed: {McpServer}/{McpTool} ({McpFailureCategory}): {McpError}` | `McpServer`, `McpTool`, `McpFailureCategory`, `McpError` |
| Unavailable server | `MCP server unavailable: {McpServer} ({McpServerStatus})` | `McpServer`, `McpServerStatus` |

`McpError` is masked (project and repository secrets and the MCP servers' credentials replaced with `***`) and cut to 200 characters before logging.

**Kiro** populates `ToolCalls` from kiro-cli's stderr `[tool]` lines. Limitations: the CLI reports no failure reason (all failures count as `FailedUnknown`); status lines carry no call ID, so a failure is only attributed to a key when exactly one call was outstanding at the time (parallel calls are counted but not attributed); `UnavailableMcpServers` is always null for Kiro.

**LogQL example** — total failed calls by server and cause over 24 hours:

```logql
sum by (McpServer, McpFailureCategory) (count_over_time({service_name="coding-agent-worker"} |= "MCP call failed" [24h]))
```

There is no metric for tool calls, to keep active series low.

The **Attention page** (`/attention`) surfaces MCP server health automatically. For each server, the pipeline examines the runs loaded by the page (newest first). The first run that is not neutral (i.e., the server was either called or unavailable) determines the outcome: if that run shows the server as unavailable in any phase, or shows every call failing with a non-"other" cause (connection, auth, or unknown), the server appears in an "MCP servers" card with the reason and the count of consecutive problem runs. A server is removed from the card as soon as a newer OK run exists for it.

**OpenCode** sources tool-call data from the call session's `session.tool.*` events on `GET /api/event` (call counts and error texts; a Code Mode `execute` call adds the nested calls in its `metadata.toolCalls`) and server statuses from `GET /api/mcp` for the workspace; when that is unavailable the provider falls back to the configured server names in `McpConfigPath` (`mcp.servers`, or a v1-shaped `mcp`) to perform tool-key matching. A subagent's tokens and cost are counted in the call's: the provider reads every descendant session (GET /api/session?parentID=…) and adds its usage since the last read. Its tool calls stay on its child session and are not counted.

### LLM Usage Telemetry Architecture

1. **Agent side** — `AgentStallMonitor.ExecuteWithMonitoringAsync` creates a per-invocation span (see "Session Spans" below) and adds the session count and elapsed time to `PipelineRun.Metrics.PhaseBreakdown` under the invocation's phase key. The calling phase executors add the tokens and cost with `AccumulateTokenUsage` under the same key.
2. **Wire** — `LocalPipelineExecutor.BuildPayloadBase` converts `PhaseBreakdown` into `JobCompletionPayload.PhaseBreakdown` for transmission to the API. The API copies it onto its own run in `JobCompletionMapper` and keeps it in the Redis run hash (`phaseBreakdown`), so it reaches `PipelineRunSummary.PhaseBreakdown`.
3. **API side** — `WorkItemStatusTransitionService.EmitTerminalStatusTelemetryAsync` reads the breakdown and records the `pipeline.run.*` usage counters with the normalized `phase` tag.

### Session Spans (GenAI Semantic Conventions)

Every agent CLI invocation of a pipeline step, except the feedback collection, creates a child span of the current step span. Consolidation and chat calls create none (the `BrainConsolidation.*` and `RefactoringDetection.*` spans cover the consolidation calls). The span carries:

| Attribute | Value |
|-----------|-------|
| span name | `invoke_agent {phase}` (e.g. `invoke_agent review`) |
| `gen_ai.operation.name` | `invoke_agent` |
| `gen_ai.provider.name` | `kiro`, `opencode` or `claude` |
| `gen_ai.request.model` | model name if configured, omitted otherwise |
| `gen_ai.response.model` | the model the tool reported it ran (Claude Code's `system`/`init` event); omitted for Kiro and OpenCode, which report none |
| `pipeline.phase` | normalized phase (same value as the metric `phase` tag) |
| `pipeline.phase_key` | raw phase key (e.g. `review_correctness`), when the caller passes one |
| `agent.session.resumed` | `true` if `UseResume=true` or `ResumeSessionId` is set |
| `agent.exit_code` | integer exit code from the CLI process |
| `gen_ai.usage.input_tokens` / `gen_ai.usage.output_tokens` | OpenCode and Claude Code; omitted for Kiro |
| `gen_ai.usage.total_tokens`, `gen_ai.usage.reasoning_tokens`, `gen_ai.usage.cache_read_input_tokens`, `gen_ai.usage.cache_creation_input_tokens` | when > 0 |
| `agent.cost_usd` | provider-reported cost when known |
| `agent.billing` / `agent.turns` / `agent.api_duration_s` / `agent.web_search_requests` | Claude Code usage details; OpenCode sets `agent.turns` too |
| `agent.error_category` | Category of a provider-side failure (rate limit, overload, rejected login, used-up quota, misconfiguration); all providers, absent otherwise |
| `agent.context.peak_tokens` / `agent.context.window_tokens` | Largest context one model call sent in the session, and the model's context window; when the provider reports them (peak: Claude Code, OpenCode, Kiro; window: Claude Code, Kiro) |
| `agent.context.start_tokens` / `agent.context.end_tokens` | Context of the session's first model call (prompt plus resumed history) and of its last one (roughly what a resumed next session starts from). Claude Code and OpenCode, main conversation only. Compare them across a trace's session spans to see where context grows; they are not aggregated into metrics |
| `agent.provider_retry` | Retry number (1–30) when the call was sent again after a provider rate limit or overload; absent on the first attempt |

Stall events and the in-run fallback switch are recorded as span events:

| Event name | When | Tags |
|------------|------|------|
| `agent.stall_warning` | agent silence exceeds `stallWarningInterval` | `silence_minutes` |
| `agent.stall_kill` | agent killed due to silence timeout | `silence_minutes`, `kill_timeout_minutes` |
| `agent.process_death` | agent process died unexpectedly | `pid` |
| `agent.fallback_switch` | an agent call was refused and the run switched to its same-image fallback; on the call's `invoke_agent {phase}` span, or, for a call that starts none (consolidation, run feedback), on the surrounding span with `pipeline.phase` `unknown` | `gen_ai.request.model` (the fallback's model), `pipeline.phase`; no credential tags |

Stall kills and process deaths are also reported to the API, which records `pipeline.run.agent_stalls`.

### Reliable sources by use case

| Use case | Query |
|----------|-------|
| Terminal runs by outcome | `sum by (outcome) (increase(pipeline_run_outcomes_total[24h]))` |
| Failed runs (alerts) | `sum(rate(pipeline_run_outcomes_total{outcome=~"failed\|timeout"}[5m]))` |
| Run duration percentiles | `pipeline_run_duration_seconds` |
| Step duration percentiles | `pipeline_run_step_duration_seconds{step=...}` |
| Sub-issues created/failed | `increase(pipeline_run_sub_issues_total[24h])` |
| Brain update rates | `increase(pipeline_run_brain_updates_total[24h])` |

**Removed metrics.** `workdistribution.workitems_terminated` and `workdistribution.job_execution_duration_seconds` recorded the same transition as `pipeline.run.outcomes` / `pipeline.run.duration` and were removed; use the `pipeline.run.*` pair. The agent-side `quality_gate.*` (`retries`, `duration`, `evaluations`, `process.*`, `stall.*`, `external_ci.duration`, `post_pr_ci.duration`), `agent.heartbeat.failures`, `agent.reconnections`, `agent.signalr.failures` and `brain.push.retries` instruments were removed because agent pods export no metrics, so none of them ever reached Prometheus after issue #2980; `pipeline.run.quality_gate.results`, `pipeline.run.agent_stalls` and `pipeline.run.ci.wait` are the API-side replacements. `consolidation.dispatch.permanent_failures` was removed because the API no longer refuses work at creation (spec 056); work without a job template waits and counts as `reason="no_template"` on `workdistribution.dispatch.attempts`.

### Alerts

The Helm chart defines its alert rules in `helm/coding-agent-automation/templates/prometheusrules.yaml`. They render only when `monitoring.prometheusRules.enabled` is `true` (default `false`) and need the Prometheus Operator, which provides the `PrometheusRule` resource. A deployment that sends its metrics to Grafana Cloud and alerts there must create the same rules in Grafana Cloud: that is outside this repository.

| Alert | Expression | For | Severity | Fires when |
|-------|------------|-----|----------|------------|
| `WorkItemNoJobTemplate` | `sum(increase(workdistribution_dispatch_attempts_total{reason="no_template"}[10m])) > 0` | 10m | `warning` | The dispatcher keeps deferring work because no job template matches an agent selector |

**`WorkItemNoJobTemplate` covers the permanent no-template case.** A work item's job template is the one of the agent profile its route names. A work item whose route names a profile on a job template the Helm values do not define waits with the hold `no_template` on every dispatch cycle and stays Pending. The templates come from `jobTemplates[]` in the Helm values and change only with a redeploy, so this does not clear by itself. It is not like a free credential PVC or a Kubernetes error, which the next cycle retries without an alert; the rule fires only after the deferrals have gone on for 10 minutes. It needs no threshold and no zero baseline: the dispatcher retries every cycle, so the series keeps incrementing after it first appears, and `increase()` over the window sees that. It counts items the dispatcher attempts in a cycle; items an operator must unblock come after all other queued work (spec 056), so a full queue can delay the first count.

The counter has no selector label. The Work page shows the job template and the profile in each waiting item's Waiting column, and the API logs the hold at Debug with `HoldReason` `no_template` and `HoldText`. To fix it, add a `jobTemplates[]` entry for that template and redeploy, point the agent profile at an existing job template (Settings → Agents → Profiles), or route the work to another profile (Settings → Agents → Routing): queued work picks up the change at its next dispatch (spec 056). The Agent Profiles page and the repository pages flag a profile whose job template the Helm values do not define.

**`WorkItemsPendingTooLong` only sees items that dispatch.** It is a quantile of `workdistribution_dispatch_latency_seconds`, which the API records when an item moves from Pending to Dispatched. An item that never dispatches never enters that histogram, so the alert cannot fire for it. The time an item waits behind an [agent limit](configuration.md#agent-capacity) counts once it dispatches, so lower limits and open chats make it and `DispatchLatencyHigh` fire more often. The same holds for work waiting for a paused credential or a route (spec 056): it counts once it dispatches, so a long pause makes both alerts fire after the resume; `workdistribution.pending.oldest_age_seconds` and the Work page show the wait while it lasts.

**There is no pending-age alert.** A threshold on `workdistribution.pending.oldest_age_seconds` would fire on waits that are not a fault: the lowest dispatch tier can wait many hours and then dispatch. The `no_template` counter is the signal for the permanent case.

**There is no routing refusal alert.** `pipeline.routing.refusals` has no alert rule; the [Routing](#routing) section shows how to find refusals.

**There is no label swap alert.** A label swap that cannot remove the old `agent:*` label logs a Warning with the label and the issue, and counts in `label_swap_remove_exhausted_total` (the swap to `agent:state:in-progress` at dispatch is retried instead and does not count). The Scheduler's label recovery sweep (every 30 minutes by default) keeps one label on an open issue that carries `agent:state:in-progress`, `agent:state:done`, `agent:state:error` or `agent:state:needs-refinement` next to a second status label. Other pairs on an issue stay until a person removes one, as does the old label on a pull request that has its final label; the loop ignores such a pull request either way.

<!-- NOTE [WARNING] The new paragraph says the swap to `agent:state:in-progress` at dispatch "is retried instead and does not count", which is false in the current code: agent pickup (`AgentHub.Registration.cs:48`) goes through `HubIssueOperations` to the non-strict `LabelService.SwapLabelAsync`, so an exhausted remove does increment `label_swap_remove_exhausted_total`, and the only retried, non-counting path (`LabelSwapService.SwapLabelWithRetryAsync`) has no caller under `src/`, so an operator would wrongly rule out dispatch when the counter rises; the issue dictates this sentence verbatim, so name the gap in the PR description or have the issue author correct it. -->

### Routing

Since spec 056 the API resolves a work item's agent route each time it dispatches the item and checks it again when an
agent claims it (see [Agent Routing](agent-routing.md)). A route that cannot run at dispatch makes the item **wait**: the
answer is `deferred` with the reason on `workdistribution.dispatch.attempts`, and the item carries the reason and text
as its hold (Work page, `GET /api/ui/work-items/pending`). Only the claim refuses, counted in `pipeline.routing.refusals`
with `stage` `claim`: `GET /api/work-items/{id}/assignment` answers `410` and the work item fails with the reason.

The span of `POST /api/work-items/{id}/dispatch` and the span of `GET /api/work-items/{id}/assignment` carry the route:

| Attribute | Value |
|-----------|-------|
| `pipeline.agent_profile` | The profile's display name |
| `pipeline.model` | The route's model; `auto` lets the tool choose |
| `pipeline.effort` | The route's effort; `auto` is the tool's default |
| `pipeline.route_source` | `repository`, `global task row`, `global default`. Runs of an earlier release show `routed at claim (earlier release)` or `routed at dispatch (earlier release)` |
| `pipeline.route_refusal` | Set on a refused claim instead, to the `reason` of `pipeline.routing.refusals`. The span status is Error with the refusal text |
| `pipeline.agent_credential` | The credential the route resolved to |
| `pipeline.hold_reason`, `pipeline.hold_text` | Set when the dispatch left the item waiting |
| `pipeline.route_fallback` | `true` when the dispatch routed the item to its row's fallback; absent otherwise. On the dispatch span and on the hub call that reports a switch inside a run, not on the assignment span |
| `pipeline.route_fallback_reason` | The pause reason of the main route's credential; on a switch inside a run, the failure category. On the same spans as `pipeline.route_fallback` |

The routing log lines (a new route pinned at dispatch, at Information only when it changed; a hold, at Debug; a refused claim; the warnings and summary of the configuration moves) carry structured properties, so Loki queries do not depend on the message text: `TaskType`, `WorkItemId`, `TemplateId`, `TemplateName`, `AgentProfileId`, `AgentProfile`, `Model`, `Effort`, `RouteSource`, `AgentSelector`, `Credential`, `HoldReason`, `HoldText`, `RefusalReason` (the counter's `reason`), `RefusalText`, and on the fallback lines `FallbackFrom`, `FallbackTo`, `FallbackStage` and `FallbackReason`. They never contain tool settings or MCP environment values. All refused claims:

```logql
{service_name="coding-agent-api"} | RefusalReason != "" | RefusalText != ""
```

`RefusalText` keeps out the refusals about [connections](#connections), which use `RefusalReason` too.

### Connections

There is no metric for connections. The API writes one log line per change and per refusal, with fixed property names and without addresses, names or credentials:

| Event | Log line |
|---|---|
| A connection was added, changed or deleted, moved with its repository or project, or got another owner | Information: `Connection {ConnectionId} ({ConnectionKind}, {ProviderType}) {ConnectionAction} by {User}, project {ProjectId}`. `ConnectionAction` is `added`, `changed`, `deleted`, `moved` or `owner changed`. `ProjectId` is the owner after the change (before a delete), or `global` |
| A project admin named a connection or a server they may not use | Warning: `Connection request refused: {RefusalReason} by {User}, project {ProjectId}`. `RefusalReason` is `foreign connection` or `server not allowed` |
| A job was refused because its repository or a connection is no longer in the project | Warning: `Work item refused: {RefusalReason} for {IssueIdentifier}, project {ProjectId}`. `RefusalReason` is `repository in another project` or `connection of another project` |
| A run that hit a quota is not queued again, because its repository or a connection left the project | The Warning above; the run ends with "Not queued again. The repository or one of its connections is no longer in this project." |
| An entry of `connections.allowedServers` is not a host or `host:port` | Warning at startup: `The entry {Server} of connections.allowedServers is not a host or host:port and is ignored` |

The changes of one connection:

```logql
{service_name="coding-agent-api"} | ConnectionId = "<id>" | ConnectionAction != ""
```

### Credential pauses

A credential is paused by an agent's report (its quota is used up or its login was rejected) or by an operator, and
resumed by an operator or when the pause's end time passes (spec 056; see
[Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses)). The signals:

| Signal | Where |
|---|---|
| Pause / resume | `pipeline.agent_credential.pauses` / `.resumes`; the log lines `Credential {Credential} paused: {PauseReason} ({PauseSource}) until {PausedUntil}; {PauseDetail}` and `Credential {Credential} resumed ({PauseSource}) by {User}` |
| Paused now | `pipeline.agent_credential.paused` (Scheduler leader), the Work and Fleet banners, `GET /api/ui/agent-credentials` |
| Work waiting for it | `workdistribution.dispatch.attempts{reason="credential_paused"}`; the item's hold on the Work page |
| A run that hit the limit | `pipeline.run.outcomes{outcome="requeued", failure_reason="provider_unavailable"}`; the span attribute `pipeline.provider_failure`; the log line `Requeued work item {WorkItemId} ({IssueIdentifier}) as {NewWorkItemId}: {Credential} {ProviderFailure} — {PauseDetail}`. The ended item is `Failed` with `ProviderUnavailable`; its history row says `Requeued: … paused — …`. A run that switches to its same-image fallback gives none of these at the switch; see [Fallback routes](#fallback-routes) |
| A refused chat | `workdistribution.chat.launch_refusals{reason="credential_paused"}` |
| A usage threshold reached | `pipeline.agent_credential.pauses{reason="usage_threshold"}`; the log line `Usage threshold reached: {PauseDetail}; new work waits until {PausedUntil} (reported by {Reporter})` (`Reporter` is "work item …", "a chat" or "a threshold change by …"). The run that reported it carries on. A threshold change that no window justifies any more ends the pause: `Usage threshold pause of {Credential} ended: no window is over its threshold after the change by {User}`. Each agent call's readings are logged on the worker as `Claude Code rate limit: window=…, status=…, utilization=…, resets_at=…` |
| A usage threshold changed | the log line `Usage threshold of the {Window} changed from {Old} % to {New} % by {User}` |

`PauseDetail` is the provider's line, masked (the run's secrets, the agent's credential variables and key-shaped
strings are replaced) and cut to 300 characters; an operator's note is cut to 200. All pauses of a day:

```logql
{service_name="coding-agent-api"} |= "Credential" | PauseReason != ""
```

No alert rule watches the pauses: the banner on Work and Fleet and the `credential.paused` message to the global notification destinations (see [Notifications](notifications.md)) are the notice, and the work waits rather than failing.

### Fallback routes

A route row can name a fallback that runs its work while a credential of the route is paused (spec 061; see
[Agent Routing — Fallback Routes](agent-routing.md#fallback-routes)). The signals:

| Signal | Where |
|---|---|
| Routed to the fallback at dispatch | `pipeline.routing.fallbacks{stage="dispatch"}`; the span attributes `pipeline.route_fallback` and `pipeline.route_fallback_reason`, with `pipeline.agent_credential` the chosen credential; the log line `Routed {TaskType} work item {WorkItemId} to fallback {AgentProfile} · {Model} · {Effort}: {FallbackFrom} paused ({FallbackReason}), {FallbackTo} available` |
| Switched inside the run | `pipeline.routing.fallbacks{stage="in_run"}`; the agent's span event `agent.fallback_switch`; the API's log line `Work item {WorkItemId} switched from {FallbackFrom} to {FallbackTo} at {Step}: {FallbackReason}`; the agent's log line `Switched to the fallback route with {Model} at {Step}: {FallbackReason}` (it has `FallbackStage`, but no `FallbackFrom` or `FallbackTo`) |
| Fallback paused too | `workdistribution.dispatch.attempts{reason="credential_paused"}`; the two-pause hold text on the item the dispatch tried |

The API's fallback lines:

```logql
{service_name="coding-agent-api"} | FallbackStage != ""
```

The agent's line is logged under `coding-agent-worker`, so this query does not return it.

No alert rule watches fallbacks; a dashboard panel "Fallbacks by task type and stage" is not added yet.

### Model lists

A model list update (spec 058; see [Agent Routing — Model Lists](agent-routing.md#model-lists)) starts a model-fetch
Job and stores the credential's list (all OpenCode backends share one list). A failed update leaves no run and no work
item behind, so these are its only signals:

| Signal | Where |
|---|---|
| Updates | `pipeline.model_list.updates` (API, unit `{update}`), tags `tool` (the list key: `kiro`, `claude-subscription`, `claude-api-key`, `opencode`), `outcome` (`updated`, `failed`) and `reason` (empty on success; `no_template`, `no_credential_pvc`, `start_lock`, `job_failed`, `not_scheduled`, `not_connected`, `no_answer`, `tool_error`, `no_models`, `cancelled`). One increment per update that reaches the tool's Job logic; a `409` (another update of the same list runs) is not counted |
| Span | `ModelList.Update` (API) with `gen_ai.provider.name` (the tool, `claude` for both Claude lists), `k8s.job.name`, `model_list.count`, `model_list.dropped`, `model_list.outcome`, `model_list.reason`, error status with the reason on failure; the fetch pod's `FetchModels` span joins the trace through `TRACEPARENT` |
| Log, update finished | `Model list update {Outcome}: {Tool} {ModelCount} models ({DroppedCount} dropped) via {JobName}` (Information) or `Model list update {Outcome}: {Tool} via {JobName}: {Reason} {Error}` (Warning). `Tool` is the list's credential, for example `claude-subscription` |
| Log, routing saved with unlisted models | `Routing saved with models not on their tool's list: {@UnlistedModels}`, a structured list of `{ Row, Tool, Model }` (`Tool` is the list's credential, for example `claude-subscription`); a repository save adds `TemplateId` |
| Log, Claude ran another model | `Claude Code ran {ReportedModel} instead of {RequestedModel}` (agent, Warning), when the model Claude Code reports does not start with a requested full model ID (a restriction such as `availableModels` applied); the session span carries `gen_ai.response.model` |

The dashboards' "by run type and model" panels group by the routed model, so an alias (`sonnet`) and its full ID
(`claude-sonnet-5-5`) show as two models.

### Notifications

The API sends notifications (spec 059; see [Notifications](notifications.md)). A failed delivery leaves no run behind,
so these are its signals:

| Signal | Where |
|---|---|
| Deliveries | `pipeline.notifications.deliveries` (API, unit `{delivery}`), tags `event` (the seven event keys and `test`), `target` (`teams`, `discord`), `scope` (`global`, `project`), `outcome` (`delivered`, `failed`, `rejected`, `rate_limited`). One increment per delivery (one event to one destination) at its end, after its retries. Teams counts as `delivered` when it accepted the message (`202`) |
| Dropped | `pipeline.notifications.dropped` (API, unit `{event}`), tags `event` and `reason` (`queue_full`, `shutdown`). One increment per event, not per destination |
| Span | `Notification.Deliver` (API), one per delivery, parented to the trace that recorded the change, with `notification.event`, `notification.target`, `notification.scope`, `notification.destination` (the destination's name), `notification.outcome`, `notification.attempts`, `http.response.status_code`, and `pipeline.project_name` for project events; status Error unless delivered. The HTTP client spans of these requests are not exported (see [Span Noise Filters](#span-noise-filters)) |
| Log, delivered | `Notification {NotificationEvent} to {NotificationDestination} ({NotificationTarget}, {NotificationScope}): {NotificationOutcome} after {Attempts} attempt(s)` (Information) |
| Log, not delivered | `Notification {NotificationEvent} to {NotificationDestination} ({NotificationTarget}, {NotificationScope}): {NotificationOutcome} {StatusCode} {Reason} after {Attempts} attempt(s)` (Warning) |
| Log, dropped | `Notification {NotificationEvent} dropped: {DropReason}` (Warning); at shutdown `Notification queue stopped with {Count} unsent notifications` (Warning) |
| Log, invalid global destination | `Notification destination {NotificationDestination} skipped: {Reason}` (Error, once at startup) |
| Last delivery | Settings → System → Notifications and the project page's Notifications tab |

The log lines also carry `ProjectId` and `RunId` (the work item's ID), `TriageId` or `Credential` when the event has
one. No log line, span attribute, metric tag or stored error contains a webhook URL. All deliveries that did not succeed:

```logql
{service_name="coding-agent-api"} | NotificationOutcome != "" | NotificationOutcome != "delivered"
```

Deliveries by event and outcome over a range, counted exactly (see [Counting events exactly](#counting-events-exactly)):

```promql
sum by (event, outcome) (
  max by (event, target, scope, outcome, service_instance_id) (max_over_time(pipeline_notifications_deliveries_total[$__range]))
  - (
    max by (event, target, scope, outcome, service_instance_id) (last_over_time(pipeline_notifications_deliveries_total[6h] offset $__range))
    or
    max by (event, target, scope, outcome, service_instance_id) (max_over_time(pipeline_notifications_deliveries_total[$__range])) * 0
  )
)
```

No alert rule watches the deliveries: a failed one shows in the counter, the log and the destination's last delivery.
Each API replica counts only its own deliveries; sum over replicas.

## Traces

### Span Noise Filters

Four high-volume span categories are kept out of the export (~70% of raw daily span volume). `OtelNoiseFilter` and `OtelNoiseSpanProcessor` (`src/CodingAgent.Infrastructure.Common/Telemetry/OtelNoiseFilter.cs`) are wired into every host: **API**, **Web**, **Scheduler**, **Job Controller** and the **agent**.

| Noise | What is dropped |
|-------|-----------------|
| Health-probe and polling endpoints | Server spans for the exact paths `/healthz`, `/readyz` and the browser's polls: the loop status `/api/ui/loop/status`, the API health `/api/ui/health`, the sidebar's agent counts `/api/ui/agents` and the session heartbeat `/bff/session`; sub-paths like `/healthz/detail` and `/api/ui/agents/credential-pool` are kept |
| Static client files | Server spans for the web host's `/_framework/*` (WebAssembly runtime and assemblies) and `/_content/*` files, any `.css`, `.js`, `.wasm` or `.woff2` file (including the `CodingAgent.Web.styles.css` bundle and the fonts), and `/favicon.svg` |
| Kubernetes API server calls | Client spans to `KUBERNETES_SERVICE_HOST` (in-cluster) or `kubernetes.default.svc`, mostly leader-election leases (~387k spans per day) |
| Chatty agent-hub spans | Hub methods ending in `/Heartbeat` or `/ReportOutputLines` |

They are dropped at two points:

- **When the span starts:** the instrumentation filters (`AspNetCoreTraceInstrumentationOptions.Filter`, `HttpClientTraceInstrumentationOptions.FilterHttpRequestMessage`) and `OtelNoiseSpanProcessor.OnStart` (by name). A probe request dropped here also keeps the spans it creates underneath out of the trace. For a poll the web host forwards, that covers the forwarder's client span, and the API gets a `traceparent` without the sampled flag, so it records no span either (`BffTelemetryTests`).
- **When the span ends:** `OtelNoiseSpanProcessor.OnEnd` checks the finished span's name and tags (`url.path` on server spans, `server.address` on client spans) and clears its `Recorded` flag, so the batch exporter skips it. This check does not depend on the instrumentation callbacks having run. The processor must be added **before** `AddOtlpExporter`, because processors run in the order they are added.

`OnEnd` also renames kept outbound HTTP spans from the bare method to `"{METHOD} {host}"` (e.g. `"GET api.github.com"`): host-level detail without path cardinality.

Notification webhook requests (spec 059) produce no HTTP client span: the request carries the option `NotificationHttp.Marker`, and `OtelNoiseFilter.FilterHttpClientRequest` drops it when it starts, because its `url.full` would carry the webhook token. The `Notification.Deliver` span carries the result instead. The HTTP client metrics still count these requests, by host only.

Custom spans come from the `CodingAgent.Pipeline` ActivitySource.

### Web UI Requests

The UI runs in the browser and calls only the web host, which forwards `/api/ui/**` and `/hubs/ui` to the API ([Authentication](authentication.md#the-web-host-and-the-browser-client)).

- **Traces:** each forwarded request has a server span on the web host (`coding-agent-web`, route `/api/ui/{**rest}` or `/hubs/ui`) with the forwarder's client span under it, and the trace continues into the API's server span. With Faro tracing on, the browser's fetch span starts the trace, so one trace covers browser → web host → API. The polls produce no span anywhere (see the noise table above).
- **Metrics:** the web host has no meter of its own. Its `http.server.request.duration` covers the forwarded traffic under the routes `/api/ui/{**rest}` and `/hubs/ui`; a failed forward shows there as `502` (API unreachable) or `504` (5 minutes without activity). For latency per API route, use `coding-agent-api`: the web host's `/api/ui/{**rest}` row is the same calls plus one hop.
- **Logs:** the web host's own logs (sign-in, forwarding errors, startup) go to Loki through Serilog, like every host's. The forwarder (`Yarp`) logs from Warning up: a failed forward (`502`, `504`) is logged, a call that succeeds or that the browser cancels is not. On the API, a call the browser aborts (it navigated away) ends as `499` and its request log line is Debug, not a `500` Warning. The UI's component logs stay in the browser console; only warnings and errors reach Grafana, through Faro.

### Trace Hierarchy

Each agent run's spans belong to the trace whose context is stored with the work item. The linkage is:

```
DispatchOrchestration (Scheduler loop), or the API request span of a dispatch from the UI
└── WorkItemAgent.Execute (K8s agent pod)
    └── ExecutePipeline
        ├── Step CloneRepository
        │   └── CloneRepository
        ├── Step VerifyBaseline
        │   └── VerifyBaseline
        ├── Step AnalyzeCode
        │   └── AnalyzeIssue
        ├── Step AwaitBaseline
        ├── Step GenerateCode
        │   └── GenerateCode
        ├── Step RunQualityGates
        │   └── RunQualityGates
        │       ├── QualityGate.Compilation
        │       ├── QualityGate.Tests
        │       ├── WaitForCi  (pre-PR external CI, pipeline.ci_path=pre_pr)
        │       ├── CreatePullRequest
        │       │   ├── GeneratePrDescription
        │       │   ├── Reflection
        │       │   ├── BrainSyncPostRun
        │       │   └── FeedbackCollection
        │       └── WaitForCi  (post-PR external CI, pipeline.ci_path=post_pr)
        └── PrePrCleanup
```

Every agent CLI call inside a step, except the feedback collection, adds an `invoke_agent {phase}` span (see [Session Spans](#session-spans-genai-semantic-conventions)).

**Span structure rules:**

- `PipelineStepRunner` creates one `Step {StepName}` span per step with `pipeline.step` and `pipeline.run_id` tags.
- Steps that start their own inner span (e.g. `CloneRepository`, `AnalyzeIssue`) nest that inner span inside the runner-created `Step` span — giving two span levels per step.
- Steps without an inner span (`FetchIssue`, `DetectRework`, `DownloadIssueImages`, etc.) have only the runner-created span.
- `VerifyBaseline` is a named inner span with `pipeline.run_id` and `pipeline.issue` tags.
- `WaitForCi` is emitted for both the pre-PR CI path (`QualityGateExecutor.RunExternalCiPollAsync`) and the post-PR CI path (`CiPollingCoordinator.WaitForPostPrCiAsync`). Tags: `pipeline.run_id`, `pipeline.run_type`, `pipeline.ci_path` (`pre_pr` or `post_pr`), `pipeline.ci_status`, `pipeline.ci_infra_retries`.
- `PrePrCleanup` is emitted by `PipelineCleanup.RunAsync` as a child of `ExecutePipeline`.

**Error status rules:**

- A step span (`Step X`) has Error status only when that step operation failed (unhandled exception from `ExecuteAsync`, or `TryCriticalAsync` failure).
- Non-critical failures (`TryNonCriticalAsync`) add an `exception` event with `pipeline.non_critical=true` to the current step span. The span status remains Unset — no Error.
- `ExecutePipeline` has Error status only when the run ends `PipelineStep.Failed`. All other terminal states (`Completed`, `ConflictRestart`, `PrMerged`, `PrClosed`, `Cancelled`) leave it Ok or Unset.

This is achieved by taking the W3C `traceparent` that the dispatch request carries (`DispatchOrchestration` or `TriggerConsolidation` for work the Scheduler starts, the UI's API request otherwise), or that of the creating API request when it carries none (triage) (`WorkItemEntityBuilder.BuildWorkItemEntity`), storing it in `WorkItemEntity.TraceParent`, and injecting it as the `TRACEPARENT` environment variable in the K8s Job (`DispatchLifecycleService.CreateK8sJobAsync` → `JobSpecBuilder.Build`). The agent process restores this context in `WorkItemAgentService.ExecuteAsync` and starts `WorkItemAgent.Execute` as a child.

### Scheduler Spans

The Scheduler emits spans only when actual work occurs — idle ticks produce no spans.

| Span Name | Tags | Emitter |
|-----------|------|---------|
| `Dispatch.Attempt` | `work_item_id`, `agent_selector`, `result`, `reason` (the API's answer reason, when it gave one, for example a hold reason) | `WorkItemDispatchLoop.DispatchItemAsync` (called from `PollAndDispatchAsync`) — one span per item dispatched; result is `Dispatched`, `PermanentRejection`, `Transient`, `GlobalLimitReached` (the all-agents limit is reached; the loop ends its cycle), plus `Cancelled` (shutdown) and `Exception` (unexpected client error) |
| `DispatchOrchestration` | — | `DispatchOrchestrationService` — an instant span per prepared dispatch, only when no other span is active. Its trace context is stored with the work item |
| `TriggerConsolidation` | — | `ConsolidationService.TriggerAsync` — the same for a consolidation run the Scheduler starts |
| `Loop.Enqueue` | `issue_identifier`, `template_name` | `DispatchScheduler.DispatchIssueRoundAsync` — one span per issue the closed loop enqueues |
| `Housekeeping.BranchUpdate` | `pr_number`, `repo_provider_id` | `HousekeepingService.UpdateAsync` — one span per PR branch update triggered |
| `Housekeeping.ConflictRework` | `issue_id`, `pr_number` | `IssueReworkService.TrySwapIssueToNextAsync` — one span per issue re-queued for rework due to merge conflict |
| `Housekeeping.BranchDelete` | `branch_name`, `issue_id` | `StaleBranchCleaner` — one span per stale agent branch it deletes; status Error when the deletion failed |

### JobController Spans

| Span Name | Tags | Emitter |
|-----------|------|---------|
| `Reconcile.JobFailed` | `work_item_id`, `failure_reason` | `ReconciliationLoop.HandleJobAsync` `case JobPhaseFailed:` branch — one span per K8s Job failure reconciled (NOT emitted for succeeded jobs) |
| `Reconcile.Timeout` | `work_item_id`, `agent_selector`, `timeout_seconds` | `ReconciliationLoop.EnforceTimeoutsAsync` — one span per Running WorkItem timed out |
| `Reconcile.DispatchedTimeout` | `work_item_id`, `agent_selector` | `ReconciliationLoop.EnforceDispatchedTimeoutAsync` — one span per Dispatched WorkItem with no live K8s Job timed out |
| `Reconcile.OrphanCleanup` | `job_name`, `orphan_reason`, `work_item_id`* | `ReconciliationLoop.CleanupOrphansAsync` — one span per orphaned K8s Job deleted |

\* `work_item_id` is only set when the `caa/work-item-id` label is present on the job.

### API Spans

| Span Name | Tags | Emitter |
|-----------|------|---------|
| `Hub.ReportJobCompleted` | `job_id`, `success` | `AgentJobLifecycleService.HandleJobCompletedAsync` — the agent's completion report |
| `TokenVending.GenerateToken` | — | `TokenVendingService` — GitHub App installation token minted for an agent |
| `Chat.Dispatch` | `agent_selector`, `dispatch_id`, `job_name`, `model`, `effort`, `provider_type`; the agent limit attributes below when refused | `ChatJobDispatcher.DispatchChatPodAsync` — chat pod start. Status Error `Agent limit reached` or `Agent count unavailable` when the launch is refused |
| `Chat.Terminate` | `agent_id`, `job_name`, `outcome` | `ChatJobDispatcher.TerminateChatSessionAsync` — chat pod stop on request; `ChatJobDispatcher.CloseIdleChatSessionAsync` — chat pod stop after the idle timeout. `outcome` is `clean` (the job ended within the grace period) or `force_delete` (it was deleted), from either method; `not_found_direct_delete` (no watcher for the session; no `job_name`), from the first only; `cancelled` (the wait was cancelled), from the second only |
| `Notification.Deliver` | `notification.event`, `notification.target`, `notification.scope`, `notification.destination`, `notification.outcome`, `notification.attempts`, `http.response.status_code`, `pipeline.project_name` (project events) | `NotificationDeliveryService` — one delivery of one event to one destination, retries included; parented to the trace that recorded the change. Status Error unless delivered |

The API has no span of its own around dispatch. When a work item is held by an agent limit, the ASP.NET Core server span of `POST /api/work-items/{id}/dispatch` gets these attributes; `Chat.Dispatch` gets them when a chat is refused by a Helm limit:

| Attribute | Value |
|-----------|-------|
| `workdistribution.agents.running` | The running agents the limit counted: the job template's for a template limit, all agents for the global limit |
| `workdistribution.agents.limit` | The limit that held the work item or refused the chat |
| `workdistribution.limit_scope` | `template`, `global` |
| `workdistribution.limit_source` | `helm`, `ui` (always `helm` on `Chat.Dispatch`) |

`workdistribution.agents.running` and `workdistribution.agents.limit` are also the names of the Scheduler's gauges. The gauges are emitted every 10 s for every template; the span attributes are set only on the one dispatch or chat launch that a limit stopped.

The API logs one Information line per held dispatch, `{CallerName}: {Scope} concurrency limit reached for selector {Selector} ({Current}/{Max}, {LimitSource}) — deferred`, and one per refused chat, ending `— chat refused`. `Scope` and `LimitSource` are lowercase, as on the spans, so `| Scope="global"` and `| LimitSource="ui"` filter them in Loki. A failed Job list logs the Warning `AgentStartGate: could not list the agent Jobs — no agent started`, and each saved change of a UI limit logs `Agent capacity limit {Key} changed from {Old} to {New} by {User}` (`Key` is `all` for the all-agents limit).

The API creates no span for the run itself; the run's trace is the agent's `WorkItemAgent.Execute` → `ExecutePipeline` tree, parented to the span whose trace context is stored with the work item (see [Trace Hierarchy](#trace-hierarchy)). The request spans of `POST /api/work-items/{id}/dispatch` and `GET /api/work-items/{id}/assignment` carry the route attributes (`pipeline.agent_profile`, `pipeline.model`, `pipeline.effort`, `pipeline.route_source`, or `pipeline.route_refusal`): see [Routing](#routing).

### Pipeline Spans

All emitted by the agent pod.

| Span Name | Tags | Emitter |
|-----------|------|---------|
| `ExecutePipeline` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.project_id`, `pipeline.project_name`, `pipeline.final_step`, `pipeline.agent_id`, `pipeline.failure_reason`, `pipeline.cancelled` | Top-level span wrapping the full pipeline execution (`LocalPipelineExecutor`). Error status set only when run ends `Failed`. |
| `invoke_agent {phase}` | see [Session Spans](#session-spans-genai-semantic-conventions) | One per agent CLI call of a pipeline step, except the feedback collection (`AgentStallMonitor`) |
| `Step {StepName}` | `pipeline.step`, `pipeline.run_id` | Runner-created span per step (emitted by `PipelineStepRunner`). Error status set on unhandled exception. Non-critical failures add exception event, no Error. |
| `CloneRepository` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.repository` | Repository clone into workspace (child of `Step CloneRepository`) |
| `VerifyBaseline` | `pipeline.run_id`, `pipeline.issue` | Agent health check + workspace baseline verification (child of `Step VerifyBaseline`). Error status set on fatal health-check failure only. Stays open after its parent step ended, until the baseline, which runs next to the analysis, has finished. |
| `CreateBranch` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.branch_name` | Branch creation or checkout |
| `SyncBrainPreRun` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.brain_sync.skipped`, `pipeline.brain.skills_result`, `pipeline.brain.skills_bytes`, `pipeline.brain.stack_labels`, `pipeline.brain.commit` (when known) | Brain repository sync (pre-run) |
| `RunEnvironmentSetup` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Environment setup commands |
| `CloneProjectRepositories` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Additional project repo clones |
| `CloneProjectReviewRepositories` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Additional project repo clones for review runs |
| `AnalyzeIssue` | `pipeline.run_id`, `pipeline.issue`, `pipeline.analysis.continue`, `pipeline.comments.total`, `pipeline.comments.unverified`, `pipeline.issue.author_verified` | Issue analysis (confidence gate) |
| `GenerateCode` | `pipeline.run_id`, `pipeline.issue`, `pipeline.is_rework` | Code generation / rework |
| `CheckDroppedIdentifiers` | `pipeline.run_id`, `pipeline.issue` | Check that identifiers the branch had added in force-resolved conflict files were re-applied during code generation (rework after a force-resolved rebase) |
| `RunQualityGates` | `pipeline.run_id`, `pipeline.issue` | Quality gate execution |
| `QualityGate.Compilation` | `gate_name` | Compilation command execution (child of `RunQualityGates`, or of `VerifyBaseline` for the workspace baseline) |
| `QualityGate.Tests` | `gate_name` | Test command execution (child of `RunQualityGates`, or of `VerifyBaseline` for the workspace baseline) |
| `WaitForCi` | `pipeline.run_id`, `pipeline.run_type`, `pipeline.ci_path`, `pipeline.ci_status`, `pipeline.ci_infra_retries` | External CI polling span. `pipeline.ci_path` is `pre_pr` (inside `RunExternalCiPollAsync`) or `post_pr` (inside `WaitForPostPrCiAsync`). |
| `ReviewCode` | `pipeline.run_id`, `pipeline.issue` | Multi-agent code review |
| `CodeReview.Iteration` | `pipeline.run_id`, `pipeline.issue`, `code_review.iteration`, `code_review.max_iterations`, `code_review.parallel` | Single code review iteration (child of ReviewCode). The review of fixes before the PR runs one more iteration (code_review.max_iterations 1) as a child of RunQualityGates. |
| `CodeReview.Agent` | `pipeline.run_id`, `pipeline.issue`, `code_review.agent_name`, `code_review.iteration`, `code_review.exit_code`, `code_review.findings_critical`, `code_review.findings_warning`, `code_review.findings_suggestion`, `code_review.has_findings_file` | Individual review agent execution (child of CodeReview.Iteration) |
| `CreatePullRequest` | `pipeline.run_id`, `pipeline.issue`, `pipeline.pr.is_draft` | PR creation, then the post-PR sequence (description, reflection, brain sync, feedback) |
| `GateConfigGuard` | `pipeline.run_id`, `pipeline.pr.guard_result` | Quality-gate configuration check on the PR's changed files. A child of `CreatePullRequest`, or of the post-PR CI retry. |
| `GeneratePrDescription` | `pipeline.run_id` | Agent-generated PR description |
| `PostReviewFindings` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Posting review findings to PR |
| `PrepareRework` | `pipeline.run_id`, `pipeline.issue`, `pipeline.pr_number` | First step of a PR rework run (`agent:rework`): reads the pull request and its comments, and ends the run when it has nothing to do |
| `GenerateRework` | `pipeline.run_id`, `pipeline.issue`, `pipeline.rework.changed` | The agent makes the changes the comments ask for |
| `FinalizeRework` | `pipeline.run_id`, `pipeline.issue` | Pushes a PR rework's changes and posts its comment on the pull request |
| `WritePrConversationContext` | `pipeline.run_id`, `pipeline.issue`, `pipeline.pr_number`, `pipeline.comments.total`, `pipeline.comments.unverified` | Writing PR conversation context to workspace |
| `WriteLinkedIssueContext` | `pipeline.run_id`, `pipeline.issue`, `pipeline.linked_issues.count` | Writing an implementation run's linked issues to the workspace (only when there are any) |
| `ExtractLinkedIssues` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.comments.total`, `pipeline.comments.unverified`, `pipeline.issue.author_verified` | Extracting linked issues from PR |
| `Decomposition` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.comments.total`, `pipeline.comments.unverified`, `pipeline.issue.author_verified` | Sub-issue generation (Phase 2) |
| `DecompositionAnalysis` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.comments.total`, `pipeline.comments.unverified`, `pipeline.issue.author_verified` | Epic analysis (Phase 1) |
| `PostDecompositionPlan` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Posting decomposition plan comment |
| `PostDecompositionSummary` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Posting creation summary comment |
| `CreateSubIssues` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Creating sub-issues on GitHub |
| `WriteEpicParts` | `pipeline.run_id` | Writing the sub-issues of the epic that is reviewed to the workspace |
| `EpicReview` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.comments.total`, `pipeline.comments.unverified`, `pipeline.issue.author_verified` | Epic review (Phase 3): the review and the check of it |
| `PostEpicReview` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type`, `pipeline.epic_review.outcome`, `pipeline.epic_review.goals`, `pipeline.epic_review.goals_met` | Posting the epic review comment and setting the label |
| `WriteTriageContext` | `pipeline.run_id`, `pipeline.comments.total`, `pipeline.comments.unverified`, `pipeline.issue.author_verified` | Writing the triage context to the workspace |
| `TriageInvestigation` | `pipeline.run_id`, `pipeline.issue`, `pipeline.run_type` | Triage investigation (root cause analysis) |
| `ReportTriageResult` | `pipeline.run_id`, `pipeline.issue` | Reporting the triage result to the API |
| `Reflection` | `pipeline.run_id`, `pipeline.brain.candidates_kept`, `pipeline.brain.candidates_dropped` | Post-PR reflection prompt |
| `BrainSyncPostRun` | `pipeline.run_id`, `pipeline.brain.inbox_bytes`, `pipeline.brain.evidence_attempts`, `pipeline.brain.push_result` (`pushed`, `failed`) | Writing the run's brain inbox file |
| `FeedbackCollection` | `pipeline.run_id` | Structured feedback collection |
| `PrePrCleanup` | `pipeline.run_id` | Workspace deletion + reporter disposal (child of ExecutePipeline, emitted by `PipelineCleanup.RunAsync`) |
| `WorkItemAgent.Execute` | `work_item_id`, `agent_id` | Top-level span for K8s work-item agent lifecycle (connect, execute, report). Parent is the span whose trace context is stored with the work item (via the TRACEPARENT env var). |
| `ExecuteConsolidation` | `pipeline.run_id`, `pipeline.consolidation_type` | Top-level span wrapping a consolidation run (brain or refactoring) |
| `BrainConsolidation.Clone` | `pipeline.run_id` | Brain repo clone during consolidation |
| `BrainConsolidation.AgentExecution` | `pipeline.run_id` | Main agent LLM call for brain consolidation |
| `BrainConsolidation.DiffGeneration` | `pipeline.run_id` | Diff summary agent call (LLM execution) |
| `BrainConsolidation.AdversarialReview` | `pipeline.run_id` | Adversarial review of brain consolidation |
| `BrainConsolidation.Repair` | `pipeline.run_id` | One repair round, when the validation refuses the review for a reason the agent can fix |
| `BrainConsolidation.Commit` | `pipeline.run_id` | Committing brain consolidation changes |
| `BrainConsolidation.Push` | `pipeline.run_id` | Pushing brain consolidation changes |
| `RefactoringDetection.Clone` | `pipeline.run_id` | Code repo clone for refactoring detection |
| `RefactoringDetection.HotspotAnalysis` | `pipeline.run_id` | Git hotspot analysis |
| `RefactoringDetection.Phase0.ContextExtraction` | `pipeline.run_id` | Project convention extraction |
| `RefactoringDetection.Phase1.StructuralDebt` | `pipeline.run_id` | Structural debt detection agent (one of four parallel detection agents) |
| `RefactoringDetection.Phase1.Correctness` | `pipeline.run_id` | Correctness detection agent (one of four parallel detection agents) |
| `RefactoringDetection.Phase1.DesignConsistency` | `pipeline.run_id` | Design consistency detection agent (one of four parallel detection agents) |
| `RefactoringDetection.Phase1.TestGaps` | `pipeline.run_id` | Test gap detection agent (one of four parallel detection agents) |
| `RefactoringDetection.Phase2a.Structural` | `pipeline.run_id` | Per-file scoring of one detector's findings (one of four parallel scoring agents) |
| `RefactoringDetection.Phase2a.Correctness` | `pipeline.run_id` | Per-file scoring of one detector's findings (one of four parallel scoring agents) |
| `RefactoringDetection.Phase2a.Design` | `pipeline.run_id` | Per-file scoring of one detector's findings (one of four parallel scoring agents) |
| `RefactoringDetection.Phase2a.TestGaps` | `pipeline.run_id` | Per-file scoring of one detector's findings (one of four parallel scoring agents) |
| `RefactoringDetection.Phase2b.Aggregation` | `pipeline.run_id` | Aggregation and prioritization of the scored proposals |
| `RefactoringDetection.AdversarialReview` | `pipeline.run_id` | Adversarial review of refactoring proposals |
| `RefactoringDetection.CreateIssues` | `pipeline.run_id`, `pipeline.proposal_count`, `pipeline.rejected_proposal_count` | Creating GitHub issues for proposals |

### Tag Schema

| Tag | Values | Description |
|-----|--------|-------------|
| `pipeline.run_id` | UUID | Unique identifier for the pipeline run |
| `pipeline.issue` | string | Issue or PR identifier (e.g., `42`) |
| `pipeline.run_type` | `Implementation`, `Review`, `Rework`, `DecompositionAnalysis`, `Decomposition`, `Triage` | Run type (**PascalCase** — differs from metric tags) |
| `pipeline.final_step` | step name or `Cancelled` | Last step reached before completion |
| `pipeline.agent_id` | Job name | Agent identity (`AGENT_ID`, the K8s Job name; the container hostname only when `AGENT_ID` is unset), on `ExecutePipeline` |
| `pipeline.failure_reason` | `FailureReason` member name (e.g. `QualityGateExhausted`) | Set when the run ends without completing and a category is known (on `ExecutePipeline`) |
| `pipeline.cancelled` | `true` | Set when the run was cancelled (on `ExecutePipeline`) |
| `pipeline.phase` | `analysis`, `analysis_review`, `codegen`, `review`, `quality_gate`, `acceptance_criteria`, `pr_description`, `reflection`, `decomposition`, `other` | Normalized phase on `invoke_agent` spans; same values as the metric `phase` tag |
| `pipeline.repository` | string | Repository name (on `CloneRepository` span) |
| `pipeline.branch_name` | string | Branch name created or checked out (on `CreateBranch` span) |
| `pipeline.brain_sync.skipped` | `true` | Set when brain sync was skipped because the run has no brain provider; absent otherwise (on `SyncBrainPreRun` span) |
| `pipeline.brain.skills_result` | `injected`, `empty`, `truncated`, `skipped_invalid`, `no_brain`, `unknown` | Brain skills injection result (on `SyncBrainPreRun` span) |
| `pipeline.brain.skills_bytes` | integer | Size of the injected brain skills (on `SyncBrainPreRun` span) |
| `pipeline.brain.stack_labels` | integer | Number of the repository's stack labels (on `SyncBrainPreRun` span) |
| `pipeline.brain.commit` | string | Brain commit the skills were read from, when known (on `SyncBrainPreRun` span) |
| `pipeline.brain.candidates_kept`, `pipeline.brain.candidates_dropped` | integer | Reflection's brain candidates that passed or failed validation (on `Reflection` span) |
| `pipeline.brain.inbox_bytes` | integer | Size of the brain inbox file written (on `BrainSyncPostRun` span) |
| `pipeline.brain.evidence_attempts` | integer | Attempts recorded as brain evidence (on `BrainSyncPostRun` span) |
| `pipeline.brain.push_result` | `pushed`, `failed` | Whether the brain inbox push succeeded (on `BrainSyncPostRun` span) |
| `pipeline.analysis.continue` | `true`/`false` | Whether analysis passed the confidence gate |
| `pipeline.is_rework` | `true`/`false` | Whether this is a rework run (linked PR exists) |
| `pipeline.pr.is_draft` | `true`/`false` | Whether the PR was created as a draft |
| `pipeline.pr.guard_result` | `clean`, `changed`, `unverifiable` | Result of the quality-gate configuration check (on `GateConfigGuard` span) |
| `pipeline.project_id` | UUID | Project identifier — set only on **spans** (not on metric tags; use `pipeline.project_name` for metrics since it is 1:1 with `pipeline.project_id`) |
| `pipeline.project_name` | string | Project display name |
| `pipeline.consolidation_type` | `BrainConsolidation`, `RefactoringDetection` | Consolidation run type (on `ExecuteConsolidation` span) |
| `pipeline.agent_profile`, `pipeline.model`, `pipeline.effort`, `pipeline.route_source` | string | The work item's agent route, on the API's dispatch and claim request spans; see [Routing](#routing) |
| `pipeline.agent_credential` | `kiro`, `claude-subscription`, `claude-api-key`, `opencode`, `opencode:<backend>` | The credential a dispatch or chat launch resolved to (spec 056); on the hub call that reports a switch inside a run, the new credential |
| `pipeline.hold_reason`, `pipeline.hold_text` | hold reason, text | Why a dispatch left the item waiting (spec 056) |
| `pipeline.provider_failure` | `quota_exhausted`, `auth_failed` | An agent's report that its credential cannot be used, on the completion span that requeues the run (spec 056) |
| `pipeline.route_refusal` | `no_route`, `profile_unavailable`, `no_tool`, `template_changed`, `config_collision` | Set instead of the route when it is refused; the span status is Error |
| `code_review.iteration` | integer | Code review iteration index (1-based) |
| `code_review.max_iterations` | integer | Total configured review iterations |
| `code_review.parallel` | `true`/`false` | Whether review agents ran in parallel |
| `code_review.agent_name` | string | Review agent name (on `CodeReview.Agent` span) |
| `notification.event` | event key or `test` | The notification's event (on `Notification.Deliver`) |
| `notification.target`, `notification.scope` | `teams`, `discord` / `global`, `project` | The destination's type and scope (on `Notification.Deliver`) |
| `notification.destination` | string | The destination's name; never its URL (on `Notification.Deliver`) |
| `notification.outcome`, `notification.attempts` | `delivered`, `failed`, `rejected`, `rate_limited` / integer | The delivery's result and number of HTTP attempts (on `Notification.Deliver`) |

> **Note on tag value casing**: Metric `run_type` values are lowercased (`implementation`), while span `pipeline.run_type` values are PascalCase (`Implementation`). Use the appropriate casing when querying your observability backend.

## Configuration

Telemetry is exported via OTLP. The OpenTelemetry SDK reads configuration from standard environment variables — no code changes are needed to point at a different backend.

### Environment Variables

| Variable | Default | Description |
|----------|---------|-------------|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | — | OTLP collector endpoint. When absent or empty, OTLP export is disabled (no-op). |
| `OTEL_EXPORTER_OTLP_HEADERS` | — | Auth headers (e.g., `Authorization=Basic <token>`) |
| `OTEL_EXPORTER_OTLP_PROTOCOL` | `grpc` | Transport protocol: `grpc` or `http/protobuf` |

### Service Names

Every host reads `OTEL_SERVICE_NAME` and falls back to a fixed name. `service.version` comes from `SERVICE_VERSION` (set in the Dockerfiles to the git commit SHA); when it is unset every host and the agent use `local`. Traces and metrics get `deployment.environment` only from `OTEL_RESOURCE_ATTRIBUTES` (`otel.resourceAttributes` in the Helm values). The log sink also falls back to the host environment name, then `ASPNETCORE_ENVIRONMENT` / `DOTNET_ENVIRONMENT`, then `Production`.

| `service.name` | Component | Port | How configured |
|----------------|-----------|------|----------------|
| `coding-agent-web` | Web host (BFF of the WebAssembly UI) | Port 8080 | `otel.webServiceName` in `values.yaml` (default `coding-agent-web`); fallback when `OTEL_SERVICE_NAME` is unset |
| `coding-agent-api` *(default)* or override | REST/WebSocket API | Port 8080 | Set via `otel.apiServiceName` in `values.yaml` (default: `coding-agent-api`). Override if you need a different name. |
| `coding-agent-jobcontroller` | Job Controller | Port 8080 | Fixed fallback; overridable via `OTEL_SERVICE_NAME` env var |
| `coding-agent-scheduler` | Scheduler | Port 8080 | Fixed fallback; overridable via `OTEL_SERVICE_NAME` env var |
| `coding-agent-worker` | Agent pods (K8s Jobs) | — | Set unconditionally by `JobSpecBuilder` via `OTEL_SERVICE_NAME` on each Job pod. Per-run identity exposed via `service.instance.id` = K8s Job name (e.g., `caa-7f3a9b2e`), set in `OTEL_RESOURCE_ATTRIBUTES` |

> **Run identity in `service.instance.id`:** Agent pods all share the stable `service.name=coding-agent-worker`. The individual run is identified by `service.instance.id` (set to the Kubernetes Job name, e.g. `caa-abcdef12`) in `OTEL_RESOURCE_ATTRIBUTES`. This keeps service cardinality stable — queries no longer need regex to match per-run service names.

> **⚠️ Breaking change (upgrade from pre-2969):** The API's `service.name` changed from `coding-agent-web` to `coding-agent-api`. Update any Grafana dashboards or alerts that filter on `service.name="coding-agent-web"` for API traffic. The "Recent Pipeline Traces" panel is not affected (updated in #2966).

### Example: Grafana Cloud

OTEL variables are configured via Helm values or the `OTEL_*` environment variables. To connect to Grafana Cloud, set these values in your `values.yaml` or as Helm `--set` arguments:

```env
OTEL_EXPORTER_OTLP_ENDPOINT=https://otlp-gateway-prod-us-east-0.grafana.net/otlp
OTEL_EXPORTER_OTLP_PROTOCOL=http/protobuf
OTEL_EXPORTER_OTLP_HEADERS=Authorization=Basic <base64-encoded-instance-id:token>
```

See `.env.example` for a reference of available variables.

## Verification

### Metrics

After a run finishes, its outcome appears in `pipeline_run_outcomes_total`:

```promql
count by (run_type, outcome) (pipeline_run_outcomes_total)
```

Right after a restart this returns nothing until the first run finishes, because counters are not seeded with zero series. For totals over a window, use the query in "Counting events exactly".

`ApiTelemetryExportTests` (`tests/CodingAgent.Api.IntegrationTests`) builds the real API host with an in-memory exporter and asserts that no counter series are exported before the first event and that the noise spans are not exported.

### Traces

When connected to a backend (Grafana Tempo, Jaeger, etc.), search for traces with:

- Service: `coding-agent-worker`
- Operation: `ExecutePipeline` (or `WorkItemAgent.Execute`, its parent)

Expected span hierarchy for an implementation run:

```
ExecutePipeline
├── Step CloneRepository
│   └── CloneRepository
├── Step VerifyBaseline
│   └── VerifyBaseline
├── Step AnalyzeCode
│   └── AnalyzeIssue
├── Step AwaitBaseline
├── Step GenerateCode
│   └── GenerateCode
├── Step ReviewCode
│   └── ReviewCode
│       ├── CodeReview.Iteration
│       │   ├── CodeReview.Agent (per agent)
│       │   └── ...
│       └── ...
├── Step RunQualityGates
│   └── RunQualityGates
│       ├── QualityGate.Compilation
│       ├── QualityGate.Tests
│       ├── CodeReview.Iteration  (review of fixes, only when the code changed since the review)
│       ├── WaitForCi  (pre-PR external CI, pipeline.ci_path=pre_pr)
│       ├── CreatePullRequest
│       │   ├── GeneratePrDescription
│       │   ├── Reflection
│       │   ├── BrainSyncPostRun
│       │   └── FeedbackCollection
│       └── WaitForCi  (post-PR external CI, pipeline.ci_path=post_pr)
└── PrePrCleanup
```

For a review run:

```
ExecutePipeline
├── Step ExtractLinkedIssues
│   └── ExtractLinkedIssues
├── Step ReviewCode
│   └── ReviewCode
├── Step PostReviewFindings
│   └── PostReviewFindings
└── PrePrCleanup
```

For a decomposition run (Phase 1):

```
ExecutePipeline
├── Step DecompositionAnalysis
│   └── DecompositionAnalysis
├── Step PostDecompositionPlan
│   └── PostDecompositionPlan
└── PrePrCleanup
```

For a brain consolidation run:

```
ExecuteConsolidation
├── BrainConsolidation.Clone
├── BrainConsolidation.AgentExecution
├── BrainConsolidation.DiffGeneration
├── BrainConsolidation.AdversarialReview
├── BrainConsolidation.Repair  (only when the validation refused the review and the agent can fix it)
├── BrainConsolidation.Commit
└── BrainConsolidation.Push
```

For a refactoring detection run:

```
ExecuteConsolidation
├── RefactoringDetection.Clone
├── RefactoringDetection.HotspotAnalysis
├── RefactoringDetection.Phase0.ContextExtraction
├── RefactoringDetection.Phase1.StructuralDebt
├── RefactoringDetection.Phase1.Correctness
├── RefactoringDetection.Phase1.DesignConsistency
├── RefactoringDetection.Phase1.TestGaps
├── RefactoringDetection.Phase2a.Structural
├── RefactoringDetection.Phase2a.Correctness
├── RefactoringDetection.Phase2a.Design
├── RefactoringDetection.Phase2a.TestGaps
├── RefactoringDetection.Phase2b.Aggregation
├── RefactoringDetection.AdversarialReview
└── RefactoringDetection.CreateIssues
```


## Frontend Observability (Grafana Faro)

In addition to backend OTLP telemetry, the browser UI (Blazor WebAssembly) supports [Grafana Faro](https://grafana.com/oss/faro/) for frontend Real User Monitoring (RUM).

When `Faro__CollectorUrl` is set, `faro-init.js` (loaded in `App.razor`) asynchronously loads the Faro Web SDK and its tracing from the unpkg.com CDN and starts collecting:
- Page load performance and web vitals
- JavaScript errors and unhandled promise rejections
- Console warnings and errors. The lower levels stay in the browser (`consoleInstrumentation.disabledLevels`), so the UI's Information logs never leave it.
- Fetch spans for the UI's calls, which start the trace that continues into the web host and the API. The polls (`/bff/session`, `/api/ui/health`, `/api/ui/loop/status`, `/api/ui/agents`) are left out (`ignoreUrls`), as in the server's noise filter.
- The UI's notifications (`NotificationFaroBridge`): errors as Faro errors, the others as Faro logs

Faro's own session tracking marks when a browser session starts; there are no circuit events.

When the env var is absent or empty, Faro is disabled and the `faroApi` stub no-ops silently — no errors are thrown and there is no page-load impact.

See [Configuration — Frontend Observability](configuration.md#frontend-observability-grafana-faro) for the `Faro__CollectorUrl` env var and Helm setup.

### Air-Gapped Deployments

In environments without outbound internet access, the CDN bundles fail to load silently. To use Faro in firewalled deployments: download the pinned bundle files locally, place them in `wwwroot/js/faro/`, and update `SDK_URL` / `TRACING_URL` in `faro-init.js` to relative paths.


---

## MCP server

What the read-only MCP server ([Authentication](authentication.md#mcp-server)) leaves behind. Names in backticks are the structured log properties.

| Event | Where to look |
|---|---|
| A tool call | `pipeline.mcp.tool_calls`; the API log line `MCP tool {McpTool} called by subject {Subject}: {McpOutcome}` (the identity provider's opaque user ID, no arguments); the attribute `mcp.tool.name` on the API's server span of `POST /mcp` |
| A refused access token | The web log line `MCP access token refused: {Reason}` with the kind of error, for example `SecurityTokenExpiredException` (normal, the client renews it) or `SecurityTokenInvalidAudienceException` (the identity provider does not issue tokens for this endpoint) |
| Refused requests in total | `http.server.request.duration` of the web host on the route `/mcp`: `401` without a valid token, `403` for a user without a role |

## Status summary for external dashboards

`GET /status/summary` returns a flat JSON object with four aggregate counts, suitable for dashboard widgets such as [gethomepage](https://gethomepage.dev)'s `customapi` widget.

### Response

```json
{ "queued": 3, "inFlight": 2, "succeededLast24h": 14, "failedLast24h": 1 }
```

| Field | Meaning |
|---|---|
| `queued` | WorkItems with `Status = Pending` (held items included) |
| `inFlight` | WorkItems with `Status = Dispatched` or `Running` |
| `succeededLast24h` | `Status = Succeeded` and `CompletedAt >= now − 24 h` |
| `failedLast24h` | `Status = Failed` and `CompletedAt >= now − 24 h` |

All task types and all projects are included; no filtering is applied.

### Authentication

Requests must carry the `X-Status-Key` header with the value of `STATUS_API_KEY` configured on the API pod.
The status key is completely independent of `AGENT_API_KEY`; it cannot be used to call any other endpoint.

```
curl -H "X-Status-Key: $KEY" https://<web-host>/status/summary
```

### Helm configuration

Set `secrets.statusApiKey` in `values.yaml` (at least 32 characters, never the same value as `secrets.agentApiKey`). The chart needs `secrets.agentApiKey` to be set too; with `existingSecret`, put the key into that Secret as `status-api-key` instead (see [Deployment](deployment.md#key-valuesyaml-settings)). On an install with a generated key, see [Agent Secret](deployment.md#agent-secret) for how to set `secrets.agentApiKey`. The API reads the status key when it starts: restart it if the upgrade did not. The values:

```yaml
secrets:
  agentApiKey: "<your agent API key>"
  statusApiKey: "your-random-32+-char-status-key"
```

Leave it empty (the default) to disable the endpoint — requests return 404.

### Homepage customapi example

```yaml
- Coding-Agent:
    href: https://coding-agent.example.com
    widget:
      type: customapi
      url: https://coding-agent.example.com/status/summary
      refreshInterval: 30000
      headers:
        X-Status-Key: "{{HOMEPAGE_VAR_CODING_AGENT_STATUS_KEY}}"
      mappings:
        - field: queued
          label: Queued
        - field: inFlight
          label: In flight
        - field: succeededLast24h
          label: Done 24h
        - field: failedLast24h
          label: Failed 24h
```
