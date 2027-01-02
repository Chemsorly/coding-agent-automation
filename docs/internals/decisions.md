# Design Decisions

<!-- refcheck-ignore: backoffLimit .agent/pr-description.md InteractiveAuto .claude/settings.json agent:triage-approved /api/info -->

Why the system behaves as it does where the code can't tell you. Each entry is a rule the owner decided, with the reason and the cost accepted. Entries state intent, not implementation: read the code for how it works.

**Agents:** read the [Invariants](#invariants) before you change behavior, and search this file for the area you touch. If a change would break a rule, say so in the PR instead of rewriting the rule. Don't edit a Rule or Why line unless the issue asks for it.

**Maintainers:** add or change an entry in the same PR that changes the policy. A changed decision replaces its entry; git history keeps the old text. When a new entry supersedes or contradicts another entry, remove the old one and its Invariants line in the same PR, and list it under [Retired](#retired). Bugs go to GitHub issues, not here. Areas without a preference are listed under [Flexible areas](#flexible-areas).

**Fields:** **Rule** is what the system does or refuses. **Why** is the owner's reason. **Accepting** is the cost we live with. **Not** lists rejected alternatives. **Revisit when** is the trigger to reconsider. A **Gap** line marks a decision whose implementation falls short while the owner's choice is pending.

## Invariants

The rules a plausible change could break. Details are in the linked entries.

- Private keys never enter an agent pod; agents get short-lived tokens only. ([Token vending](#token-vending-private-keys-never-leave-orchestrator-or-api-containers-security-invariant))
- The agent key and push tokens stay out of the CLI's reach in every agent image, and agent pods are default deny inside the cluster. ([Token vending](#token-vending-private-keys-never-leave-orchestrator-or-api-containers-security-invariant), [Agent pods](#agent-pods-are-isolated-inside-the-cluster-outside-the-cluster-is-out-of-the-charts-scope))
- A run reads text from outside the repository only when a person accepted it, and then marked as unverified; a pipeline marker counts only on verified text. ([Outside text](#outside-text-only-what-a-person-accepted-and-marked))
- A webhook URL never reaches a log, span, metric, agent pod or UI response other than the admin config export. ([Notifications](#notifications-operator-destinations-in-helm-project-destinations-in-the-ui-best-effort-delivery))
- No agent pod receives the master key; each Job gets its own derived key, and an agent can resume only its own run. ([Agent keys](#hmac-key-derivation-for-agent-auth--intentional-simplicity))
- The browser holds only the session cookie: user tokens stay on the web host, which holds no Kubernetes rights, and every UI HTTP request carries `X-CSRF: 1`. ([BFF](#web-ui-runs-as-webassembly-behind-a-bff), [Separate BFF](#the-bff-stays-a-separate-process-merging-it-into-the-api-was-rejected), [CSRF](#csrf-a-custom-header-on-every-ui-request-whatever-the-method))
- Agents can't set human-approval labels such as `agent:epic-approved`. ([Gated labels](#agents-cant-set-labels-that-mark-a-human-approval))
- The web UI requires a signed-in user. A project admin never uses or changes a connection of another project, never changes a global one, and never changes agent routes; the Default project takes no project bindings. ([Sign-in](#web-ui-sign-in-one-oidc-provider-roles-in-helm-values-no-user-database), [Project connections](#project-admins-run-their-projects-repositories-and-connections-the-global-admin-owns-what-projects-share))
- The MCP server only reads, and its credential opens no other endpoint. ([MCP server](#the-mcp-server-is-read-only-and-people-sign-in-to-it-as-themselves))
- Clones of a project's other repositories are read-only and never reach the diff or a commit. ([Project review](#project-review-one-project-reviewer-per-project-with-read-only-clones-of-the-projects-other-repositories))
- Only the API reads or writes PostgreSQL. ([Services](#only-the-api-owns-the-database-each-service-has-one-job))
- Every background loop runs on one elected leader; the API runs no loops. ([Loops](#dispatch-loop-belongs-in-a-leader-elected-controller-not-the-stateless-api))
- All images build from one commit and deploy together. Never reorder enum members in hub types or reuse a retired MessagePack key. ([Images](#agent-images-rebuild-with-the-control-plane--no-wire-skew-window), [MessagePack](#messagepack-int-ordinals-for-signalr--homogeneous-deployment-assumed))
- Configuration evolves append-only: new fields get defaults; no renames or repurposing. ([Schema](#no-schema-versioning--append-only-config-evolution-via-nullable-properties))
- Agent-produced JSON is read leniently; orchestrator JSON is written strictly. ([JSON](#dual-json-options-strict-write-default-lenient-read-lenient))
- The confidence gate fails closed. ([Confidence gate](#confidence-gate-is-intentionally-fail-closed))
- Critical-path failures are fatal, enrichment failures are not; new steps are non-fatal unless a later step needs their output. ([Partial failure](#partial-failure-contract-enrichment-steps-are-non-fatal-critical-path-steps-are-fatal))
- Exhausted retries end in a draft PR labeled `agent:state:error`. ([Draft PR](#draft-pr-is-the-retry-exhausted-fallback)) A run that hits its credential's limit is queued again instead, and its credential paused. ([Paused credential](#a-paused-credential-holds-work-unless-its-route-row-names-a-fallback))
- A PR that changes quality-gate configuration, or whose run read text by someone outside the repository, stays a draft until a person marks it ready. ([Gate configuration](#a-pr-that-changes-quality-gate-configuration-stays-a-draft))
- `agent:state:done` means every step finished and post-PR CI passed. ([agent:state:done](#agentstatedone-ordering-full-pipeline--post-pr-ci-before-label-is-set))
- A label swap adds the new label before it removes the old one. ([Label swap](#label-swap-add-first-ordering-for-crash-safety))
- Reviewers run in isolated sessions. ([Isolated review](#code-review-always-uses-isolated-sessions-no-shared-mode))
- Durable agent output gets an adversarial review step with its own switch. ([Adversarial review](#adversarial-review-is-a-default-pattern-for-all-durable-agent-outputs))
- Only CRITICAL findings trigger another review round; non-compliant acceptance criteria count as CRITICAL. ([Review iteration](#code-review-iteration-critical-only-triggers-re-review-warnings-get-one-fix-pass), [Acceptance criteria](#noncompliant-acceptance-criteria-as-critical-hard-contract-retry-budget-bounds-cost))
- Dispatch follows one global order of task types, by default Triage, Review, Decomposition, Implementation, Consolidation; no urgency crosses a type. ([Dispatch priority](#dispatch-priority-one-configurable-order-by-task-type))
- Work the loop queued never starts once its queue label is gone, whether or not the queue sweep runs. ([Queue label](#queued-work-starts-only-while-its-queue-label-is-there))
- A work item stores identity and its pinned route; all other config is resolved at assignment, and a failed enrichment returns 503. ([Configuration](#configuration-is-resolved-when-an-agent-claims-the-work-not-when-it-is-queued))
- `AgentTimeout` is the only agent time limit; chat pods have their own. ([Timeouts](#agenttimeout-is-the-only-agent-time-limit))
- An agent pod exits 0 exactly when its run's outcome is recorded and never reports SIGTERM; pod retries belong to the Kubernetes Job. ([Agent Jobs](#agent-jobs-kubernetes-retries-pods-the-agent-records-outcomes))
- Merging is always a human action. ([Refactoring loop](#refactoring-consolidation-loop-autonomous-up-to-pr-creation-merge-is-human-gated))
- Epics need human approval between the plan and the sub-issues. ([Epics](#epic-decomposition-two-phase-with-human-gate))
- Agents never create issues from a triage; a person creates the reviewed drafts in the app. ([Triage](#triage-project-wide-investigation-issues-created-by-a-person-in-the-app))
- One enabled template is one repository and one tracker; an epic's tracker decides where its sub-issues go. ([1:1:1](#111-template-binding-one-repo-one-tracker-per-enabled-template--intentional-constraint), [Epic scope](#epic-scope-tracker-of-record-determines-sub-issue-routing--intentional-same-rationale-as-111))
- Every setting is read by code, shown on a settings page, documented and range-checked. ([Settings](#settings-are-read-offered-and-range-checked--one-record-four-scopes))
- Context reaches agents as workspace files, and agents return structured output as files. ([Files](#filesystem-as-context-workspace-files-are-the-context-delivery-mechanism))
- Runs write only their own inbox file in the brain; only the brain review changes the skills; read-only brains are never written. ([Brain](#brain-runs-propose-with-evidence-a-review-admits-by-recurrence-every-run-gets-the-skills))
- Prompt structure (scope fences, calibration, verification) is not configurable. ([Prompts](#prompt-architecture-layered-composition-with-non-overridable-structural-guardrails))
- No setting or gate tunes itself: feedback is collected and shown, and the operator decides. Only the brain review feeds results back into runs. ([Feedback](#feedback-loop-data-collection-only-automated-calibration-explicitly-deferred))
- `agent:next` on a pull request never changes code; `agent:rework` does, and only adds commits. ([PR rework](#pr-rework-is-its-own-trigger))
- Conflicted pipeline PRs (never PRs from forks) are reworked when their issue carries `agent:state:done`, `agent:state:error` or `agent:state:needs-refinement`; missing active-run data skips all rework that cycle. ([Conflict rework](#conflict-rework-re-queues-only-issues-a-finished-run-left), [Fail-closed rework](#conflict-rework-is-skipped-when-the-active-runs-cant-be-read))
- Every pipeline progress line is also a structured log entry with the run ID. ([Telemetry](#telemetry-philosophy-instrument-every-decision-point-for-full-run-traceability))

## Deployment and topology

### Kubernetes and PostgreSQL are the only deployment target
<!-- 2026-08-16 (spec 041) -->
**Rule:** The system runs only on Kubernetes, with agents as one-shot Jobs, and it requires PostgreSQL. The Docker Compose, in-memory and long-lived SignalR agent modes are gone.
**Why:** The Job model proved itself in production (clean pods, autoscaling, no stale state), and the other modes cost test effort without users. **Accepting:** no zero-dependency local mode.
**Not:** progressive modes for easier onboarding; persistent pull-model agents.
**Revisit when:** a target without Kubernetes becomes a real requirement.

### Agent Jobs: Kubernetes retries pods, the agent records outcomes
<!-- 2026-10-03 -->
**Rule:** An agent pod exits 0 exactly when its run's outcome is recorded (or the work item was already terminal), whatever the outcome, and never reports a status for SIGTERM. Any other exit leaves the retry to the Job: a drain, eviction, preemption or node loss (pod condition `DisruptionTarget`) is replaced without spending `backoffLimit`, while a crash or OOM kill counts against it (2 retries, each a full rerun within the same `AgentTimeout`). While the API gives no HTTP response, the agent waits instead of exiting. The JobController acts only on a Job's `Complete` or `Failed` condition, never on pod counters, and records a failed Job as `InfrastructureFailure` (never claimed), `Timeout` (`DeadlineExceeded`) or `ExitCodeFailure` (with the last pod's termination). Every final failure ends in `agent:state:error` for a human to requeue.
**Why:** In production the retry budget went to control-plane outages and nightly node drains instead of agent crashes, a drained run reported itself Cancelled, and a Job still inside its retry backoff was failed early. One owner per failure keeps recovery inside Kubernetes Job semantics. **Accepting:** after a hard node loss the replacement waits until the old pod is gone (the node returns or its node object is deleted); a deterministic OOM reruns up to three times; a rerun starts from scratch.
**Not:** app-level requeue of infrastructure failures; a remaining-budget check before a rerun; reporting SIGTERM as Cancelled.
**Revisit when:** reruns from scratch cost too much, or replacements wait long after node losses.

### Only the API owns the database; each service has one job
<!-- 2026-07-04; updated 2026-08-28 (specs 041–045) -->
**Rule:** The web host (sign-in and the UI's backend) has no database access. The API is the sole owner of PostgreSQL and of all agent-facing endpoints. The JobController runs reconciliation, and the Scheduler runs the pipeline loop, dispatch and periodic work. Web and Scheduler change state only through the API.
**Why:** The UI must consume the API, not be the source of truth; dispatch and reconciliation need their own leader lease; scheduled maintenance is isolated from both.
**Not:** a Kubernetes operator with CRDs; one monolith.
**Revisit when:** a layer needs scaling it can't get, or the JobController and Scheduler should merge back for simplicity.

### Web UI runs as WebAssembly behind a BFF
<!-- 2026-10-16 (spec 052) -->
**Rule:** Every page except the login page runs as Blazor WebAssembly in the browser, without prerendering. The web host is the UI's backend-for-frontend: it signs users in, keeps the session cookie, evaluates the role bindings, serves the app and forwards `/api/ui/**` and `/hubs/ui` to the API with a user token it mints. It renders no pages and keeps no page state. The browser's only credential is the session cookie; tokens never reach it.
**Why:** A server-rendered page lived in one web pod's memory. Several replicas needed sticky sessions, and every web pod restart (a deploy, a node drain, an OOM) cut off every open page on it. In the browser, any replica serves any request, and a restart costs at most a reconnect.
**Accepting:** about 3.8 MB of compressed client files on the first load; the upgrade to it was a hard cut that reloaded every open tab once; after a new release, an open tab reloads on its next in-app navigation.
**Not:** `InteractiveAuto` (it keeps circuits, and with them sticky sessions); prerendering (every page would render twice through two DI setups); tokens in the browser; a Helm switch back to Blazor Server.
**Revisit when:** the first-load size becomes a problem for the people who use the UI.

### The BFF stays a separate process; merging it into the API was rejected
<!-- 2026-10-16 (spec 052) -->
**Rule:** The internet-facing web host stays its own process and pod, separate from the Pipeline API. It holds no Kubernetes rights, no database credentials, no Redis access, no master or agent key and no provider credentials.
**Why:** Privilege separation, not token custody. The API's service account can create Jobs and Secrets, which under Kubernetes RBAC amounts to every Secret in the namespace. A compromised web host is an application takeover; a compromised internet-facing API would be a namespace takeover.
**Accepting:** one more process and one more hop, against KISS on purpose.
**Not:** serving the UI and the cookie sign-in from the API; separating the two by ingress path rules alone.
**Revisit when:** Job and Secret creation has left the API. Even then, a merged host serves the UI on a separate listener port inside the API process, never behind ingress path rules alone.

### EF migrations start from a baseline that reuses the newest original ID
<!-- 2026-10-04 -->
**Rule:** The first migration is the baseline (class `Baseline`, ID `20260930213632_DropConsolidationRuns`). Keep that ID and add new migrations on top. A database that stopped before it must first upgrade through v0.4.9 or v0.4.10; the API refuses it at startup.
**Why:** The 23 original migrations (~11,800 lines) were squashed. With the reused ID, a database that applied every original migration and a build from before the squash both see the history they expect, so nothing rewrites `__EFMigrationsHistory` and rolling back stays safe.
**Not:** a new baseline ID plus a startup step that rewrites the migration history (an older build would then re-run its first migration).
**Revisit when:** squashing again: reuse the newest migration's ID the same way.

### The API applies pending migrations when it starts
<!-- 2026-12-22 -->
**Rule:** The Pipeline API applies pending database migrations when it starts, before it serves requests. No setting turns this off.
**Why:** No operator changes Helm values to run a migration. The former switch only made the API refuse to start, and nothing else could apply the migrations.
**Not:** a setting that turns it off.
**Revisit when:** migrations need a step of their own; a Kubernetes Job would then run them.

### Dispatch loop belongs in a leader-elected controller, not the stateless API
<!-- 2026-09-12; includes the 2026-08-14 leader-gating decisions -->
**Rule:** Every background loop runs on exactly one elected leader: dispatch in the Scheduler, reconciliation in the JobController, maintenance sweeps triggered by the Scheduler, and the pipeline loop in the Scheduler. The API and the web app hold no loops and no leases. Kubernetes Job creation stays in the API because that is where the RBAC lives.
**Why:** Loops on every replica break per-selector concurrency caps (seen live: 4 pods for a cap of 3) and fire side effects such as branch updates twice. The pipeline loop resumes after a restart, so every replica would start polling.
**Not:** gating only the calls that reach external APIs; dispatch on every API replica.
**Revisit when:** never for the principle.

### Agent images rebuild with the control plane — no wire skew window
<!-- 2026-08-22 -->
**Rule:** CI builds every image, control plane and agents, from the same commit in the same run.
**Why:** Agents and control plane share MessagePack wire types, so building them together removes version skew; a wire-contract snapshot test is unnecessary.
**Accepting:** agent pods that run during a deploy keep the previous release until their job ends, so for one deploy what the control plane sends an agent must stay readable by the previous agent (spec 053 kept the JSON property names of the assignment and its agent config for that).
**Revisit when:** agent images are pinned or released separately; then add a wire-contract snapshot test.

### One agent image per agent tool, with every tech stack
<!-- 2026-10-04 -->
**Rule:** Each agent tool (Kiro, OpenCode, Claude Code) has one image, a target of `dockerfiles/agent.Dockerfile`, that carries every supported stack: .NET 11 and .NET 10 SDKs, JDK 21 + Maven and Python 3.14, on Ubuntu 26.04 (the .NET 11 SDK image's base). The routing table picks the agent profile and the profile names its job template, so one job template per tool is enough.
**Why:** The agent worker needs the .NET SDK in every image anyway, so per-stack images saved little, while nine near-copies of the Dockerfile drifted apart, CI built eighteen agent images per run, and no image could run a polyglot repository. **Accepting:** a larger image and a slower first pull on a new node, every stack's CVE findings in every agent image, and one version per stack except .NET.
**Not:** one image per agent tool and stack.
**Revisit when:** a stack other than .NET needs two versions side by side (for example Java 17 and 21), or image size measurably slows pod start.

### Projects share the agents, their capacity and the namespace; the operator sizes them
<!-- 2026-10-10; updated 2026-10-31, 2026-11-05 (agent limits) -->
**Rule:** One deployment serves several teams, each with its own projects. The operator runs the deployment and owns the agents. Capacity is global: the four agent limits (per job template and for all agents, each in the Helm chart and on Settings → Agents → Capacity; see [Agent concurrency](#agent-concurrency-helm-sets-the-ceiling-the-ui-the-operators-limit-chats-count)), the decomposition cap and the loop's limits apply across all projects, with no quota or fair share per project. All agent pods run in the release's namespace, and the chart adds no network policy per project.
**Why:** Lean, like ArgoCD: the operator runs one deployment for all teams and decides how big it is. Quotas, fair-share dispatch and namespaces or network policies per team add concepts that no current scenario needs. **Accepting:** one project's work can delay or starve another's (see [Dispatch priority](#dispatch-priority-one-configurable-order-by-task-type)); agent pods of different projects share one network allow-list and the credentials of their job templates.
**Not:** quotas or fair-share dispatch per project; a namespace or network policy per project.
**Revisit when:** one project's work measurably starves another's, or a team must not share a network with another team's repositories.

### MessagePack int ordinals for SignalR — homogeneous deployment assumed
<!-- 2026-07-04 -->
**Rule:** Hub messages use MessagePack with integer enum ordinals and numbered keys, so member order and key numbers are a wire contract. Never reorder enum members in hub types. A retired key stays tombstoned; never reuse its number.
**Why:** The orchestrator and agents always run the same build (one Helm release), so ordinals are safe. Stored data still carries retired keys, so a reused number would read old data as the new field. **Accepting:** no compile-time guard beyond the hub serialization tests.
**Not:** string enum serialization; explicit ordinal annotations.
**Revisit when:** rolling upgrades with mixed versions become a goal.

### Pod anti-affinity: soft (preferred) spreading, not hard (required)
<!-- 2026-08-28; updated 2026-12-22 -->
**Rule:** Control-plane Deployments with more than one replica, and all agent pods, spread over nodes with preferred (soft) anti-affinity.
**Why:** Hard anti-affinity leaves pods Pending on clusters with fewer nodes than replicas or agents. The services are stateless, so co-location lowers availability but never corrupts state. Two agents on one small node can use all its CPU and starve the other pods there.
**Not:** required anti-affinity; none.
**Revisit when:** a deployment or the agents need hard node isolation; the chart's `affinity` override of each Deployment and job template covers that.

### Chat keepalive Redis: required for multi-replica deployments
<!-- 2026-08-28 -->
**Rule:** Redis is required when the API runs more than one replica (the web host has no Redis connection since spec 051). It holds chat heartbeats across replicas, as it already backs SignalR.
**Why:** Without it, a keepalive that lands on another replica is invisible to the watcher, and an active chat pod is killed after the idle timeout. **Accepting:** a single replica falls back to in-process heartbeats.
**Not:** Redis everywhere (breaks local dev); a separate on/off switch.
**Revisit when:** never for the principle.

## Security

### Token vending: private keys never leave orchestrator or API containers (security invariant)
<!-- 2026-07-04; updated 2026-12-22 -->
**Rule:** GitHub App private keys stay in the API and Scheduler processes. Agents get only short-lived installation tokens, which they request before each provider operation. No container that runs an AI agent holds a private key.
**Why:** A hijacked agent (prompt injection, hallucination, malicious input) must not reach secrets that allow lasting harm. So the worker process that holds the agent key and the tokens keeps them from the CLI and its children: the key leaves the worker's environment at startup (.NET's copy and libc's, which programs started by native code inherit), the worker decodes image files the CLI can rewrite only with libvips' trusted loaders, other processes of the same user can't read the worker, git credentials go only to the provider's own URL, no clone URL on disk holds a token, and the application files are read-only. **Accepting:** token refresh depends on the agent's SignalR connection. GitLab has no token vending, so the GitLab token reaches the worker, though not `origin`; use project access tokens that expire within a day. A GitLab repository whose own commands need network git passes its own token through its setup step secrets.
**Not:** long-lived credentials as Kubernetes Secrets; projected volumes.
**Revisit when:** never for the principle; move GitLab to short-lived tokens when they are available.

### HMAC key derivation for agent auth — intentional simplicity
<!-- 2026-07-04; updated 2026-09-26 -->
**Rule:** Each agent Job gets its own key, derived from the master key and the Job name and stored in a Secret for that Job. No pod receives the master key, so one pod's key can't impersonate another pod or the operator. An agent can resume only a run whose work item belongs to it.
**Why:** One master secret is simple to manage, and agents are ephemeral: identity matters for routing and logs, not for fine-grained access. **Accepting:** no per-agent revocation; a compromise means rotating the master key.
**Not:** an individual secret per agent; scoped master keys per label group.
**Revisit when:** a single agent must be revoked without rotating the master key.

### Agents can't set labels that mark a human approval
<!-- 2026-08-14; updated 2026-12-23 -->
**Rule:** Agents can't set labels that mark a human approval (`AgentLabels.DispatchGatedLabels`, today only `agent:epic-approved`), in any casing. `RequestLabelChange` ignores such requests with a warning, and a completion that names one as its final label gets the outcome label instead (`agent:state:done`, `agent:state:error` or `agent:state:cancelled`), on every completion path. Every new human-approval label joins this set.
**Why:** An agent must not escalate its own privileges by setting its own transition label.
**Not:** per-label gating config; webhook approval gates.
**Revisit when:** a human gate needs something other than a label. The first such gate is triage approval, an operator action in the app ([Triage](#triage-project-wide-investigation-issues-created-by-a-person-in-the-app)); agents can't reach it because the triage API is operator-tier and the hub refuses issue creation for every run but a decomposition run.

### Repository and project content runs next to the agent's credentials
<!-- 2026-10-10; updated 2026-12-17 -->
**Rule:** What a repository or its pipeline configuration brings runs inside the agent pod. This covers setup steps, project and repository secrets, MCP servers, steering, and the repository's own agent configuration such as `.claude/settings.json` hooks and `.mcp.json`. It runs next to what the CLI legitimately holds: the Claude credentials or OpenCode configuration, project and repository secrets, MCP tokens, and the repository's source. Whoever can change a repository or its project's configuration can use those. The agent key and push tokens are not among them: see [Token vending](#token-vending-private-keys-never-leave-orchestrator-or-api-containers-security-invariant). Handing the Claude credentials only to the CLI process guards against accidental leaks, not against intent.
**Why:** The agent must run the repository's build, tests and tools, and the pod is the sandbox. Separating what those tools use per step would make every tool integration harder, and no current scenario needs it. Nothing a repository legitimately uses needs the agent key or a push token, so those could leave at no cost to anyone. **Accepting:** a repository owner can read or use the LLM credential and the secrets of the pods that run their repository. Keep these rotatable, keep MCP tokens read-only and short-lived, and give repositories that can't be trusted their own job template and credentials.
**Not:** credential isolation per step for what the CLI and its tools use; an environment-variable denylist for setup steps.
**Revisit when:** teams that must not share agent credentials use one deployment.

### Agent pods are isolated inside the cluster; outside the cluster is out of the chart's scope
<!-- 2026-10-31 -->
**Rule:** The chart gives agent pods one NetworkPolicy, on by default: default deny in both directions, with an allow-list of DNS, this release's API pods, the OpenTelemetry collector and the operator's `extraEgress`. Everything outside the cluster stays open, which takes the cluster's pod and service CIDRs as `clusterCidrs`; the chart refuses to render without them while the policy is on. It uses only vanilla NetworkPolicy.
**Why:** An agent runs commands chosen from text it reads, so it must not reach Redis, Postgres, other deployments or other namespaces. Agents legitimately need the internet: LLM providers, Git hosts, package registries and MCP servers vary per deployment, so an outbound allow-list would break most of them. The chart can't know what lies around a cluster. **Accepting:** what the CLI legitimately holds, and private repository source, can still be sent out. Node addresses, cloud metadata and hosts on the local network stay reachable unless the operator lists them in `clusterCidrs`, and that value fails open with no signal if it is wrong. It needs a CNI that enforces NetworkPolicy. An operator with an in-cluster MCP server has to list it.
**Not:** an outbound allow-list or a proxy for internet traffic; CNI-specific policy types; a policy per project.
**Revisit when:** a deployment needs its agents' outbound traffic limited, and more than one operator asks for the same way to do it.

### Outside text: only what a person accepted, and marked
<!-- 2026-10-31; updated 2027-01-01 -->
**Rule:** A run reads text written by someone outside the repository only when a person accepted it as it is, and then marked as unverified input. Everywhere else the number, the state and the labels stay and the text is left out: issues read for context, linked issues, parts of an epic, titles in a refactoring scan, and comments on pull requests. The API leaves it out before it reaches the agent pod, where it reads the tracker for the run. Verified means on the repository: on GitHub, the author association owner, member or collaborator, a bot account, or admin, maintain or write permission; on GitLab, a member with Developer or higher, or the token's own user. A pipeline marker counts only on verified text. The label that starts a run accepts the task as its setter read it: an outside author's issue is still the task, under wording that gives the author no other authority. On GitHub the pipeline checks this when an agent claims the work: an outside issue that was edited since a person accepted it is refused, and later outside comments are left out. Outside comments don't steer rework, don't carry `[HUMAN]` authority and don't reach brain evidence. Hidden text such as HTML comments is removed from unverified text before it reaches a prompt. Verified text is untouched.
**Why:** On a public repository, anyone can write text a run reads. No prompt wording reliably stops an injection, so marking only lowers the odds. So a person decides which outside text an agent works on, and context is never needed to do the work. Limiting what a hijacked agent can reach is what bounds the damage: see [Token vending](#token-vending-private-keys-never-leave-orchestrator-or-api-containers-security-invariant) and [Agent pods are isolated](#agent-pods-are-isolated-inside-the-cluster-outside-the-cluster-is-out-of-the-charts-scope). A marker is honored on verified text rather than on the pipeline's own identity because that identity isn't available to the agent with an installation token, and it breaks on credential rotation. **Accepting:** a hijack through text a person accepted remains possible. A triage or a decomposition does not see what an unaccepted outside report says, so it can miss a duplicate; a review does not see an outside issue nobody accepted, or what an outside contributor answers, until a maintainer quotes it. Where the platform cannot tell (GitLab), outside context is always left out. A verified bot that echoes outside text counts as verified, as do sub-issues from an outside epic once a person has approved the plan. Marking adds one lookup per unknown comment author. Listings above the provider fetch cap hide later comments. An edit by a maintainer after the label counts as an edit too, so the label has to be set again.
**Not:** marking alone, which was the rule until 2027-01-01; refusing outside issues altogether; detecting injection, by pattern or by classifier, as a gate; treating an outside body as "information, not instructions", since it is the task.
**Revisit when:** runs miss outside reports they needed, or a pipeline identity becomes available on every credential type.

### Web UI sign-in: one OIDC provider, roles in Helm values, no user database
<!-- 2026-10-04 -->
**Rule:** Every web UI page requires a signed-in user, and sign-in can't be turned off. Users sign in through one OIDC identity provider or the local `admin` account. Three fixed roles (`readonly` < `operator` < `admin`) are bound to OIDC groups or users in the Helm values, globally or for one project.
**Why:** The UI controls agents that hold repository credentials. The identity provider owns users and groups and the chart owns who may do what, as in ArgoCD. **Accepting:** binding changes need a web pod restart; there is no record of who dispatched or cancelled what; logging out does not end the identity provider's session.
**Not:** an own user database; custom roles or policy lines; several identity providers at once; a switch that disables sign-in.
**Revisit when:** a team needs a permission between the three roles, or an audit trail becomes a requirement.

### The MCP server is read-only, and people sign in to it as themselves
<!-- 2026-12-24 -->
**Rule:** People's own coding agents can ask about runs, the queue and the status through an MCP server, which is off by default. Each person signs in at the same identity provider as for the web UI, with the same role bindings, and sees at most what they see there. Every caller is read-only, global admins too. The credential for it opens nothing else.
**Why:** The bindings already say who may see which project, and access ends when the identity provider ends it. A shared key would be a second permission system, would survive the people who used it, and would not say who asked. Labels already start work, so the server needs no actions. **Accepting:** each deployment registers a client at its identity provider; a deployment with only the local admin has no MCP access; a script without a person cannot use it.
**Not:** static keys in the first version; registering clients automatically at the identity provider; actions such as dispatch, cancel or approve; settings, secrets or chats in an answer; an authorization server of our own.
**Revisit when:** someone names a caller that cannot sign in, or an identity provider in use cannot issue tokens for the endpoint.

### Project admins run their project's repositories and connections; the global admin owns what projects share
<!-- 2026-10-04; replaced 2026-10-10, 2026-12-25 -->
**Rule:** A role binding is global or for one project, `admin` included; a user with only project bindings sees one project at a time and no cross-project page. A connection (repository, issue tracker, CI, brain) is global, or owned and used by one project. A project admin edits the project's behaviour, adds repositories, selects any global brain, and manages the project's own connections: on servers the Helm values allow, after a check that proves write access. A stored key works only for the target it was entered for. Only the global admin creates, enables or deletes projects, moves repositories, changes a connection's owner, and sets agent routes and the project's brain switches. The Default project takes no project bindings.
**Why:** Teams bring their repositories without waiting for someone and without sharing keys. **Accepting:** projects separate teams that work together, not tenants: a new repository's code runs next to the agent's credentials without review, every project admin can read every global brain, and a refusal reveals that another project uses a repository.
**Not:** approval of each repository or brain by the global admin; two brains per repository; custom roles; an "All projects" view across a user's projects.
**Revisit when:** tenants that must not trust each other share a deployment.

### CSRF: a custom header on every UI request, whatever the method
<!-- 2026-10-16 (spec 052) -->
**Rule:** The session cookie stays `SameSite=Lax`. Every request to the web host's `/api/**`, `/hubs/**` and `/bff/**` paths, except the `/hubs/ui` WebSocket upgrade, must carry `X-CSRF: 1` and must not come from another site (`Origin`, `Sec-Fetch-Site`), whatever the method. The `/hubs/ui` upgrade, which a browser cannot give a custom header, instead needs an `Origin` of the web host itself (missing or foreign: 403). The web host registers no CORS policy.
**Why:** A GET can have effects (a GET that started a Job existed until spec 058: `GET /api/ui/settings/models`), so a rule that checks only unsafe methods leaves a hole. Without CORS, a page on another site can neither set a custom header nor read an answer.
**Accepting:** every client call sends the header; a proxy in front of the web host that drops it breaks the UI with `400`s.
**Not:** checking only POST, PUT, PATCH and DELETE; antiforgery tokens; `SameSite=Strict`, which would make links from other sites (a PR comment, a chat message) open the UI signed out.
**Revisit when:** never; this is the standard BFF rule.

### Content Security Policy: no inline script without a nonce; inline styles allowed
<!-- 2026-10-17 (spec 052) -->
**Rule:** Scripts run only from the web host, or inline with the response's nonce (the host page's scripts and import map), plus WebAssembly compilation. Fonts, images and calls stay on the web host; the fonts ship in the web image. The two Faro bundles on `https://unpkg.com` (exact URLs, with SRI) and Faro's collector are allowed only when Faro is on. Styles allow `'unsafe-inline'`.
**Why:** The ZAP baseline found the policy without `script-src` and `style-src`, and the Google Fonts stylesheet without SRI (Google serves CSS per browser, so it cannot carry a hash). A nonce keeps the host page's inline scripts working without opening scripts to injection.
**Accepting:** `style-src 'unsafe-inline'` stays, a Medium ZAP finding: Blazor renders `style` attributes, and a nonce does not cover attributes. Every new inline script in `App.razor` needs `nonce="@CspNonce"`.
**Not:** moving the inline scripts into files (the import map stays inline anyway); hashes (the import map changes with every build); fonts from Google.
**Revisit when:** the components stop rendering `style` attributes, or ZAP raises a High finding.

## Dispatch and scheduling

### Dispatch priority: one configurable order by task type
<!-- 2026-08-14; updated 2026-09-13, 2026-10-10 (triage), 2026-10-11 (triage first; configurable), 2026-11-05 (agent limits) -->
**Rule:** Pending work dispatches by task type in one global order, the `DispatchOrder` setting on the Pipeline Loop page. The default is Triage, then Review, then Decomposition, then Implementation, then Consolidation. Within a type, higher priority weight goes first (manual dispatch counts as higher), then the oldest. The loop takes new work in the same order (consolidation has no turn there), and `MinIssueSlots` still reserves implementation slots. All projects share this one queue, so a project can't override the order. Triage has no concurrency cap of its own; its runs count toward the job template and all-agents limits.
**Why:** The default serves whoever waits first: a triage answers someone waiting on a problem, review unblocks people waiting for feedback, one decomposition unblocks many implementation runs, implementation is background work, and consolidation is housekeeping. Round-robin made a review wait behind ten implementations. Another deployment may weigh its work differently, so the operator can reorder the types. **Accepting:** lower types can starve; urgency never crosses a type; a burst of the first type delays every other. A project operator can raise the priority of their project's work, and their manual dispatches go ahead of every other project's queued work in the tier.
**Not:** weights per run type; age-based promotion; round-robin; label-based priority; fair share between projects; an order per project.
**Revisit when:** lower tiers or one project's work visibly starve in practice, or someone needs cross-tier urgency.

### MaxConcurrentDecompositions and MinIssueSlots: global-only
<!-- 2026-09-30 -->
**Rule:** The decomposition cap and the minimum issue slots are global; projects can't override them.
**Why:** One dispatcher allocates slots across all projects and has no per-project concurrency domain, so per-project values mean nothing. Keep it simple for now.
**Not:** per-project values applied to the global cap; per-project soft throttles.
**Revisit when:** one project measurably takes all decomposition slots; then add per-project quotas with sub-queues.

### MaxRunsPerCycle=0 (unlimited) is intentional — other mechanisms bound concurrency
<!-- 2026-07-04; updated 2026-11-05 (agent limits) -->
**Rule:** By default, a dispatch cycle has no cap on the number of runs it starts.
**Why:** The per-template and global agent limits and the decomposition cap already bound concurrency; a per-cycle cap would only throttle the common case. Users who want a cap set one.
**Not:** a positive default as a safety net; a cap derived from cluster capacity.
**Revisit when:** unbounded dispatch causes scheduling pressure in the cluster.

### Dispatch 503: polling loop is the retry mechanism, no explicit handler needed
<!-- 2026-09-22 -->
**Rule:** When a dispatch attempt fails transiently (no free PVC, Kubernetes error), the work item stays Pending and the next loop cycle retries it. No retry headers, dead-letter queue or alert.
**Why:** The system runs in the background on a loop. Speed is not a constraint, and the next pass recovers a missed attempt.
**Not:** retry-after headers; dead-lettering after repeated 503s; an alert on the first 503.
**Revisit when:** items wait several cycles during sustained cluster trouble; then shorten the interval or add backoff.

### Queued work starts only while its queue label is there
<!-- 2026-12-22 -->
**Rule:** Right before work that the loop queued starts, the system checks that the label that queued it is still on the issue or pull request. If a person took it off, or the pull request is closed, the work leaves the queue: the run is recorded as cancelled, and no label is written. If the tracker can't be read, the work waits; it never starts unconfirmed and is never dropped on a guess. A broken tracker holds only its own work. Manual work is not checked, because it never needed the label.
**Why:** Removing the label is how a person withdraws queued work. The queue sweep alone leaves a gap until its next cycle and can be switched off: 19 withdrawn items stayed queued that way, four of them for merged issues. The owner wants the check at the moment of the start, so nothing races with the sweep. `agent:state:cancelled` would keep conflict rework away from an issue the person only took off the queue.
**Accepting:** one tracker request per start; a tracker outage holds its queued work until about a minute after it recovers; an issue that was closed with its label still on is left to the sweep.
**Not:** starting unchecked when the tracker fails; checking every waiting item each cycle; relying on the sweep.
**Revisit when:** trackers push label changes to the system.

### Configuration is resolved when an agent claims the work, not when it is queued
<!-- 2026-08-29; 2026-08-31 -->
**Rule:** A work item stores identity (issue, provider IDs, run, timeout and trace context) and its route, which is pinned at dispatch ([Agents are routed per task type](#agents-are-routed-per-task-type-stack-labels-pick-quality-gates-and-reviewers)). Steering, provider configs with fresh tokens, quality-gate and reviewer configs, MCP servers and pipeline settings are resolved when the agent fetches its assignment. If that enrichment fails, the API returns 503 and the agent retries; it never gets an assignment without configs.
**Why:** Config can change between enqueue and start, and a snapshot silently ignores the change (seen in production: a steering update missed a run queued an hour earlier). An assignment without configs would run without quality gates or steering.
**Not:** a snapshot at enqueue; a re-fetch on every poll.
**Revisit when:** never for freshness; if assignment gets slow, add a short-lived server cache that keeps it.

### A run's start is its dispatch, not its queueing
<!-- 2026-12-22 -->
**Rule:** A run starts when its agent starts: its start time is set when the queued item is dispatched, directly before the agent Job is created. An item that starts a second time counts from the second start.
**Why:** The run exists from the moment the item is queued, so that the UI can show it. Its duration must tell how long the agent worked; items wait for hours when all agents are busy. This was lost twice by later changes, so tests cover it.
**Not:** a second field for the queue time; the time of the agent's first message (a pod that never reports would have no start).
**Revisit when:** someone needs the wait in the queue as a number of its own.

### Circuit breaker is an infrastructure safeguard, not a provider health check
<!-- 2026-07-04 -->
**Rule:** The pipeline loop's circuit breaker trips only when every enabled template is failing at once, and it resumes after a cooldown. A single failing provider is skipped and backed off per template; it never trips the breaker.
**Why:** The breaker is for shared outages (network, DNS, gateway) that heal by themselves; per-template back-off handles one provider.
**Not:** per-template circuit breaking; no breaker.
**Revisit when:** several teams with separate infrastructure share the system.

### Agents are routed per task type; stack labels pick quality gates and reviewers
<!-- 2026-10-21; dispatch-time routing 2026-11-07 (spec 056); row fallbacks 2026-12-18 (spec 061) -->
**Rule:** An agent profile is how an agent runs: its Helm job template (image, capacity and tool), the tool's settings and its MCP servers. A routing table picks a profile, a model and an effort per task type: a required default row, an optional row per task type, and optional rows per repository with no repository default. Creating work never routes it. The API resolves the route each time it dispatches a queued item (the repository row, else the global task row, else the default), pins it on the work item and checks it again when an agent claims it. A route that cannot run now makes the item wait with the reason; nothing falls back to a profile the row does not name (a row's own fallback: [A paused credential holds work unless its route row names a fallback](#a-paused-credential-holds-work-unless-its-route-row-names-a-fallback)). A repository's stack labels pick only its quality gates and reviewers.
**Why:** Task types need different models, and one subscription serves several models, which a model per profile could only express by duplicating profiles. The label chain picked agents through fallbacks (the repository's labels, the global default labels, the first matching profile), and work whose labels resolved to nothing went to an agent nobody had chosen. Folding the provider config into the profile, rejected before, is now right: with the model and effort on the route, the provider config held only tool settings, and as a separate object it was one more thing to keep consistent with the job template's tool.
**Accepting:** a repository whose work should run on another job template than the default route's needs its own rows; profiles on one job template share its capacity; the Routing page is last write wins, like every settings page; a routing change applies to queued work at its next dispatch, and running work keeps its route. Spec 053 resolved the route at creation and refused work without one (D7); spec 056 moved it to dispatch so that a routing change or a paused credential reaches queued work and nothing is refused for routing.
**Not:** task types on profiles; label-based agent routing; a model or an effort on the profile; a fallback to any profile that no route names.
**Revisit when:** a team needs to choose its own agents: project-level routing (#3577).

### OpenCode's effort is the model's variant, listed per model
<!-- 2026-11-29 -->
**Rule:** A route's effort on an OpenCode profile is the name of a variant of the route's model; `auto` sets none. The model list names each model's variants, and the pickers offer only those. Saving a route accepts any well-formed variant name; a chat accepts only one that the list names for the model.
**Why:** OpenCode has no general effort setting. It has variants per model, and their names and number differ (`deepseek-v4.1-flash` has `low`, `high` and `max`, `kimi-k3` only `max`), so one list per tool can't express them. Without variants, the only way to set the effort was one fixed value in the config Secret for every task type. Saving doesn't check the list because a route outlives it (a custom model, an older update, an import). A chat does check it, because no free text may reach the CLI there.
**Accepting:** a saved variant that the model doesn't have reaches OpenCode as it is; a model list from before this change has no variants until the next update; the fixed effort that some refactoring calls ask for is not mapped to a variant.
**Not:** a fixed effort list for OpenCode; mapping Kiro or Claude levels onto variants.

### OpenCode 2: a call waits for its subagents; pipeline config sits above the workspaces
<!-- 2026-12-12 -->
**Rule:** The agent image runs OpenCode 2, pinned in `dockerfiles/agent.Dockerfile`. A call returns only when its session, every subagent it started and every background job have stopped; a timeout, cancel or kill stops them all. The pipeline's OpenCode config lives in `/app/workspaces/.opencode/opencode.json` and turns Code Mode off for its MCP servers.
**Why:** OpenCode 1 gets only critical fixes. In OpenCode 2, subagents run in the background, so a call that returned at the first idle moment would leave them editing the workspace while the pipeline commits. A config above the workspaces reaches every workspace and leaves the operator's own config alone. Code Mode would hide MCP tools and break the counts per tool.
**Accepting:** a call can take longer than its last reply; the wait uses experimental routes that may change without notice, with polling as the fallback; a subagent's tool calls are not counted, its tokens and cost are; the operator's MCP servers keep Code Mode unless the Secret turns it off.
**Not:** waiting only for the parent session; reading the session tree from the event stream alone; a config path in the home directory; migrating the operator's Secret to the OpenCode 2 format.
**Revisit when:** OpenCode adds a subagent's usage to its parent session (it would then count twice), or the experimental routes become stable.

### Linked issues in other repositories: a connection first, public repositories without one
<!-- 2026-12-22 -->
**Rule:** Whether an issue that is linked by URL is closed is read through the connection of its repository. Without a connection it is read anonymously from github.com or gitlab.com. Only a private repository needs a connection; without one the waiting issue is not dispatched.
**Why:** Teams wait for issues in public repositories that they do not own and cannot connect. An anonymous read cannot reveal a private repository and sends no token to a repository nobody connected.
**Accepting:** anonymous requests are limited, so an answer can be 15 minutes old.
**Not:** a connection's token for repositories it was not set up for; the public read when the connection that owns the URL fails to answer (a connection that cannot even tell that a URL is its own counts as none).
**Revisit when:** the limit of 60 requests per hour holds up real work.

## Pipeline behavior

### A gate verdict ends the run as completed, not failed
<!-- 2026-12-10 -->
**Rule:** When the analysis gate returns an issue (not ready, or won't do), the run ends `Completed` and the work item `Succeeded`; the issue label (`agent:state:needs-refinement`, `agent:state:wont-do`) comes from the run's `FinalLabel`, and the run's stored outcome (`RunOutcome`) says which verdict it was. Only a run that could not do its work ends `Failed`.
**Why:** A not-ready run that ended `Failed` showed as a failure on the Runs page, lowered the success rate and was counted twice by the attention badge, although the run worked.
**Not:** a new `WorkItemStatus` or `PipelineStep` per verdict; label routing that depends on the run status.

### Final quality gates run only when the cleanup changed the code
<!-- 2026-10-31 -->
**Rule:** After the pre-PR cleanup, the final quality gate pass runs only if `HEAD` or the working-tree fingerprint changed, or if either is unavailable. Otherwise the earlier passing report stands.
**Why:** On widow, 74 of 85 final passes in 7 days ran on code the cleanup had not touched, for 20 minutes or more each. The 4 that failed were flakes, not defects.
**Not:** a setting; comparing only the working tree (misses an agent that committed).

### Fixes after the code review are reviewed once, before the PR
<!-- 2026-12-17 -->
**Rule:** When the quality gate fixes or the cleanup change code after the code review, one review iteration with the same reviewers covers only those changes before the PR is created. Each reviewer gets its own earlier findings. Warnings in that pass get their quick-win fixes, but no `NOTE [WARNING]` comments, so the gates run again only when code really changed. The acceptance criteria check runs over the whole change and replaces the earlier report. If that iteration changes code, the quality gates run once more; their fixes are not reviewed again.
**Why:** The PR and its acceptance criteria table must describe the code that ships, and the run must read as one result: the earlier verdict is replaced, not followed by a second block. **Accepting:** an extra review round (reviewers and acceptance criteria check) on runs whose gates or cleanup changed code, and a gate re-run whenever that round edits code; a warnings fix that only adds NOTE comments counts as an edit.
**Not:** resuming the reviewers' earlier sessions (see "Code review always uses isolated sessions"; the gates take long enough for the prompt cache to expire, and fresh eyes suit code the reviewer never saw); a review of the review's own last fix; a review after post-PR CI fixes; a setting.
**Revisit when:** runs show defects slipping in through post-PR CI fixes, or the review of fixes runs on most runs and its cost matters.

### The workspace baseline runs next to the analysis
<!-- 2026-10-31 -->
**Rule:** The agent health check blocks, the workspace baseline runs in the background during the analysis, and code generation waits for it. The analysis prompts forbid builds and test runs. The baseline result goes into the code generation prompt so the agent fixes pre-existing failures as part of its change.
**Why:** The result only informs people and must only see the code before the agent changes it. Blocking the run on it cost about 30 minutes before any agent work started.
**Not:** a separate worktree for the baseline (pods have 1.5 CPU, and two builds at once would slow both); a transition back to `VerifyingBaseline` while waiting (the sidebar would mark the analysis steps as revisited).
**Revisit when:** the baseline's result is needed before the analysis.

### Confidence gate is intentionally fail-closed
<!-- 2026-07-04 -->
**Rule:** The analysis confidence gate treats unknown values as not ready, and any blocking issue forces not ready whatever the recommendation.
**Why:** The pipeline opens real PRs on real repos, and reviewer time is the bottleneck, so missing a valid run costs less than a broken PR. Analysis retries absorb transient model problems.
**Not:** fail-open with an early quality-gate check; strictness per project.
**Revisit when:** false negatives become a measurable drag (watch the `agent:state:needs-refinement` rate).

### Partial failure contract: enrichment steps are non-fatal, critical path steps are fatal
<!-- 2026-07-04 -->
**Rule:** Steps on the critical path (clone, branch, code generation, quality gates, PR) fail the run. Posting the review is on the critical path of a pull request review run: the run fails when its review cannot be posted. Enrichment steps (brain sync, PR description, feedback) log a warning, and the run continues. A new step is non-fatal unless a later step consumes its output.
**Why:** Whether anything downstream needs the output decides it, which is simpler than per-step configuration. The posted review is the only result of a review run, so a run that could not post it must not end as done.
**Not:** everything fatal; per-step fatality settings; retry first, then ignore.
**Revisit when:** a non-fatal step's silent failures cause consistent quality drops; then make it fatal.

### Cleanup step before PR is intentional quality polish
<!-- 2026-07-04; budget 2026-09-06; confirmed 2026-12-22 -->
**Rule:** On every run, after quality gates pass, a cleanup agent call removes debris from fix iterations (debug output, temporary files, verbose logging). The gates run again if it changed code ([Final quality gates](#final-quality-gates-run-only-when-the-cleanup-changed-the-code)). It runs in a fresh session, so it does not carry the run's history. Cleanup shares the retry budget. Its prompt limits it to the changed files and about 10 tool calls; the budget is soft, not enforced.
**Why:** Passing tests are not enough for a reviewable PR. Changes made late in a run can introduce bugs and inconsistencies, and the cleanup keeps the result consistent, even if most cleanups find nothing to change. Without the budget, agents spent hours linting the whole codebase; strict lint and format checks belong in CI. **Accepting:** cleanup failures use the shared retry budget.
**Not:** no cleanup; cleanup only after fix rounds; advisory cleanup without re-validation; a separate retry budget; removing the tool-call budget.
**Revisit when:** normal-size diffs keep exceeding the budget (raise it or sample files; don't remove it).

### Draft PR is the retry-exhausted fallback
<!-- 2026-07-04 -->
**Rule:** When quality gates still fail after all retries, the pipeline opens a draft PR with the work, labeled `agent:state:error`, instead of only failing the run. A run that stops because its credential's quota is used up or its login was rejected opens no draft PR: it is queued again ([A paused credential holds work](#a-paused-credential-holds-work-unless-its-route-row-names-a-fallback)).
**Why:** People see what the agent tried and can finish it without digging through logs.
**Not:** failing without a PR; a summary comment only.
**Revisit when:** abandoned draft PRs become a measurable housekeeping burden.

### A PR that changes quality-gate configuration stays a draft
<!-- 2026-10-10; updated 2027-01-01 -->
**Rule:** When a PR changes files that configure a quality gate (analyzers, coverage, lint or CI), or its list of changed files can't be read completely, the pipeline leaves it a draft and says why in the PR body. The same holds for a PR whose run read text by someone outside the repository. The run still ends as completed, with `agent:state:done`. After a rework that still changes such a file, a ready PR becomes a draft again.
**Why:** Fix rounds had widened coverage exclusions to get past the gate, and two such PRs were merged. The prompts ask agents to fix the cause instead, but a model can ignore a prompt. Marking the PR ready is a person's sign-off.
**Accepting:** an issue with `agent:state:done` can have a draft PR; a configuration change that a person wanted needs the sign-off again after each rework.
**Not:** a setting for the list of files; a separate label or a failed outcome.

### agent:state:done ordering: full pipeline + post-PR CI before label is set
<!-- 2026-09-30 -->
**Rule:** `agent:state:done` is set only after every step, post-PR enrichment included, has finished and CI on the PR's head commit has passed. A ready-for-review PR can exist while enrichment still runs. A CI failure on the head commit after promotion makes the run an error.
**Why:** A reviewer who sees `agent:state:done` must be able to trust that CI is green.
**Not:** done at PR creation (the old behavior marked failing PRs done); done after CI but before enrichment.
**Revisit when:** enrichment gets slow enough that the delay confuses operators, or post-PR CI is expected to fail.

### PR creation: draft-first then finalize, hybrid template + agent narrative
<!-- 2026-07-25; description file 2026-08-29 -->
**Rule:** The pipeline opens a minimal draft PR early. It then finalizes the PR with a generated body (issue context, input comments, acceptance-criteria table, footer) and the agent's Summary and Approach. The agent writes the narrative to `.agent/pr-description.md`; the narrative never comes from the agent's stdout.
**Why:** The early draft makes progress visible, the template guarantees the structure, and the narrative explains what and why. Stdout mixes in tool output and reasoning, which scrambled PR bodies in production. **Accepting:** without the file, the PR has only the generated part.
**Not:** fully agent-written bodies; template-only bodies; parsing stdout with markers.
**Revisit when:** reviewers find the narrative unhelpful; then drop it to save tokens.

### State labels have their own prefix, and a repository gets only the labels it uses
<!-- 2026-12-28 -->
**Rule:** Labels the pipeline sets to show a state are named `agent:state:*`; the labels a person adds to start or approve work are not. A result that waits for a person is always `agent:state:review`, whatever kind of run left it, and the comment says what to do next. The polling loop creates the labels of the features that are switched on, and no others.
**Why:** With 15 labels in one list, nobody could see which ones are theirs to pick. Only the pipeline knows which features a repository uses, and a label must exist before a person can pick it.
**Accepting:** `agent:state:review` alone does not say whether a plan or a triage waits. State labels still steer: `agent:state:error` and `agent:state:needs-refinement` block a new run until they are removed. A feature that is switched off leaves its labels behind.
**Not:** a review label per kind of run; removing `agent:generated`, which the refactoring scan, the duplicate check for sub-issues and the epic's parts on GitLab read; support for the former names.
**Revisit when:** people add state labels by hand, or expect a new `agent:next` to win over a leftover state label.

### Label swap: add-first ordering for crash safety
<!-- 2026-07-04 -->
**Rule:** A label swap adds the new agent label first, then removes the others.
**Why:** An issue must never be left without a status label, because operators couldn't see it. GitHub has no atomic label update. A brief two-label state is acceptable: dedup prevents double dispatch, and a person can tell the state.
**Not:** remove first, then add; an external lock.
**Revisit when:** GitHub adds atomic label updates, or two-label states confuse operators.

### External CI re-push: workaround for GitHub Actions webhook unreliability
<!-- 2026-07-04; merge before a force push 2026-12-21; refused after a history rewrite 2026-12-24 -->
**Rule:** When CI doesn't start for a pushed commit, the pipeline checks again and then pushes an empty commit to trigger it. Force-pushing agent feature branches is allowed. The same empty-commit re-push is also used to re-run a failed CI once on unchanged code before a fix round. When the branch moved on the remote since the run last checked it out or pushed it, a force push first merges that change (the difference to the commit the run last saw), so commits a person pushed during the run, or GitHub's "Update branch" with a merge commit, are kept. When it conflicts with the run's changes, or the branch history was rewritten during the run (an amend, a reset or a rebase, where a merge would bring back what was removed), the push is refused and no fix agent is started.
**Why:** GitHub Actions drops webhooks, and a dropped one never recovers, so waiting doesn't help. An empty commit works with any CI that triggers on push. **Accepting:** empty commits in agent branches; after such a merge only external CI checks the combined code, the local gates do not run again.
**Not:** longer timeouts; GitHub's workflow_dispatch API (not provider-agnostic); manual retry only.
**Revisit when:** webhook delivery becomes reliable, or CI moves to a provider with guaranteed events.

### MaxRetries=3 is an arbitrary but well-performing default
<!-- 2026-07-04; no-progress stop 2026-12-21 -->
**Rule:** The defaults are 3 quality-gate retries (4 attempts) and 2 analysis retries (3 attempts). Keep them until evidence says otherwise. The loop ends earlier when the fix agent changed neither the commit nor a file in two fix rounds in a row; that limit is a constant, not a setting.
**Why:** They are not calibrated, but they work well in practice; each retry costs tokens, and the same errors tend to repeat.
**Not:** formal A/B tests at this scale; retry counts by error type.
**Revisit when:** exhausted-retry draft PRs become a measurable problem (tune from data), or token cost matters (lower to 2).

### Failure history may include transient-wait entries — accepted noise
<!-- 2026-09-06 -->
**Rule:** The failure history that the agent receives, and that draft PR bodies show, also records iterations that only waited on a transient error such as a rate limit.
**Why:** This is known noise, not design, but the impact is low: draft PRs are rare, and the transient-retry cap limits it to 10 entries. **Accepting:** some stale entries in feedback prompts.
**Not:** recording only real fix attempts; that is correct, but the change must keep the retry loop's ordering invariant, so it is deferred.
**Revisit when:** feedback quality measurably suffers, or the transient cap is removed.

### Acceptance criteria parsing: regex-based, intentionally simple and deterministic
<!-- 2026-07-25 -->
**Rule:** A regex extracts acceptance criteria from an `## Acceptance Criteria` section (checkbox or numbered items); no LLM parsing. Issues without the section fall back to the issue's goals.
**Why:** The format is standard across trackers, and deterministic parsing never invents criteria; it trades recall for precision.
**Not:** LLM extraction for unusual formats; looser patterns.
**Revisit when:** a tracker uses a format the regex can't handle, or missed criteria become measurable.

### NonCompliant acceptance criteria as CRITICAL: hard contract, retry budget bounds cost
<!-- 2026-07-25 -->
**Rule:** A non-compliant acceptance criterion becomes a CRITICAL finding that forces another fix attempt. If it is still non-compliant when the retries run out, the PR ships with that status visible. The check runs once more after the last fix, so the status shown is that of the shipped code. A criterion that can't be checked in the workspace, such as a SonarCloud value, is `not_applicable`: the PR shows it as ⚠️, and it never forces a fix.
**Why:** Acceptance criteria are both the Definition of Ready and the Definition of Done. An agent that is still sure after several rounds is valid signal: the criterion may be infeasible, or the evaluator wrong. No code change can resolve a criterion the agent can't see. **Accepting:** the retry budget bounds the cost of evaluator false negatives.
**Not:** downgrading to a warning; confidence thresholds.
**Revisit when:** correct implementations regularly exhaust their retries on evaluator false negatives.

### Code review always uses isolated sessions (no Shared mode)
<!-- 2026-07-04; Shared mode removed 2026-09 -->
**Rule:** Review agents always start in a fresh session without access to the coding conversation. No shared mode exists.
**Why:** Models rate their own output as more correct when they see their own reasoning. Fresh-context review catches more errors and lets reviewers run in parallel.
**Not:** shared sessions with a different model; a choice per issue; shared mode as an escape hatch.
**Revisit when:** research shows that context-aware review with debiasing beats isolation.

### Multi-agent code review: specialized reviewers run in parallel
<!-- 2026-07-04; defaults updated 2026-10-02 -->
**Rule:** Several reviewers, each with one focus, run in parallel. By default, correctness, security and test-quality reviewers check every repository, and stack specialists (the .NET reviewer) check repositories with the matching label. A project can add its own project reviewer. The reviewer set is configurable.
**Why:** A reviewer that focuses on one concern catches what a generalist misses.
**Not:** one thorough generalist; only two reviewers; six or more (diminishing returns, noisy consolidation).
**Revisit when:** parallel review becomes too expensive; then compare findings per reviewer to see which roles earn their cost.

### Code review iteration: CRITICAL-only triggers re-review, warnings get one fix pass
<!-- 2026-07-25 -->
**Rule:** CRITICAL findings are fixed and reviewed again. Warnings and suggestions get one fix pass (a TODO is fine), and then the review loop ends. Zero findings end it at once. A maximum iteration count caps the loop.
**Why:** Only real defects justify another full round across all reviewers. Warnings are simple, and the refactoring loop picks up TODOs later. **Accepting:** human review is the only check for a bug introduced while fixing a warning.
**Not:** re-review after warning fixes; pass/fail without severity.
**Revisit when:** warning fixes often introduce new bugs.

### Adversarial review is a default pattern for all durable agent outputs
<!-- 2026-07-04 -->
**Rule:** Every step where an agent produces durable output (committed code, created issues, brain changes, posted comments) gets an adversarial review step with its own switch. Ephemeral output such as logs and status messages doesn't.
**Why:** In practice the adversarial reviewer always finds something to correct, critical bugs included, and a separate context removes self-attribution bias.
**Not:** review for code only; a case-by-case choice per feature; no review for internal artifacts such as the brain.
**Revisit when:** token cost becomes prohibitive and the measurable gain drops.

### Epic decomposition: two-phase with human gate
<!-- 2026-07-25; sub-issue size 2026-08-14 -->
**Rule:** In phase 1 the agent explores, plans, has the plan reviewed adversarially, posts it on the epic and sets `agent:state:review`. Phase 2 creates the sub-issues, and it starts only after a person sets `agent:epic-approved`. Each sub-issue is one agent run with one verification criterion and at most `MaxDecompositionSubIssueFiles` files (default 12).
**Why:** The human gate stops a bad plan from creating many issues that all fail. The limit of 12 rests on agents routinely handling changes of 10–15 files; it is a low-confidence estimate, not measured on sub-issues.
**Not:** auto-approval after a clean review (possible later); fully autonomous decomposition; a limit of 5 (fragments the work) or 20 and more (no evidence).
**Revisit when:** outcomes from 50 or more sub-issues show errors rising with file count, or auto-approval is built.

### Epic review: the third phase of the epic flow, when all sub-issues are closed
<!-- 2026-12-28 -->
**Rule:** Phase 2 ends with `agent:state:epic`. The loop reads the sub-issues of such epics on each poll and starts one review when all are closed. It judges the merged code against the epic's goals. The outcome follows from the goals, not from the agent's word: all met gives `agent:state:done`, anything else `agent:state:review`. With missing sub-issues, the review's comment is the new plan, and `agent:epic-approved` creates them. `DecompositionEnabled` is the only switch. The platform never closes the epic.
**Why:** Finished sub-issues do not add up to a finished epic, and nobody looks at what lies between them. The label only remembers that the epic was not reviewed since, so waiting costs no model call. The epic flow already has the plan, the human gate and the issue creation.
**Accepting:** a sub-issue closed without being built counts as closed; its goal then shows as missing. A person sets a state label for an epic split by hand.
**Not:** a mode of the triage run (built first and removed: another feature's switch, page and result); a review of the pull requests one by one; a schedule; a setting; sub-issues read from the epic's text.
**Revisit when:** most reviews find nothing.

### Sub-issues are linked to their epic natively where the platform supports it
<!-- 2026-12-11; GitLab links 2026-12-27 -->
**Rule:** After phase 2 creates a sub-issue, the hub links it to the epic: as a native sub-issue on GitHub, as an issue link on GitLab, also across repositories. The link is best-effort: a failure is logged and never fails or repeats the creation. Only decomposition runs link. An epic's parts are read from these links alone. On GitLab, whose links have no direction, a part is a linked issue with `agent:generated`, and the epic is the only linked issue without it.
**Why:** The epic then shows its children, and an implementation run finds its epic and the other parts without reading issue text. Issue texts name far more issues than the epic's own parts.
**Accepting:** when the link fails, the sub-issue has no parent; the `Depends on` lines and the summary comment on the epic still list the work. A run dispatched in the second between create and link does not see its parent. On GitLab, parts written by hand need the label `agent:generated`. An epic is not recognized when it carries that label itself, or when the part is also linked to another ordinary issue. Generated issues that are linked to the same ordinary issue are read as its parts.
**Not:** a new hub method in which the agent names the parent; text such as "Part of #N" in the sub-issue body; finding parts by parsing issue text.

### Triage: project-wide investigation, issues created by a person in the app
<!-- 2026-10-10 -->
**Rule:** A triage run has the project's scope wherever the report came from: it reads every enabled repository of the project (the executor's writable, the others read-only clones), lists the issues of every enabled tracker, and its drafts may target any enabled repository. The agent only reports; it never creates issues (the hub refuses it). A person with `operator` on the triage's project reviews, edits and creates the drafts in the app, one by one or together, and the API creates them in the tracker of each draft's repository. Label triages are approved in the app too; there is no approval label.
**Why:** A bug report rarely knows which repository holds the cause, so tying the scope to the reporting tracker (as the [epic scope](#epic-scope-tracker-of-record-determines-sub-issue-routing--intentional-same-rationale-as-111) does) would hide the cause; this is the epic scope's "Revisit when" case, solved with a new concept instead of loosening the tracker check. Creating issues from reviewed, editable drafts keeps a person between a guessed root cause and implementation runs, and an app action can't be set by an agent.
**Not:** an `agent:triage-approved` label; a second agent run that writes the issues; auto-creating drafts after a clean review; per-template triage scope.
**Revisit when:** reviewers routinely create every draft unchanged; then consider auto-creation behind a switch.

### Triage: the agent writes what it investigated
<!-- 2026-10-10 -->
**Rule:** "What the agent investigated" (hypotheses, every check with where, why and result, and what it did not check) is part of the agent's result file and is shown as written. Checks per source are counted from that list.
**Why:** People judge an RCA by whether the agent looked in the right places, and the agent knows why it ran each check. **Accepting:** the list can be incomplete or embellished; the adversarial review checks every entry for a source.
**Not:** replacing the list with the real tool calls, or linking each check to the call that made it: agents don't see call IDs and Kiro prints none. The page shows the real calls per server next to the list instead ([tool calls](#runs-record-their-mcp-and-web-tool-calls-by-name-and-count)).
**Revisit when:** reviewers find investigated lists that don't match what the run did.

### Refactoring consolidation loop: autonomous up to PR creation, merge is human-gated
<!-- 2026-07-25 -->
**Rule:** The refactoring loop runs from proposal through review, issue creation, implementation and PR without human approval, and it may create up to `MaxRefactoringProposals` (at most 10) issues per scan. Merging stays a human action.
**Why:** Adversarial review, wont-do tracking and `agent:state:needs-refinement` gate quality well enough before the merge review, and the merge is the human checkpoint.
**Not:** approval at issue creation; auto-merge for small issues.
**Revisit when:** merged loop PRs keep causing regressions, or more than 30% of proposals end as `agent:state:needs-refinement` or `agent:state:wont-do`.

### Refactoring scan issues are independent; ordered work goes through epics
<!-- 2026-10-10 -->
**Rule:** A refactoring scan creates issues that do not depend on each other and writes no `Depends on` lines. Work that needs an order goes through the human-approved epic workflow.
**Why:** In the scans from 2026-10-02 to 2026-10-10 the agents never ordered proposals (0 of 70 issues), and proposals of one batch that share a file merged fine in parallel. The unused field made the prompt contradict itself.
**Not:** title-based ordering between the proposals of a batch; dependencies on the issues of earlier scans.
**Revisit when:** proposals of one batch keep conflicting with each other, or a finding keeps being dropped because it needs an ordered split.

### Refactoring proposal quality bar
<!-- 2026-07-04 -->
**Rule:** A refactoring proposal becomes an issue only if it touches a hotspot (recent git activity, not counting commits of the scan's own issues), one agent can do it in one run (fewer than 30 files), and the evidence is concrete (files and pattern instances, not advice). The adversarial review enforces this.
**Why:** The bar must be high enough to avoid noise and low enough to catch real debt; outcome data (done vs. wont-do) should move it over time.
**Not:** fixed complexity or duplication thresholds; filtering by scope only; leaving calibration entirely to the operator.
**Revisit when:** more than 50% of proposals are wont-do over 90 days; the system is then too aggressive.

### Zero open-issue context on decomposition run: InfrastructureFailure, not agent failure
<!-- 2026-09-22; cause corrected 2026-09-25 -->
**Rule:** A decomposition run that downloaded zero open issues and produced no plan fails as an infrastructure failure, not as an agent failure.
**Why:** Without issue context the agent can't plan. The orchestrator is at fault, so the failure must not use up the agent's retry budget.
**Not:** a generic failure; an immediate retry on zero context (it could loop while the cause lasts).
**Revisit when:** infrastructure failure covers several causes that need different recovery.

### Provider calls that agents make through the hub are retried in two tiers
<!-- 2026-09-22; updated 2026-10-03 -->
**Rule:** Provider calls that agents make through the hub get a second, longer retry tier on top of the provider's own short retry budget, capped at about two minutes.
**Why:** GitHub blips (short outages, rate-limit surges) outlast the inner budget. An outer tier gives a longer recovery window without inflating every call's inner retries.
**Not:** one tier with a longer inner budget; no outer tier.
**Revisit when:** GitHub becomes measurably more reliable, or the outer tier hides failures that should surface.

### PR rework is its own trigger
<!-- 2026-12-28 -->
**Rule:** `agent:next` on a pull request never changes code; `agent:rework` does.
**Why:** Reading and writing are different permissions of the user, so the app does not guess from the review state which one is meant. A rework adds commits only, because the branch belongs to a person.
**Accepting:** a user who wants a review's findings fixed adds a second label, and resolves a merge conflict by hand before asking again.
**Not:** guessing from the review state whether `agent:next` asks for a review or a change; `@agent` comments as the trigger.
**Revisit when:** people regularly expect `agent:next` to change a PR.

### Conflict rework re-queues only issues a finished run left
<!-- 2026-09-21, revised 2026-12-23 -->
**Rule:** When a pipeline PR (branch `feature/auto-*` in the repository itself; a PR from a fork never counts) conflicts with main, each issue linked to it goes back to `agent:next` if it carries `agent:state:done`, `agent:state:error` or `agent:state:needs-refinement`. An issue with an active label, `agent:state:wont-do`, `agent:state:cancelled`, a triage label or no agent label stays as it is.
**Why:** An open conflicted PR needs rework whichever way its run ended, so all three labels a finished run leaves qualify. The links come from text anyone can write: the PR's title and body, and any issue that mentions the PR. `agent:next` is the human acceptance signal, so only issues the pipeline already ran on are re-queued; only an explicit human decision to abandon the issue stops their rework.
**Accepting:** an issue a person relabelled by hand (agent labels removed, or moved to triage) is no longer re-queued by conflict rework; to rework its PR, set `agent:next` by hand.
**Not:** re-queueing from any label except the abandonment ones (the rule until 2026-12-23); blocking `agent:state:done`; recognising the pipeline's PRs by branch name alone.
**Revisit when:** an `agent:state:done` issue is re-dispatched although its PR was already merged or closed; then also check the PR state.

### Stale-branch cleanup spares only branches with queued or running work
<!-- 2026-09-21 -->
**Rule:** Stale-branch cleanup spares a branch whose issue has a queued or in-progress label: `agent:next`, `agent:state:in-progress`, `agent:epic`, `agent:epic-approved` or `agent:state:review`. Done, error, needs-refinement, wont-do and cancelled labels don't protect a branch; an open PR does.
**Why:** Cleanup is for branches left over after a merge or an abandonment, so only labels that mean work is queued or running protect a branch.
**Not:** all non-terminal labels; the full label state machine.
**Revisit when:** a new active-work label is added; it joins the set if it means work is in progress.

### Conflict rework is skipped when the active runs can't be read
<!-- 2026-09-22 -->
**Rule:** If housekeeping can't get the set of branches with active runs, it skips all conflict-rework swaps for that cycle.
**Why:** A swap onto an issue that already has a run causes a double dispatch and a stuck label state that needs manual repair. A one-cycle delay costs nothing because the loop retries; safety beats speed for background work.
**Not:** fail-open with partial data (a truncated list looks like "no active runs").
**Revisit when:** list failures block urgent rework for several cycles in a row; then accept recent last-known data.

### Housekeeping updates one branch at a time per repository
<!-- 2026-08-14 -->
**Rule:** The housekeeping concurrency limit defaults to 1: one branch update in flight per repository per poll tick.
**Why:** Housekeeping acts as a merge queue, and the work happens in CI, which runs serially; more updates in flight buy nothing. This is the right long-term default, not a cautious start.
**Not:** a higher default for parallel CI setups.
**Revisit when:** repositories with independent CI pipelines would really merge faster with parallel updates.

### Pull requests with failed checks are updated last
<!-- 2026-12-25 -->
**Rule:** When a required check failed on the head commit of a PR, housekeeping updates its branch only after all other PRs that are behind, pipeline and human ones. The PR is never left out: when no other PR needs the slot, it is updated as usual.
**Why:** Git can merge main without a conflict and the code still breaks. An update rarely repairs that, but it holds the only update slot for a whole CI run while PRs that could be merged wait. The failure can also come from a flaky test or a broken main, so the PR must get its turn again. **Accepting:** in a quiet repository, a PR that cannot pass still costs a CI run each time main moves.
**Not:** holding such a PR back for a fixed time; counting failures; counting optional checks, which don't block a merge.
**Revisit when:** PR rework by label is in use, so that such a PR could be handed to an agent.

### GitHub mergeability mapping: correctness-driven, conservative null for unknown states
<!-- 2026-08-14 -->
**Rule:** For housekeeping slots, GitHub's `blocked` and `unstable` merge states, and every state without an explicit mapping, mean that CI is still running: the slot stays in flight. `clean`, `dirty`, `draft` and `has_hooks` free the slot.
**Why:** GitHub reports `blocked` for the whole CI run when required checks exist. Treating it as done would free the slot before CI starts and defeat the concurrency limit.
**Not:** mapping `blocked` or unknown states to done.
**Revisit when:** GitHub changes or adds merge states.

### AgentTimeout is the only agent time limit
<!-- 2026-08-29; 2026-09-06; 2026-09-21 -->
**Rule:** `AgentTimeout`, which projects can override, is the one wall-clock limit for work-item and consolidation agents. The stall monitor kills an agent after `AgentTimeout` of silence, and the Kubernetes deadline is `AgentTimeout` plus a fixed 60 seconds as a last-resort backstop. Chat pods are separate: they have their own maximum duration and idle timeout.
**Why:** Two settings for one concern drift apart; a Helm value once silently overrode per-project timeouts. The application kills first, and Kubernetes only catches a kill that failed.
**Not:** a separate Helm job timeout; a separate stall-kill timeout; a global-only timeout.
**Revisit when:** never for the single source. If a safety cap independent of `AgentTimeout` is needed, add it under its own clear name; if silence kills confuse operators, a separate stall-kill timeout becomes justified.

### How often agent health is polled is a global setting
<!-- 2026-09-21 -->
**Rule:** How often the stall monitor polls agent health is global; how often it warns can be set per project.
**Why:** Poll frequency multiplies health calls across every active run of every project, which is a system resource concern. Warning cadence is a per-project UX choice.
**Revisit when:** a project needs a different poll frequency.

### Stall warnings repeat without escalating
<!-- 2026-09-21 -->
**Rule:** Stall warnings repeat at Warning level in the same format until the kill, which logs separately at Error ("Forcefully terminating").
**Why:** Repeated warnings show that the chain is alive but silent, not that a kill is near; counting them in Grafana gives the stall duration. An Error before the kill would duplicate the kill's own Error.
**Not:** escalating the last warning; growing intervals.
**Revisit when:** operators can't tell slow agents from imminent kills; then add one "kill imminent" line, not escalation.

### SignalR reconnection: chat pods reconnect indefinitely
<!-- 2026-07-04; updated 2026-08-16 -->
**Rule:** Chat pods retry their SignalR connection forever, with exponential backoff capped at 120 seconds plus jitter. Work-item pods end with their job anyway.
**Why:** Chat pods use SignalR for their whole life and must recover when the API restarts. The idle-kill circuit removes idle chat pods within about 90 seconds regardless, so endless reconnects don't leak cluster resources.
**Not:** self-termination after a set time.
**Revisit when:** chat pod cost during long outages becomes measurable; then cap reconnection for chat pods.

### Consolidation scheduling: automatic start after N, without autonomous churn
<!-- 2026-10-10; 2026-12-25 -->
**Rule:** The two consolidation counters and thresholds (0 = off): `AutoBrainConsolidationAfterRuns`, `AutoRefactoringScanAfterClosedIssues`. All default to 0 — nothing starts automatically until an operator sets a threshold. Both can also be started by hand: from the Consolidation page (global operator), a refactoring scan also from its repository page (operator on the project), and the review of a brain that a project owns also from the project page (admin on the project). The review of a global brain belongs to no project: it runs with the global settings and the global Consolidation route, and only global users see it.
**Why:** People forget to run consolidation; the owner wants both to start automatically, but without self-feeding code churn. The refactoring scan never auto-dispatches issues (no `agent:next`), counts only issues it did not create, and is suppressed by backpressure when open proposals are at the limit. A review can change every line of a brain, so one project's tools and steering never run in the review of a brain that others use.
**Accepting:** The refactoring counter counts closed issues updated since the last scan (the tracker filters by update date, not close date).
**Not:** A fixed timer; counting the scan's own issues; auto-dispatch from automatic scans.
**Revisit when:** Automatic scans pile up unreviewed issues despite the backpressure.

## Agents and context

### Agent provider abstraction supports N backends as first-class citizens
<!-- 2026-07-04; updated 2026-10-10 -->
**Rule:** Kiro, OpenCode and Claude Code are all full agent backends. Kiro is the main development focus; OpenCode and Claude Code are maintained as peers, not best effort. The provider abstraction allows more backends.
**Why:** Provider diversity enables competitive evaluation and model or runtime flexibility.
**Not:** a single backend; OpenCode only as a proof of extensibility.
**Revisit when:** a fourth backend is added, or keeping all three creates a disproportionate test burden.

### OpenCode health monitoring: session-status polling, not OS process signals
<!-- 2026-09-21 -->
**Rule:** Kiro reports health from its OS process. OpenCode has no subprocess, so it reports health by polling session status (OpenCode 2: the running sessions and the call's background jobs; liveness is `/api/info`, which must return the server info — OpenCode 2 answers unknown paths such as v1's `/global/health` with its web app and HTTP 200). Process-death counts are therefore always 0 for OpenCode: that is expected, not a telemetry gap, and the session summary in its stall warnings is the equivalent signal.
**Why:** Both give the stall monitor actionable signal through the same health status, and SSE disconnects are normal, so they must not count as process deaths.
**Not:** treating an SSE disconnect as a process death.

### Kiro token/cost telemetry: provider subscription limitation, not a permanent design choice
<!-- 2026-09-30 -->
**Rule:** Kiro runs record session count, elapsed time and the peak context size. Token and cost values stay zero, and the UI hides those tiles and columns when there is no token data.
**Why:** The Amazon Q subscription doesn't expose token usage through the Kiro CLI. This is a provider limitation, not policy: capture usage as soon as it is exposed.
**Not:** estimating tokens from output or time (misleading); always showing N/A columns (clutter).
**Revisit when:** the Kiro CLI or Amazon Q exposes usage in a parseable form.

### Filesystem-as-context: workspace files are the context delivery mechanism
<!-- 2026-07-04; updated 2026-10-31 -->
**Rule:** The pipeline gives agents context as workspace files (`.agent/`, `.brain/`, steering files): prompts say what to do, and files say what the context is. Agents also return structured output as files, not on stdout.
**Why:** Inline context made prompts too large and caused escaping problems. People can inspect files, and they survive crashes.
**Not:** inline prompt context; a hybrid split.
**Revisit when:** agents often fail to read the referenced files.

### Steering content: project vs. repo are complementary, not competing
<!-- 2026-07-04 -->
**Rule:** Project steering (team preferences, style, behavioral limits) and repository steering (architecture, dependencies, repo conventions) reach the agent as two separate parts with no precedence rule. The agent resolves any ambiguity from context.
**Why:** They cover different concerns, so they shouldn't conflict.
**Not:** repo steering overriding project steering; a merge with priority markers; one combined file.
**Revisit when:** real conflicts between the two confuse agents.

### Open issue context: cross-issue awareness to prevent conflicting parallel changes
<!-- 2026-07-04; recently closed issues for decomposition since 2026-07-10, closed issues for triage since 2026-12-23 -->
**Rule:** Decomposition and triage agents get up to 50 open issues (configurable; for a triage per tracker) as files, so they know about work in flight. A decomposition gives up to a quarter of these slots to issues closed in the last 30 days, marked as closed. A triage also gets the 200 most recently updated closed issues per tracker, with an index of one line each: it reads the index and opens only what fits. A closed issue is a lead, so it checks that the fix is in the code and in the version that was running.
**Why:** Without knowledge of sibling work, parallel agents make conflicting changes, especially within epics. Closed issues show a decomposition what is done, and a triage whether a problem was reported or fixed before, also where commits name no issues. The cap prevents context overload; the index does that for a triage.
**Accepting:** older closed issues are missing; authors the closed listing does not show to be on the repository count as unverified there.
**Not:** no cross-issue context; epic siblings only; for a decomposition, closed issues without a time limit.
**Revisit when:** agents still make conflicting changes.

### Implementation runs get their linked issues as optional context
<!-- 2026-12-11 -->
**Rule:** An implementation run gets, as files, its issue's native parent (where the tracker has one) and the issues its description mentions as `#N` or `GH-N`, at most 5 in total. The analysis and implementation prompts call them optional and say the run's own issue is the task: the agent does not implement a linked issue's scope, and the analysis does not reject an issue because of a linked one.
**Why:** An issue that is one step of an epic often keeps its intent in the epic, and review runs already read the issues a pull request refers to. The native parent comes first because it works across repositories and does not depend on how the issue text is written.
**Accepting:** a mention can fetch an unrelated issue (a number in a code sample) and use one of the 5 slots. `owner/repo#N` and issue URLs are not followed. Rework, code review and fix prompts get no hint about these files; the acceptance-criteria check is told to evaluate only the run's own issue.
**Not:** the 50 open issues that decomposition and triage get; requiring the agent to read the files; letting the agent look issues up through an MCP server (not available for every tracker, and its text is not marked as unverified input).
**Revisit when:** agents implement a linked issue's scope or reject issues because of a linked one.

### A run on one part of an epic is told where its scope ends
<!-- 2026-12-27 -->
**Rule:** An implementation run whose issue is a part of an epic gets a list of the epic's other parts with their state, in the prompts of analysis, implementation, rework, code review and fixes. It builds only its own part and names anything else that is missing in the pull request. Reviewers do not report another part's work as missing, and report it when a change does another part's job. The list is read from the tracker when the agent claims the work.
**Why:** Without the list, an agent builds what the next issue is for, and a reviewer that asks for it makes the fix round build it. Two pull requests then change the same code.
**Accepting:** only parts that are linked to the epic count. When the tracker cannot be read, the run starts without the list. Titles of parts in private trackers reach the prompt; the agent is told to refer to parts only by number or link.
**Not:** the plan comment as the source (it stays on the epic after it was rejected or changed); rejecting an issue because another part is still open; the list for separate pull request reviews.
**Revisit when:** runs still build another part's work, or leave out work of their own because of the list.

### Brain: runs propose with evidence, a review admits by recurrence, every run gets the skills
<!-- 2026-10-25; 2026-12-25 -->
**Rule:** The brain is plain files in a git repository that repositories can share. Each implementation run writes one inbox file: up to five lessons and the evidence. Only brain consolidation, the review, changes the skill files that every run gets. A cause becomes a repository line when it recurs in two issues or a person raised it, and a shared line when it recurs in two repositories. No person approves a line; the pipeline validates every review before it pushes. The global admin can make a brain read-only globally or for a project, a project admin for a repository: it is then not written from there, and runs get a read-only token where possible.
**Why:** When runs appended freely, the store grew to 1 MB, 90% written by agents about themselves. Half of the runs never read it, and known failure causes recurred.
**Accepting:** run pods hold a write token for the brain, so validation is the guard; repositories that share a brain share their evidence; every project admin can select a global brain; GitLab and personal access tokens can't be narrowed, so give each brain its own token.
**Not:** agents writing knowledge files; regenerating skill files; expiring skill lines by age; a database store; retrieval by a subagent.
**Revisit when:** some projects, but not all, should share a brain, a wrong shared line reaches runs, or recurrence stops dropping.

### Prompt architecture: layered composition with non-overridable structural guardrails
<!-- 2026-07-25 -->
**Rule:** Prompt content (focus areas, checklist items) can be overridden per project. The structure around it (scope fences, thoroughness and calibration footers, the verification clause) is fixed in code and not configurable.
**Why:** Users customize what the agent does; the pipeline controls how it behaves. The structural parts are research-backed behavioral guardrails, and the pipeline flow is strict by design. **Accepting:** prompt changes need a deploy.
**Not:** a template engine for everything; hot-reloaded prompt files; automatic prompt optimization.
**Revisit when:** never for the split; if several teams need different calibration, make only the calibration tunable.

### Prompt versioning: out of scope, scale doesn't justify the infrastructure
<!-- 2026-07-25 -->
**Rule:** Git history is the only version record for prompts, and changes apply to all runs on deploy. No version numbers, changelogs, A/B tests or evaluation pipelines.
**Why:** Prompts change rarely, adversarial review catches prompt regressions, a revert is quick, and no teams with different prompt needs exist.
**Not:** content hashes in telemetry; semantic versions on prompt constants.
**Revisit when:** several teams share the system, or a prompt regression took days to find because telemetry couldn't correlate it.

### Feedback loop: data collection only, automated calibration explicitly deferred
<!-- 2026-07-04; 2026-07-25 -->
**Rule:** Feedback from every run is collected and shown on the run page and on Insights, and refactoring outcomes (done vs. wont-do) are tracked. No setting or gate adjusts itself: the operator sees the results and decides. Only the brain review feeds results back into runs, as skill lines ([Brain](#brain-runs-propose-with-evidence-a-review-admits-by-recurrence-every-run-gets-the-skills)).
**Why:** No safe design for automated calibration exists, and premature automation compounds errors.
**Not:** auto-disabling proposals above a rejection rate; auto-creating issues from suggestions; closed-loop changes to settings, gates or prompts.
**Revisit when:** the data shows stable patterns that a safe automatic rule could act on.

## Data and serialization

### Dual JSON options: strict write (Default), lenient read (Lenient)
<!-- 2026-07-04 -->
**Rule:** Data that the orchestrator controls is written in one strict, canonical format. Agent-produced JSON and user-edited configs are read case-insensitively. New reads of agent output use the lenient options; new writes of orchestrator state use the strict ones.
**Why:** The system is authoritative on what it writes but can't trust LLM formatting; lenient reads prevent data loss from casing differences.
**Not:** one set of options; strict parsing with error messages that teach the agent the format.
**Revisit when:** structured outputs guarantee the formatting.

### Enums in agent-produced JSON: snake_case names, always parseable
<!-- 2026-07-04 -->
**Rule:** Enum values that an LLM produces use snake_case names (`not_ready`, `non_compliant`); enums only the orchestrator writes keep PascalCase. Every enum value that can appear in agent JSON must parse. Whether an enum carries its own converter or relies on the global options is free.
**Why:** LLMs produce snake_case more reliably, and explicit names plus lenient parsing give two layers of safety.
**Not:** PascalCase or snake_case everywhere; one mandatory converter style.
**Revisit when:** a bug traces to a missing converter; then require self-annotation for agent-facing enums.

### No schema versioning — append-only config evolution via nullable properties
<!-- 2026-07-04 -->
**Rule:** Configuration has no version field. New properties get defaults. Renames and type changes are avoided: to change a meaning, add a new field and retire the old one. A removed field leaves its key retired, so stored data still loads. One-time data migrations are fine; version gating is not.
**Why:** The same build always writes and reads the data (the homogeneous deployment that MessagePack also relies on), and the system is still a work in progress, so a schema version is premature.
**Not:** a version field with migrations per version; JSON Schema validation at startup.
**Revisit when:** a stable 1.0 needs backward compatibility with old configs, or a breaking change is unavoidable.

## Configuration

### Settings are read, offered and range-checked — one record, four scopes
<!-- 2026-10-15 -->
<!-- size-ok: four rules that belong together -->
**Rule:** Four rules for pipeline settings:
1. Every setting is read by code. A setting nothing reads is removed, not wired up, and its MessagePack key is retired.
2. Every setting has a field on a settings page and a row in `docs/configuration.md`, except four internal fields that are not settings. Tests enforce both.
3. A value outside its range is refused when global settings, a project or an import is saved. A stored project override outside its range is skipped with a warning, so it affects only its own setting.
4. The scopes stay as they are: global settings, project overrides, the pipeline job template (bindings, workflow switches, `BrainReadOnly`, housekeeping limit, and the repository's stack labels, routing rows, secrets, setup steps, steering and blacklist), the connections (credentials, and the project that owns them) and the agent and quality catalogs. The record is not split, and system settings are not moved to Helm.

A setting's limits are standard `[Range]` attributes, the one source for the API check, the resolver and the settings pages' input limits.
**Why:** A 2026-09-27 review found settings that did nothing, working settings without a field, limits that differed between pages, and one bad project override discarding all of the project's overrides. Code review settings now live on one Code Review page. A repository connection can be global and shared, so repository settings live on the template, which belongs to one project.
**Not:** a settings registry that generates the pages and the docs table (a large UI rewrite that loses the hand-tuned layouts); system settings in Helm (more restarts, no problem solved); project-level agent routing (its trigger is in [Agents are routed per task type](#agents-are-routed-per-task-type-stack-labels-pick-quality-gates-and-reviewers)).
**Revisit when:** the guard tests or the hand-written pages become the main cost of adding a setting; then generate the pages from the attributes.

### Project review: one project reviewer per project, with read-only clones of the project's other repositories
<!-- 2026-10-02 -->
**Rule:** A project can turn on a project review. Its reviewer joins every code review of the project's repositories, in implementation runs and PR review runs, after the reviewers that the repository's labels pick. It shares their findings, inline comments and fix rounds. It reads read-only clones of the project's other repositories, which never reach the diff or a commit. It checks the change against the whole project: cross-repository contracts, decisions in the connected MCP servers, documentation and brain lessons for this project. A fix that belongs in another repository is a `[WARNING]`, so fix rounds don't chase it. The settings page edits one reviewer, and the project stores a list. Project epics use the same clones.
**Why:** Repository stack labels choose reviewers, and they describe the tech stack: the same labels pick the quality gates. A reviewer that knows the product doesn't fit them. **Accepting:** a GitLab or personal-access-token repository keeps its own token for the clone. The agent strips the token from the clone, blocks pushes and deletes a clone it can't make read-only, but the run still holds the tokens of the project's other GitLab repositories. Use short-lived project access tokens.
**Not:** "product labels" on repositories (stack labels describe the tech stack and also pick the quality gates); a shared reviewer catalog (project instructions are project-specific); letting a project pick label reviewer sets (adds no project knowledge).
**Revisit when:** projects need several distinct reviewers in the UI, or GitLab tokens can be narrowed to read-only.

### Project overrides: nested settings deep-merge
<!-- 2026-07-04; 2026-07-25 -->
**Rule:** A project override of a nested settings object replaces only the sub-settings it sets; the others keep their global values. A scalar override applies when it is set.
**Why:** Replacing the whole object would silently reset unrelated sub-settings.
**Not:** replacing the whole object; merge behavior configurable per object.
**Revisit when:** another nested object becomes overridable; a guard test forces it through the same merge.

### 1:1:1 template binding: one repo, one tracker per enabled template — intentional constraint
<!-- 2026-09-30; 2026-12-25 -->
**Rule:** Each enabled template is bound to exactly one repository and one issue tracker, and no two enabled templates share either. Disabled templates are exempt. Saving a template enforces this across all projects, and so does a project admin's change of a connection. A global admin's change is not refused; the Pipelines page lists the conflict.
**Why:** Issue, template and PR stay one-to-one, so no agent has to decide what to implement where; that is out of scope. Multi-repo work goes through project epics, which dispatch to single-repo templates.
**Not:** multi-repo templates; shared trackers with multiplexing; no enforcement (duplicate dispatch).
**Revisit when:** project epics can't serve a multi-repo case; then add a new multi-repo concept instead of relaxing this rule.

### Epic scope: tracker-of-record determines sub-issue routing — intentional, same rationale as 1:1:1
<!-- 2026-09-30 -->
**Rule:** An epic's tracker decides where its sub-issues may go. An epic in the project's epic tracker gets full project context and can route to any repository in the project. An epic in a template's own tracker stays in that tracker. No flag grants cross-repo routing; move the epic instead. The scope comes from the live config when the work is claimed.
**Why:** Routing ownership stays unambiguous, for the same reason as 1:1:1.
**Not:** an opt-in cross-repo flag for template epics; the dispatching template's scope.
**Revisit when:** an epic in a repository tracker needs cross-repo routing without the project tracker; then add an explicit mechanism, and don't loosen the tracker check.

### Agent concurrency: Helm sets the ceiling, the UI the operator's limit; chats count
<!-- 2026-11-05 -->
**Rule:** Four optional limits cap how many agents run at once: one per job template and one for all agents, each set in the Helm chart (`jobTemplates[].maxConcurrent`, `workDistribution.maxConcurrentAgents`) and on Settings → Agents → Capacity. A Helm value is a ceiling: the lowest limit that is set applies, so the UI can lower a limit but never raise it, and a UI value above Helm is kept but does not apply. 0 or no value means no limit. Running agents are counted from the agent Jobs that have not ended: pipeline runs, consolidation, triage and chats. A Helm limit refuses a chat; a UI limit never does, it only holds pipeline work. One lock covers every agent start, work items and chats alike, from the count to the Job's creation. A UI change applies at the next dispatch without a restart; a change to the job templates restarts the API and the Job Controller.
**Why:** The Helm values say what the infrastructure can carry (four Kiro PVCs, at most four Kiro pods); the UI values say how much of that the operator lets the agents use today. The one limit before, `maxConcurrent` per template, had no total, needed a Helm change and a restart, ignored chats and counted database rows instead of pods. The UI limits are stored next to the routing table, not in `PipelineConfiguration`: they belong to the Agents settings, and the configuration record goes to every agent pod. The Helm global limit is an infrastructure fact like `maxConcurrent`, so "system settings are not moved to Helm" still holds.
**Accepting:** counting is per namespace, so two releases in one namespace count each other's agents; a chat launch may wait up to a minute for the lock; with UI limits reached, an open chat makes pipeline work wait longer.
**Not:** a UI value that overrides Helm upward; the limits in `PipelineConfiguration`; counting work-item rows in the database; slots reserved per job template.
**Revisit when:** limits per project are needed.

### A paused credential holds work unless its route row names a fallback
<!-- 2026-11-07; fallback routes 2026-12-18 (spec 061) -->
**Rule:** Every route is billed to a credential: Kiro, Claude subscription, Claude API key, or one OpenCode credential per backend. When an agent reports that a call's credential has used up its quota or had its login rejected, the API pauses that credential (until the reset time the provider names, or until resumed) and, unless the run continues on its fallback, ends the run without a draft PR, puts the issue back to its queue label and queues the same work as a new work item, with its retry count, priority and enqueue time. A route row can name one optional fallback. It takes new work while any credential of the row's route is paused, when Fallback routes is on and the fallback is available; dispatch goes back to the route as soon as its credential is available, and there is one level. A refused run continues in its pod when the fallback is on the same job template (Claude Code, or OpenCode with the same Base URL), at most once per run. Otherwise work waits as before, with the pause as its reason; chats on a paused credential are refused and never fall back; work on other credentials runs. Global operators pause and resume by hand. An automatic pause never replaces an operator's pause. Waits that only an operator ends sort behind other queued work, and a stop for a credential and fallback credential pair, or for a template, applies only to the dispatch loop's current cycle, so held work never blocks other work. Like [Agent concurrency](#agent-concurrency-helm-sets-the-ceiling-the-ui-the-operators-limit-chats-count), the pause is global: one Kiro subscription serves every project.
**Why:** On 2026-11-02 the Kiro monthly limit ran out during a batch: 35 runs failed one after another as agent errors, each with a draft PR and `agent:state:error`, and the queue kept dispatching into the wall. A profile's enabled flag could not express "this subscription is empty until the 1st" and was removed with the Claude `auto` mode, which silently switched between subscription and API key. A fallback is optional and per row because an unattended switch usually lands on a paid API key, so the admin chooses which task types are worth it.
**Accepting:** an operator still has to notice the banner where a row has no fallback; a requeued run starts from scratch; one fallback level; a pause by hand or by threshold does not move a running run; a run that switched counts under its fallback's model on `pipeline.run.outcomes`; a fallback to the API key is billed per token.
**Not:** fallback chains; a fallback for chats; moving running work when a credential is paused by hand or by threshold; retrying a used-up quota; a profile enabled flag; a draft PR for a run that hit a provider limit; moving the ended item back to Pending; a fallback to any profile that no route row names (see [Agents are routed per task type](#agents-are-routed-per-task-type-stack-labels-pick-quality-gates-and-reviewers)).
**Revisit when:** one fallback level is not enough, or a tool other than OpenCode gets several credentials.

### Prefer the Claude subscription over the API key
<!-- 2026-11-07 -->
**Rule:** A Claude Code profile names its credential: `subscription` (the default) or `apiKey`. The CLI gets exactly that one. A profile whose credential is missing from the agent Secret fails before any agent call and pauses that credential. The startup step and the config import turn the former `auto` (and any unknown value) into `subscription`.
**Why:** `auto` picked the API key whenever one was configured, so a deployment with both paid per token without anyone choosing it, and a used-up key could not be told from a used-up subscription.
**Not:** `auto`; falling back to the other credential (a profile never falls back by itself; a route row may name a fallback).
**Revisit when:** Anthropic changes how subscription and API usage are billed.

## Observability

### Telemetry philosophy: instrument every decision point for full run traceability
<!-- 2026-07-04; 2026-08-29; 2026-08-31 -->
**Rule:** Every step an agent took must be traceable in Grafana. Anything slow or branching gets a span, and operationally relevant events get counters. Every pipeline progress line is also a structured log entry with the run ID. Trace context flows both ways on the orchestration channel, but not into provider API calls.
**Why:** The goal is debugging ("the system did A, I wanted B: find out why in Grafana"), not just alerting. Progress lines that exist only in the UI are invisible to ops tooling.
**Not:** job-level counters only; instrumenting only the critical path; a span event per output line; automatic trace propagation on every HTTP client.
**Revisit when:** telemetry storage costs more than its value. Lower trace sampling before you remove spans, and sample high-volume output lines if log cost grows.

### CI wait time: one histogram with a stage tag
<!-- 2026-08-28; one metric instead of two since 2026-10-02 -->
**Rule:** The time a run waits for CI is one histogram, `pipeline.run.ci.wait`, with a `stage` tag: `pre_pr` for CI on the pushed branch, `post_pr` for CI after the PR is marked ready. A new CI poll phase gets its own `stage` value. Every panel on this metric splits by `stage` or filters on one value.
**Why:** Both phases in one number double the samples of runs that go through both and distort p50 and p99. The tag keeps them apart without a second metric.
**Not:** a histogram per phase; one total per run (loses per-phase detail).
**Revisit when:** never for the separation of the phases.

### Grafana Faro RUM: CDN-only is acceptable for now — air-gapped deployments need revision
<!-- 2026-08-29 -->
**Rule:** The Faro browser SDK loads from unpkg.com with pinned integrity hashes. Without internet access it silently stays off, and the app is unaffected. An empty collector URL turns it off completely.
**Why:** The deployment target (Grafana Cloud with internet access) needs nothing more. **Accepting:** air-gapped use needs a code change to self-host the bundles, also in the [Content Security Policy](#content-security-policy-no-inline-script-without-a-nonce-inline-styles-allowed), which allows exactly these two URLs.
**Not:** configurable bundle URLs (no demand yet); bundling with npm at build time (no JS build step).
**Revisit when:** Faro is needed without internet access; the minimal change is SDK and tracing URL overrides.

### Runs record their MCP and web tool calls by name and count
<!-- 2026-10-20 -->
**Rule:** Every agent call records its MCP and web tool calls per phase as `server/tool`, with the number of calls and of failed calls by cause (connection, auth, other, unknown), and the MCP servers it could not use. The run keeps the names of its configured MCP servers. Only names and counts are stored as run fields; arguments, results and error texts are not. The agent's output line for a call (`▶ tool: …`) shows its string, number and boolean arguments as `key=value`, secret shapes redacted and cut to 200 characters, for MCP tools and for OpenCode tools without a title; Kiro prints no arguments. Failed calls and unavailable servers are logged as warnings, with the error text masked and cut to 200 characters.
**Why:** Operators need to see whether an agent used SonarQube, Grafana or web search, and the agent's own account can't prove it. Names and counts answer that and carry no secrets.
**Accepting:** three provider-specific parsers; the cause of a failure is guessed from its error text; Kiro reports no failure reason, can't tie a failure to its call when calls run in parallel, and reports no server status.
**Not:** storing arguments or error texts as structured run fields; a per-tool metric (active series); a list of built-in tools to hide (MCP calls are recognised by their name format instead).
**Revisit when:** infrastructure failures hide in the "other" cause. (Revisited 2026-12-11: operators could not tell which issue an analysis had read, so output lines now carry MCP arguments.)

### Notifications: operator destinations in Helm, project destinations in the UI, best-effort delivery
<!-- 2026-12-16 (spec 059) -->
<!-- size-ok: one decision with many rejected options -->
**Rule:** The API posts a short message to Microsoft Teams or Discord when something needs a person: a run failed, needs refinement or has a pull request ready, an epic's plan waits for approval, a triage needs an answer, or a credential was paused or is available again. The operator sets global destinations in the Helm values, with the URL in a Kubernetes Secret; they can select every event, credential events included. A project admin sets project destinations on the project page; they get only their project's events. Delivery is best effort: a few retries in memory, nothing stored for later. Messages are plain-text templates with fixed placeholders and link buttons, which a global admin can override for the instance and a project admin for the project's own destinations. A webhook URL is a secret: masked in the UI, never logged, traced or sent to agent pods. Messages carry no prompts, logs or secrets.
**Why:** On 2026-11-02, 35 runs failed before anyone noticed, because the only feedback was in the browser. The operator owns where cluster traffic goes; a team owns where its project's news goes. A missed message is acceptable because the Attention page stays the source of truth.
**Accepting:** a message queued on a replica that stops is lost; Teams answers before it posts, so a failure inside the workflow shows only there; a `run.failed` is not withdrawn when the work recovers; a credential reset is announced only when the API first reads it; project webhook URLs are part of the config export.
**Not:** a durable outbox or delivery receipts; templates with conditions; a generic webhook, Slack or email; subscriptions per user; URLs outside the vendor's hosts; an alert rule on failed deliveries; messages for cancelled runs, won't-do verdicts or merged pull requests.
**Revisit when:** a missed notification costs more than the Attention page's delay (then an outbox), or a team needs another target.

## Scope and users

### Image extraction: security hardening kept but feature is experimental, may be reworked
<!-- 2026-07-25 -->
**Rule:** Downloading issue images for agents keeps its security hardening (SSRF protection, magic-byte, dimension and byte-budget checks). The feature is experimental and may be reworked, and its limits are reasonable defaults, not invariants from a threat model.
**Why:** An agent recommended the hardening; it costs nothing in normal use and blocks real attacks through issue markdown, so removing it would be a regression.
**Not:** no image support; unsecured downloads.
**Revisit when:** the feature is tested and promoted (then formalize the limits), or the hardening causes problems.

## UX

### Visual design: dark-first, light theme exists for accessibility
<!-- 2026-07-04; confirmed after the redesign 2026-10-02 -->
**Rule:** Dark is the default theme and the design priority. The light theme must work but isn't hand-tuned, so verify new UI in dark.
**Why:** Developer tools are mostly dark-first, and equal polish doubles the design work. **Accepting:** the light theme gets less care.
**Not:** equal polish for both themes; no light theme (hurts accessibility).
**Revisit when:** users report specific light-theme problems.

### Interaction model: mouse-first with keyboard as bonus layer
<!-- 2026-07-04; confirmed after the redesign 2026-10-02 -->
**Rule:** The UI is mouse-first. Keyboard shortcuts are an optional power-user layer. Basic keyboard operation (tab order, visible focus) should work, but don't invest in keyboard-first navigation unasked.
**Why:** The owner works mouse-first, and the shortcuts were an agent's addition, not a design principle.
**Not:** keyboard-first design; removing the shortcuts.
**Revisit when:** users rely on keyboard navigation, or an accessibility audit requires more.

### Feedback messages: errors stay, successes fade, toggles offer undo
<!-- 2026-07-04; confirmed after the redesign 2026-10-02 -->
**Rule:** Error messages never dismiss themselves and have a manual dismiss button. Success messages disappear after about 3 seconds. Every toggle shows an undo snackbar, whether or not the loop is running.
**Why:** Errors are failures the user must acknowledge, while successes only confirm. Consistent undo is a cheap safety net; showing it only while the loop ran was accidental.
**Not:** auto-dismissed errors; a toast queue; undo only while the loop runs; no undo.
**Revisit when:** errors stack up confusingly (then show the latest and make older ones expandable), or the snackbar annoys when idle.

### Pipelines page is configure + dispatch only
<!-- 2026-07-04; confirmed after the redesign 2026-10-02 -->
**Rule:** The Pipelines page (`/pipelines`, formerly Agent Coding) only configures templates and dispatches work. It shows no run progress, output or summaries; those belong on the run pages.
**Why:** Agents run pipelines remotely, so a local progress view on this page never worked, and it blurs the page's job.
**Not:** a quick-glance progress view on this page.
**Revisit when:** never; the page's responsibility is clear.

## Flexible areas

The owner has no preference in these areas. Follow best practice and the surrounding code.

- Value types, class decomposition and DI wiring: follow DDD and .NET conventions.
- Error style at new dispatch entry points (throw or return a result): match the method's existing contract.
- Wrapper types for user-controlled strings such as selectors: follow the `IssueIdentifier` pattern for new ones.
- How the agent reconnect race, completed-job status posts and the active-Job count are handled: only the outcome matters (in-flight runs survive an API restart, each completed Job's status is posted once, and finished Jobs don't count as active).
- Agent registry cache staleness: acceptable while dispatch reads fresh data.
- Work-item payload schema detection: add a version field at the next breaking payload change.
- A startup warning when chat heartbeats run without Redis: optional, for consistency.
- Where `PvcPoolExhaustions` is emitted: keep it consistent with its documented meaning.

## Retired

Decisions that no longer hold. Don't bring one back without asking the owner.

- Target user: single operator/power-user — no RBAC for now (2026-07-04, retired 2026-10-05): superseded by [Web UI sign-in](#web-ui-sign-in-one-oidc-provider-roles-in-helm-values-no-user-database) and [Project admins](#project-admins-run-their-projects-repositories-and-connections-the-global-admin-owns-what-projects-share).
- Refactoring auto-dispatch with dependency chains: acceptable for simple tasks only (2026-07-25, retired 2026-10-10): superseded by [Refactoring scan issues are independent](#refactoring-scan-issues-are-independent-ordered-work-goes-through-epics).
- admin is global-only; project bindings scope actions and visibility (2026-10-04, retired 2026-10-10): superseded by [Project admins](#project-admins-run-their-projects-repositories-and-connections-the-global-admin-owns-what-projects-share).
- Connections, stack labels, the brain and the epic tracker are the operator's alone; a project admin edits only behaviour (2026-10-10, retired 2026-12-25): superseded by [Project admins](#project-admins-run-their-projects-repositories-and-connections-the-global-admin-owns-what-projects-share).
- Agent label routing: layered resolution from provider to global default (2026-07-04, retired 2026-10-21) and Agent profile names its job template; the closest fit picks the profile (2026-10-10, retired 2026-10-21): superseded by [Agents are routed per task type](#agents-are-routed-per-task-type-stack-labels-pick-quality-gates-and-reviewers).
- The route is pinned when work is created and a route that does not resolve refuses the work (spec 053 D7, 2026-10-21, retired 2026-11-07): superseded by dispatch-time routing in [Agents are routed per task type](#agents-are-routed-per-task-type-stack-labels-pick-quality-gates-and-reviewers).
- An agent profile can be disabled (2026-10-21, retired 2026-11-07), and Claude Code's auth mode `auto` (retired 2026-11-07): superseded by [A paused credential holds work](#a-paused-credential-holds-work-unless-its-route-row-names-a-fallback) and [Prefer the Claude subscription](#prefer-the-claude-subscription-over-the-api-key).
- Enum roundtrip test is a mandatory invariant for new pipeline enums (2026-07-04, retired 2026-12-22): the test now finds every enum by itself, so a new one needs no extra case.
- Brain: runs append, consolidation curates (2026-07-04, retired 2026-10-25): superseded by [Brain: runs propose with evidence](#brain-runs-propose-with-evidence-a-review-admits-by-recurrence-every-run-gets-the-skills).
