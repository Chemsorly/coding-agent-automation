# Agent Routing

Three settings decide how a piece of work runs:

- an **agent profile** says how an agent runs: the job template it runs on (and so the image and the tool), the tool's
  settings and the MCP servers;
- the **routing** says which profile, model and effort run each task type: implementation, PR review, decomposition,
  triage and consolidation;
- a repository's **stack labels** pick its quality gates and reviewers. They pick no agent.

See also: [Configuration](configuration.md) for pipeline-level settings, and [Pipeline Orchestration](pipeline-orchestration.md) for how quality gates fit into the pipeline flow.

## Agent Profiles

Settings → Agents → Profiles. A profile has a name, a job template, the settings of that template's tool and MCP
servers. It has no model and no effort: the route names those, and no enabled flag: to stop work on a tool, pause its
credential (see [Credentials and Pauses](#credentials-and-pauses)). The page shows the credential each profile uses.

| Field | What it does |
|-------|--------------|
| Job template | A Helm `jobTemplates[]` entry, by its labels key (for example `dotnet,kiro`). The template names the image, `maxConcurrent` (its capacity ceiling), the resources and the tool (`providerType`). |
| Tool settings | The settings of that tool: Agent Name (Kiro), Base URL (OpenCode), Auth Mode (Claude Code: `subscription`, the default, or `apiKey`). |
| MCP servers | Added to the agent's MCP configuration, together with the project's. |

The tool is the job template's `providerType`; a profile has no tool of its own, so the two cannot disagree. Saving a
profile is refused when its job template is not in the Helm values or has no `providerType`, or when another profile has
the same name. The page flags profiles whose job template is missing, for example after a Helm change: work routed to
such a profile is not started until the template is back.

Several profiles can share one job template, and with it the image and the capacity pool, for example two Kiro profiles
with different MCP servers. The template's capacity is its Helm `maxConcurrent`, which Settings → Agents → Capacity can
lower; the runs of every profile on the template and the chats on it count toward it (see
[Configuration — Agent Capacity](configuration.md#agent-capacity)). A profile that a route names cannot be deleted; the
refusal lists the routes ("Global · Decomposition", "Repository X · Implementation"). A profile used only as a fallback
counts too ("Global · Triage (fallback)").

## Routing

Settings → Agents → Routing. The table has a **Default** row and one row per task type: Implementation, PR review,
Decomposition, Triage and Consolidation. The Default row is required; every other row either uses the default or names
its own route. [PR rework](pr-review.md#pr-rework) writes code, so it has no row and uses the Implementation route. A
route is a profile, a model and an effort:

| Field | Values |
|-------|--------|
| Profile | A profile whose job template exists. |
| Model | Required. A picker: `auto` lets the tool choose (for example Kiro's model router), then the models of the [model list](#model-lists) of the row's credential, then **Custom…** for any other name of letters, digits, `.`, `_`, `-`, `/` and `:`. A model not on that list is marked, and saving asks for confirmation. Switching a row to a profile with another list carries the model over to that list's spelling when it has exactly one match; otherwise the model resets to `auto` when the list exists, and stays when there is none. |
| Effort | `auto` (the tool's default) or an effort the tool takes: `low` to `max` for Claude Code, `low`, `medium`, `high`, `max` for Kiro. For OpenCode the effort is a [variant](#opencode-variants) of the row's model, and the picker offers the variants the model list names for it. |

Saving checks every row and refuses the table with one line per invalid row. A change applies to queued work at its
next dispatch, and work waiting for a route starts once one resolves. Running work keeps its route.

## Light Tier

The **Light models** switch at the top of the Routing page shows these fields. Switched off, they are hidden and
dispatch ignores them; their values stay. On upgrade it starts on when any global or repository row has a light model or
light effort.

Each row can also name an optional light model and light effort. Warnings fixes, the pre-PR cleanup, PR descriptions and
review summaries use them, because these stages need little judgement. Which levels fit depends on the model and the
subscription, so nothing is set by default. An empty field uses the row's model or effort. For OpenCode the light effort
picker offers the variants of the light model (of the row's model when the light model is empty); an empty light effort
sends the row's variant, `auto` sends none. A repository row replaces the global row as a whole, light and fallback
fields included.
A resumed session never switches: these stages all start a fresh session.

## Fallback Routes

A row can name one fallback that runs its work while a credential of the row's route is paused. At dispatch, new and
waiting work goes back to the row's route as soon as its credential is available.

The **Fallback routes** switch at the top of the Routing page shows the **Fallback** row under each route and makes
dispatch use it. Switched off, the fallbacks are hidden and dispatch ignores them; their values stay. It starts off, also
on upgrade. The Fallback row has the profile (**None** first), the model, the effort and, with Light models on, the light
model and light effort.

A row that uses Default uses Default's fallback. For a fallback for triage and PR review but none for implementation,
leave Default on **None** and give Triage and PR review their own route rows that name a fallback.

| Rule | What happens |
|---|---|
| When | Any pause of a credential of the row's route (quota used up, login rejected, usage threshold, paused by an operator) sends new work for the row to the fallback, when fallback routes are on and the fallback's credentials are available. A route's credentials are those of its model and, when its light model is set and Light models is on, of its light model. |
| One level | When the fallback is paused too, the work waits. The item a dispatch tries names both pauses, for example `Claude subscription paused — quota used up, since 2026-12-18 15:00 UTC (until 2026-12-18 16:00 UTC); fallback Claude API key paused — paused by an operator, since 2026-12-18 15:05 UTC`. Other items already waiting for the same two credentials can name only the later pause. |
| Back to the route | Decided at dispatch only: new and waiting work takes the row's route as soon as its credential is available; a run already on the fallback finishes there. |
| Saving | A fallback is checked like a route, so a missing profile or an empty model is refused. The save is also refused when the fallback names its own fallback (`<Row> (fallback): a fallback cannot have its own fallback.`) or when its credentials are all the route's (`<Row> (fallback): uses the same credential as the route (<name>), so it would be paused at the same time.`). A fallback on the same job template is allowed (Claude subscription → Claude API key). The check runs whether or not the switch is on. |
| A fallback that cannot be used | When its profile was deleted or its job template has no tool, the fallback is ignored and the item waits for the main credential. When the fallback's job template is not in the Helm values, the item waits and names that template. When the route's own job template is not in the Helm values, the item waits even if the fallback could run. |

**A run that is refused part-way.** When a call ends with a used-up quota or a rejected login, the credential of that
call is paused (a light-tier call on another OpenCode backend pauses that backend). If the fallback runs on the same job
template, the pod repeats the refused call on the fallback and keeps using the fallback's fields for the rest of the run:
Claude Code resumes the session with the other credential and model; OpenCode moves the session to the fallback's model
on the same server, so both profiles need the same Base URL. Kiro never switches (one credential). The run keeps its
workspace and the MCP servers it started with (the main profile's merged with the project's), and there is at most one
switch per run: a refusal on the fallback ends the run as without a fallback. The switch does not check whether the
fallback's credential is paused; a paused one is still tried, and its refusal ends the run. In every other case (another
job template, another Base URL) the run ends without a draft PR and the same work is queued again; the next dispatch
routes it to the fallback. A Claude Code profile whose credential is missing from the agent Secret fails before its first
call and never switches.

**Pauses by hand or by threshold** do not move a run that is going; only a refused call switches it.

**What shows it.** The Agent item on the Run page has a line for a run routed to its fallback at dispatch
(`Fallback: Claude subscription paused (quota used up)`) or switched inside the run
(`Switched to Claude API key at codegen, 14:02 UTC: Claude subscription refused the call (quota used up)`). After a Claude
Code switch, the resumed call's usage report still lists the earlier model; each call's cost and tokens count once. For a
run that switched part-way, the `provider` and `model` of `pipeline.run.outcomes` show the fallback. A fallback to the
Claude API key is billed per token. Chats never fall back. See
[Observability — Fallback routes](observability.md#fallback-routes).

## Comparing Routes

The Insights **Routes** card compares the routes in the selected window, one run type at a time: runs, success rate,
retry rate, median cycle time, cost per run and the light tier's share of agent time, per profile · model · effort.
The figures are descriptive, not causal — rows with fewer than ten runs are muted because the sample is too small to
compare. Cost counts only runs since 14 Dec 2026, when the reported cost became reliable, and Kiro reports none.

## OpenCode Variants

OpenCode has no effort flag. Its equivalent is a model **variant**: a named set of options OpenCode builds for each
model from its provider and the config, which the prompt chooses by name. DeepSeek's are `reasoningEffort` overlays:

| Model (OpenCode Go) | Variants |
|---------------------|----------|
| `opencode-go/deepseek-v4.1-flash` | `low`, `high`, `max` |
| `opencode-go/deepseek-v4-pro` | `high`, `max` |
| `opencode-go/kimi-k3` | `max` |

A route's effort on an OpenCode profile is set as the `variant` of the session's model (`{"providerID", "id",
"variant"}` on `POST /api/session`, or a model switch before a resumed session's prompt: OpenCode 2 takes the model per
session, not per prompt); `auto` sets none, so OpenCode uses the model's default options. A route with the model on
`auto` but an effort applies the variant to the server's default model. The [model list](#model-lists) names each model's variants, and the
Routing page and Agent Chat offer only those for the chosen model; changing the model resets a variant the new model
does not have to `auto` (the light effort to "same as above"). A Custom… model offers `auto` only, and a saved variant
the list does not name stays selectable. Saving accepts any variant name of up to 40 letters, digits, `.`, `_` and `-`,
because a route can outlive the list it was chosen from; a chat accepts only a variant the list names for the model.
A config can define its own variants under `provider.<id>.models.<model>.variants` (OpenCode 2's native shape: an array
of `{"id": …, "settings": …}` entries) and switch one off with `"disabled": true`. An option fixed in the model's `options` (such as `reasoningEffort`) applies to every call; to
choose the effort per route, remove it from the config and route a variant.

## Model Lists

Each credential has one stored model list (Kiro, Claude subscription, Claude API key, OpenCode; every OpenCode backend
shares the OpenCode list, since a model's backend is its prefix), shown under Settings → Agents → Routing →
**Model lists** with its size, when it was last updated and the error of the last failed update. **Update models** fetches
the list in a short-lived Kubernetes Job (`caa-models-*`) that runs the tool's agent image with the tool's credentials
from the agent Secret or the credential pool. Each Claude list uses only its own credential: without it the update fails,
and the subscription's list never uses the API key instead.

| Credential | Source | What the list holds |
|------|--------|---------------------|
| Kiro | `kiro-cli chat --list-models --format json` | The models the Kiro service offers the credential. The Job needs a free credential PVC from `credentialPools.kiro` (`WorkDistribution:CredentialPools:Kiro`): it takes one no run, chat or other fetch holds, and fails at once when none is free. |
| Claude subscription | The answer to the CLI's stream-json `initialize` request with the subscription token (no prompt, no model call) | The aliases (`sonnet`, `opus`, `haiku`, `fable`), each labelled with the full ID it resolves to, then those full IDs, after `availableModels` and organization restrictions. |
| Claude API key | Anthropic's `GET /v1/models` with the API key, active models only | Each model's ID, labelled with its display name, with the efforts it supports. |
| OpenCode | The config JSON in `secrets.opencodeConfigContent`, and the model list of the pod's OpenCode server (`GET /api/model`) | `provider/model` for each model the config defines under `provider.<id>.models` (or `providers.<id>.models`, OpenCode 2's native shape), labelled with its `name`, with the IDs of its [variants](#opencode-variants). Nothing else from OpenCode's built-in catalogue, and no other field of the config or the server's list leaves the pod. The server fills its list in stages, so the pod asks again until every provider the config names is in it (up to 30 times, a second apart). When the server cannot be reached, or a provider never appears, those models are listed without variants. |

The Claude API key's list stays empty until its first update, and the card's hint is "Fetched per credential on demand
and stored in the database."

An OpenCode config such as

```json
{ "provider": { "inferx": { "npm": "@ai-sdk/openai-compatible", "options": { "baseURL": "…", "apiKey": "…" },
    "models": { "deepseek-v4.1-flash": { "name": "DeepSeek V4.1 Flash" }, "deepseek-v4.1": {} } } } }
```

gives OpenCode rows `inferx/deepseek-v4.1-flash` and `inferx/deepseek-v4.1`.

A failed update keeps the previous list. The lists start empty and are not part of the config export or import. The
API waits at most 200 s for the fetch pod (the timeout setting under the card, capped). Fetch Jobs are not counted as
running agents and skip the agent limits.

On the routing tables, a model or light model that is not on its credential's list is marked "Not on \<list>'s model list"
(for example "Not on Claude API key's model list (updated 2026-12-20)", with the date of the list), and Save lists those
rows and asks "Save anyway?". A list that was never updated marks nothing; its rows offer the models the table already
names. When a row switches to a profile with another list, its model takes that list's spelling if the new list has
exactly one entry that matches it ignoring case, separators and a `provider/` prefix (`claude-sonnet-4-6`,
`claude-sonnet-4.6` and `anthropic/claude-sonnet-4-6` match); otherwise it resets to `auto` (the light model to
"same as above"); without a list it stays. The API refuses no model for not being listed; a run on an unknown model fails
when the CLI rejects it, and the save is logged with the unlisted models.

An alias and its full ID are two models for the dashboards: the "by run type and model" panels group by the routed
model, so a row on `sonnet` and one on `claude-sonnet-5-5` show as two lines.

## Repository Rows

A repository (its pipeline job template) can set its own route per task type in the Binding card of its page. There is
no repository default row: a task type without a row inherits the global table, and the card says what it inherits
(profile, model, effort, job template and where it comes from). "Use for all task types" puts one route on all five
rows. A repository row can name its own fallback. It replaces the global row as a whole (fallback included), and "Use for
all task types" copies the fallback. The two switches (Light models, Fallback routes) are set on the Routing page only and
apply to repository rows too. The rows are offered for all five task types, whatever the repository's switches say: a
manual dispatch or an operator triage does not depend on them.

Only the global admin edits the rows. Everyone else who can read the repository sees the resolved route per task type:
profile name, tool, model, effort and source, without the profile's settings or MCP servers, and, for a route with a
fallback, a line such as `Fallback: Claude key · claude-haiku-5-5 · low`. The Pipelines page shows
each repository's routes in one line, for example "Kiro · sonnet; Decomposition, Triage: Claude · opus".

## Resolution Order

Creating work never routes and never refuses it for routing: the work item is queued. Each time the Scheduler tries
to start a queued item, the API resolves its route and pins profile, model and effort on it:

1. the repository's row for the task type;
2. else the global row for the task type;
3. else the global default.

The first row found is used. If the route cannot run now, the item **waits** in the queue with the reason, and the next
dispatch tries again; the resolution does not fall through to the next level, and nothing picks a profile the row does
not name. A row's own [fallback](#fallback-routes) is the one exception it names itself: while a credential of the route
is paused, the fallback runs the work when its credentials are available.

| Waits because | Text on the Work page |
|---|---|
| No row resolves (for example a fresh install) | "No agent route for Implementation — set it in Settings → Agents → Routing" |
| The stored request cannot be read | "The work item's request cannot be read" |
| The route names a profile that was deleted | "… names agent profile '…', which does not exist" |
| The profile's job template has no tool, or is not in the Helm values | the template and the profile |
| A credential of the route is paused, and the row has no fallback or its fallback is paused too | "Kiro paused — quota used up, since … (until …)"; "; fallback … paused — …" is added when the fallback is paused too |
| An agent limit is reached | "All agents busy" |
| No Kiro credential PVC is free | "No Kiro credential is free" |
| The tracker cannot be read, so the label that queued the work is not confirmed (see [Pipeline Orchestration — Dispatch Priority](pipeline-orchestration.md#dispatch-priority)) | "The tracker cannot be read, so the queue label is not confirmed — tried again about once a minute" |

The Work page shows the reason in its Waiting column and counts the items that wait for an operator, per reason. The issue, PR and epic
drawers, the run page's re-dispatch, the operator triage and the consolidation trigger queue the work and say why it
waits when its route cannot run now. A wait for an agent limit, a Kiro credential PVC or the tracker shows only on the
Work page.
A wait that only an operator ends (a paused credential, a missing route, profile or template, a template without a
tool) moves the item behind the other queued work, so it never keeps other work from starting. A wait for the tracker
does the same until the tracker is asked again, about a minute later. Pausing a credential moves its queued work behind
at once, except work whose row has an available fallback: the next dispatch routes that to the fallback. Resuming the
credential makes its work eligible again at once; saving the routing does so for the other waits, while work for a
credential that is still paused stays behind until it is reached.

When an agent claims the work, the API checks the pinned route again: a profile deleted since, or a job template that
changed, refuses the claim with the reason, and the work item fails instead of running on something else.

Epic decomposition and epic review run all three phases on the Decomposition route. A refactoring scan, and the review of a brain that a
project owns, run on the Consolidation route of the repository that triggered them. The review of a global brain runs on
the global Consolidation row (else the default route), whichever repository it was started from.
A refactoring scan runs its Phase 2a scoring and Phase 2b aggregation calls at effort `high` whatever the route's
effort says: at Kiro's `max` the aggregation ran into the tool's thinking-time limit and wrote no proposals. OpenCode
ignores this override, because its efforts are model variants. The scan's other calls use the route's effort.
Agent Chat offers every profile whose job template
exists, with the models of the routes that name them (fallbacks included while Fallback routes is on) and of the
profile's credential's model list, and the tool's efforts (for OpenCode the chosen model's variants); see
[Chat Pod Lifecycle](configuration.md#chat-pod-lifecycle).

## Credentials and Pauses

Every route is billed to an agent credential, derived from its profile's job template's tool, for Claude Code the
profile's Auth Mode, and for OpenCode the backend of the route's model:

| Credential | Profiles |
|---|---|
| Kiro | Kiro profiles (the credential PVC pool) |
| Claude subscription | Claude Code profiles with Auth Mode `subscription` (the default) |
| Claude API key | Claude Code profiles with Auth Mode `apiKey` |
| OpenCode · \<backend> (`opencode:<backend>`) | OpenCode routes, one credential per backend: the part of the model before the first `/` (`commandcode/deepseek/deepseek-v4.1-flash` → `opencode:commandcode`). A route on `auto` or without a backend uses OpenCode (`opencode`). |

A credential is **paused** when an agent reports that its quota is used up or its login was rejected (the pause lasts
until the reset time the provider names, or until resumed), or when an operator pauses it. OpenCode names a reset time only in some quota messages (for example "Your limit resets at 2026-12-17T10:06:25Z"); without one the pause lasts until a person resumes it. Kiro names no reset time, so its quota pause ends at 00:00 UTC on the 1st of the next month, when Kiro's monthly credits renew. The run that hit the limit
ends, its issue goes back to its queue label (`agent:next` for implementation, on the pull request for a review; `agent:rework`
on the pull request for a PR rework; `agent:epic` or `agent:epic-approved` for the first two decomposition phases, `agent:state:epic` for the epic review, `agent:triage`
for a triage; a consolidation has no label), and
the same work is queued again as a new work item that waits for the credential or runs on the row's
[fallback](#fallback-routes); no draft PR is opened. A run whose fallback is on the same job template (Claude Code, or
OpenCode with the same Base URL) continues in its pod instead. The paused credential is the one of the call that failed.
While the credential is paused, work routed to it waits, chats on it are refused (an OpenCode chat by the backend of its
model) and never fall back, and work on other credentials runs as before. To move the work automatically, give the row a
[fallback](#fallback-routes); otherwise change the routing.

Work and Fleet show a banner per paused credential: what is paused, why, since and until when, and how much work
waits. Global operators resume a credential or pause it until a time (with a note) from the banner or from the
Credentials card on Fleet. Global admins can do the same in Settings → Agents → Credentials,
which also lists the profiles per credential. Every credential a route uses is listed there, fallbacks and OpenCode
backends included (fallbacks while Fallback routes is on, light models while Light models is on), and each can be paused
and resumed by hand. A pause whose end time passed ends by itself at the next dispatch. An
automatic pause never replaces an operator's pause.
The top bar shows a pill for the credentials the routing table uses, naming the one paused or nearest its threshold,
with a list on click.

Global notification destinations get `credential.paused` when a credential changes from available to paused and `credential.resumed` when it is available again (see [Notifications](notifications.md)). A pause that only extends a paused credential sends nothing.

### Usage thresholds (Claude subscription)

After every agent call, Claude Code reports how much of the subscription's 5-hour and 7-day windows is used. The API
keeps the last reading per window and pauses the Claude subscription as soon as a reading reaches its threshold, until
that window resets. The newest reading counts, also when it is lower, so a subscription reset taken before the window
ends shows up with the next agent call. Unlike a used-up quota, the run that reached it carries on and finishes; only
new work waits, or runs on its row's [fallback](#fallback-routes). That leaves room for the runs still going and for
using the subscription by hand.

| Window | Default | Why |
|---|---|---|
| 5-hour | 75 % | a run uses about 5–15 % of the window; 25 points leave room for 3–4 runs still going |
| 7-day | 90 % | a run uses 1–2 %; a pause lasts until the weekly reset. Also applies to the per-model weekly windows (`seven_day_opus`) |

Admins set the thresholds in Settings → Agents → Credentials (0 switches one off); the card's **Usage** column shows the
window closest to its threshold; hover or click shows every window and the time of the last reading. Saving applies the new thresholds to the last readings at once: a `usage_threshold` pause they no longer
justify ends, and a window now over its threshold pauses. Claude Code reports a reading with each model request, so a
long agent call that crosses a threshold is seen while it runs. Resuming the credential while a window is over its threshold lets that window through until it resets, so the
resume sticks; the threshold applies again from the next window, or as soon as a reading shows that the window was
reset early (usage fell by at least 10 points). An early reset does not end a pause already in place; resume the
credential by hand. Pipeline runs, consolidation runs and chats all
report; a reading arrives only while Claude work runs, so use of the subscription by hand in between shows up with the
next agent call. The thresholds are part of the config export; a bundle without them leaves the defaults.

## Agent Images

Each agent tool has one image, built from `dockerfiles/agent.Dockerfile` with `--target`. Every image carries every supported tech stack: .NET 11 and .NET 10 SDKs (the worker runs on 11; repositories on `net10.0` test against the 10 runtime), JDK 21 + Maven, Python 3.14 (pip, venv, uv), Node.js and npm. The base is Ubuntu 26.04, that of the .NET 11 SDK image; Python 3.14 is uv-managed for a consistent toolchain.

| Image tag | Target | Agent tool | Stacks |
|-----------|--------|------------|--------|
| `coding-agent-kiro-latest` | `kiro` | Kiro CLI | .NET 11 + 10, Java 21, Python 3.14 |
| `coding-agent-opencode-latest` | `opencode` | OpenCode | .NET 11 + 10, Java 21, Python 3.14 |
| `coding-agent-claude-latest` | `claude` | Claude Code CLI | .NET 11 + 10, Java 21, Python 3.14 |

The image does not route work: the route names a profile, the profile names its job template, and the template names
the image. One job template per tool is enough; add another template of the same tool only for different capacity or
resources. Each template keeps its own `maxConcurrent` and resources, shared by all profiles on it and by chats on it;
Settings → Agents → Capacity can set a lower limit per template.

The image's default `AGENT_LABELS` lists the agent tool and every stack. Kubernetes Jobs set `AGENT_LABELS` from their job template, so the default applies only to an agent started outside Kubernetes.

The per-stack tags of earlier releases (`coding-agent-kiro-dotnet10-latest`, `coding-agent-claude-java21-latest`, …) are no longer published. Point job templates that still use them at `coding-agent-<tool>-latest`.

The Claude image runs the Claude Code CLI. Its job templates use `providerType: claude`, and the profiles on them set
the Auth Mode: `subscription` (the default; the subscription token) or `apiKey` (the API key, billed per token). It
needs no credential PVC: the token and the key come from the agent Secret — see [Deployment](deployment.md). A profile
whose credential is missing from the Secret pauses that credential on its first run.

## Stack Labels: Quality Gates and Reviewers

A repository's stack labels are set in the Binding card ("Stack labels", for example `dotnet, dotnet10`). They pick the
quality gate and reviewer configs: a config applies when its match labels intersect the stack labels, and a config with
no match labels always applies. A repository without stack labels gets only the configs without match labels. The label
preview on the Pipelines page lists what a repository's labels pick.

### Quality Gate Configurations

QGCs define per-stack quality gates. Configured in Settings → Quality → Quality gates.

| QGC | Match Labels | Compilation | Tests |
|-----|-------------|-------------|-------|
| .NET Quality Gate | `dotnet` | `dotnet build --no-restore` | `dotnet test --no-restore --no-build --filter Category!=E2E` |
| Python Quality Gate | `python` | `python -m pytest --collect-only` | `python -m pytest --cov=. --cov-report=xml:coverage.xml` |
| Java Quality Gate | `java` | `mvn compile -q` | `mvn test -q` |

Resolution: all QGCs whose labels intersect with the repository's stack labels are applied sequentially. A polyglot repo with labels `["dotnet", "python"]` gets both the .NET and Python quality gates.

> **Coverage enforcement:** The built-in coverage threshold gate was retired. To enforce coverage minimums, add the appropriate flag to the `TestArguments` field on the QGC. For example, `--coverage-fail-below 80` for pytest-cov (Python) or a test runner argument like `--minimum-coverage 80` for .NET tools that support it. The test command will fail with a non-zero exit code if coverage is below the threshold, which the Tests gate will catch.

### Reviewer Configurations

Reviewer Configurations define per-stack code review agents. Configured in Settings → Quality → Reviewers.

| Reviewer Config | Match Labels | Agents |
|----------------|-------------|--------|
| Default Reviewers | *(empty — global fallback)* | Correctness, SecurityReviewer, TestQualityReviewer |
| .NET Reviewers | `dotnet` | DotNetSpecialist |

The default reviewers do not depend on the stack, so they apply to every repository. A stack's specialist matches the stack label, like the stack's quality gate config: add one per stack you use (for example a Python reviewer with `python`).

Resolution: all Reviewer Configurations whose labels intersect with the repository's stack labels are applied sequentially (ANY match). Each configuration contains one or more review agents that run in order. A configuration with empty MatchLabels acts as a global fallback (applies to all jobs). When no reviewer config matches (or all are disabled), or the matching configs define no review agents, the review phase is **skipped**. A warning is logged (`Pipeline {RunId} no reviewer configurations matched — review phase skipped`). An implementation run then opens its PR without a review; a PR review run posts a comment on the pull request that says why no review ran. To ensure review always runs, keep the default reviewer configuration (`MatchLabels = []`) enabled in Settings → Quality → Reviewers.

The other code review settings (iterations, fix prompt, inline comments, acceptance criteria) are on Settings → Pipeline defaults → Code review; see [Configuration — Code Review](configuration.md#code-review).

Stack labels are set per repository, so a project cannot choose which of these reviewers or quality gates apply. What a project can do is add its own reviewer, which checks a change against the whole project: see [PR Review — Project Review](pr-review.md#project-review).

## Agent Lifecycle Labels

The pipeline applies `agent:*` labels to GitHub issues and PRs to communicate pipeline state. These labels are managed by the pipeline — setting them manually can interfere with dispatch logic.

The pipeline's `agent:*` labels, which of them are terminal and how to re-queue each are listed in [Issue Workflows — Labels](github-issue-workflows.md#labels).

**`agent:epic-approved`** is a gated label: agents may not set it via `RequestLabelChange`. Only humans can approve decomposition.


## Setting Up a New Stack

1. **Add a job template** if the tool has none yet — In `values.yaml`, add an entry to `jobTemplates[]` with its `labels`, `image` and `providerType`
2. **Create an Agent Profile** — In Settings → Agents → Profiles, choose the job template and fill in the tool's settings and MCP servers
3. **Route work to it** — In Settings → Agents → Routing, name the profile in the Default row or in the rows of the task types it should run, with a model and an effort; or set a repository's own rows in its Binding card
4. **Create a QGC** — In Settings → Quality → Quality gates, define the build/test commands for the stack and match them to its stack label
5. **Create a Reviewer Config** (optional) — In Settings → Quality → Reviewers, define stack-specific review agents
6. **Configure the repository** — On the Pipelines page, add the pipeline job template (issue provider, repo provider, optional brain/CI providers), then set its stack labels in the Binding card of its page
