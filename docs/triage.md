# Triage

Triage turns a problem report into a root cause analysis (RCA) and proposed fix issues. You describe what
happened and what you expected; an agent investigates with everything the project gives it (the code of every
repository, the project's MCP servers such as Grafana, SonarQube or Confluence, open and recently closed issues,
and earlier triages), writes down what it checked and what it found, and proposes 0–5 issue drafts. People review the
drafts in the app and create the issues they want.

Triage is its own run type (`Triage`). It runs as a Kubernetes Job like every other run, with the same agent
profiles, MCP servers, timeouts, RBAC and run page. Its agent is the Triage route of the template that runs the job
(the repository's Triage row, else the global Triage row, else the default route; see [Agent Routing](agent-routing.md)):
for a label triage the polling template, for an operator triage the executor template.

See also: [Issue Workflows — Flow 8](github-issue-workflows.md#flow-8-triage), [Configuration — Triage](configuration.md),
[Projects](projects.md), [API Reference — Triage](api-reference.md#triage-endpoints).

## Two Ways to Start a Triage

| | Operator triage (the Triage page) | Label triage (`agent:triage`) |
|---|---|---|
| Start | **Triage › New triage** in the app | Add `agent:triage` to an issue |
| Linked to an issue | No | Yes, the labelled issue |
| Needs | `operator` on the project, one enabled template | `TriageEnabled` on a template (see below) |
| Report goes to | The app only | The app and a comment on the issue |
| Re-run | **Re-run with feedback** in the app | In the app, or comment and set `agent:triage` again |

### Operator triage

The form asks for a title, what happened and what you expected (required), and optionally when (presets or a
range), the environment, where (a service, endpoint or page), the repository to start looking in, the version
that was running, links and IDs (trace IDs, dashboards, a failed run, a ticket) and what you already tried.

The side panel shows what the agent will use: the project's enabled repositories (the one that runs the job is
marked), the MCP servers merged into the run (the routed agent profile and the project, by name), the context sources and the
time limit. When the executor's Triage route does not resolve, the panel shows the reason; the triage still starts, its attempt
waits in the queue with that reason, and the triage page says so (for example "The attempt is queued and waits: No
agent route for Triage — set it in Settings → Agents → Routing"). The same applies while the route's credential is
paused, unless the Triage row has an available fallback, which then runs it. It also lists triages of the same project
from the last 30 days whose titles share words with yours, so you can open one instead of starting a duplicate.

The job runs on the "start looking in" repository's template when you pick one, otherwise on the project's first
enabled template by name ([Template Ordering](projects.md#template-ordering)). Nothing is posted to a tracker until
someone creates issues.

### Label triage

When a template has `TriageEnabled`, the loop polls its tracker for `agent:triage` issues. When the project has an
epic tracker (`EpicIssueProviderId`), the loop also polls it, and the project's first enabled template with
`TriageEnabled` (by name) runs those triages. So bugs can be reported in a repository's own tracker or in the
project's epic tracker; either way the agent reads every repository of the project.

Issues that also carry `agent:state:in-progress`, `agent:state:review`, `agent:state:error` or `agent:state:done` are skipped.

The triage appears in the app as soon as a job claims the issue, with its attempt marked as running; the RCA follows
when the run reports. When two projects poll the same tracker, a triage belongs to the project that first ran it, and
the other project's runs neither read nor write it.

## What the Agent Gets

- The executor's repository, and every other enabled repository of the project cloned read-only into `repos/`
  (the same mechanism as [project epics](epic-decomposition.md#epic-scope-repo-epics-and-project-epics)).
- The MCP servers of the routed agent profile and the project, project and repository steering, the brain (read-only)
  and the environment setup.
- `.agent/issue-context.md`: the issue with its newest 50 comments, or the operator's report (50 per kind: verified and unverified authors).
- `.agent/triage-context.md`: the earlier attempts of this triage (verdict, summary, questions and the feedback
  given after each) and up to 30 other triages of the project from the retention window, for duplicate detection.
- `.agent/open-issues/`: the open issues of every enabled tracker of the project, including the epic tracker when the triaged issue is there (`MaxOpenIssuesForContext` each).
- `.agent/closed-issues/`: the 200 most recently updated closed issues of each of these trackers. The index
  `.agent/closed-issues.md` has a section per repository with one line per issue: number, close date and reason (GitLab
  gives no reason), labels and title; the link is in the issue's file. The agent reads the section of the affected
  repository, searches the others by keyword and opens only the issues that fit. If a tracker cannot list its closed
  issues, the run continues without them and the index says so.

The prompt names the MCP servers configured for the run (they differ per deployment and project) and asks the agent
to call each one once to learn what it covers, then to look up every run, request, ID or time range the report names
in the running system's records before forming hypotheses. It then asks it to check cheap, high-signal sources
(recent changes and which version was deployed, existing issues and triages — an earlier triage's cause is a
hypothesis, not a fact), to form at least three hypotheses before testing them, to reproduce the reported symptom
in the workspace without pushing, to cite evidence for every claim, to call a source unavailable only after a call
to it failed, to prefer links and queries over pasted log lines, to never write to external systems, and to answer
`inconclusive` with questions instead of guessing.

Whether the problem is already known is two questions in the prompt. *Was it reported or fixed before?* The agent
checks the issues, then the git history of all branches, by issue number, keyword and affected files, because not every
project names issues in its commits. *Is the fix in the version that was running?* It checks which tags and release
branches contain the commit. A fix that is not released yet is a valid result: the agent names it instead of drafting
it again.

## The Report

The agent writes `.agent/triage-result.json`. The pipeline reads it leniently (only a missing or unknown verdict
fails the run), validates it and renders everything else from it:

- **Verdict** — `cause_found`, `inconclusive`, `not_a_bug` or `duplicate`, with confidence and whether it was
  reproduced.
- **From symptom to cause** — the causal chain, each step with its evidence.
- **Evidence** — every claim with its source, query and link.
- **What the agent investigated** — the hypotheses (confirmed, ruled out, open), every check in order (where, for
  which hypothesis, result) and what it did not check and why. The agent writes this list; it lets you judge
  whether it looked in the right places. The page also counts the checks per source. Next to each source that is one of the run's MCP servers, it shows how many calls the investigation really made to it, and ⚠ when it made none or the server was unavailable.
- **Questions** (inconclusive) and **issue drafts** (root fix, mitigation or prevention, each with a target
  repository).

When `TriageReviewEnabled` is on (default), a second agent session reviews the RCA adversarially (sources for every
claim, hypotheses really ruled out, no correlation presented as cause, no gaps in the chain, drafts trace to the
cause and duplicate no open issue, no secrets or personal data) and a refinement pass fixes its findings.

Deterministic checks run after the review: `cause_found` needs at least one investigated entry, at most 5 drafts
are kept, a draft with an unknown repository moves to the executor's repository with a warning, empty drafts are
dropped, an inconclusive result without questions gets a generic one, fields are cut to their size budgets, and a
result file over 100 KB fails the run.

Known secret values are masked on the raw text, before sanitizing, which would otherwise change characters of a secret
so it no longer matches. The run masks the whole result before it is stored and before the root cause analysis comment
is posted, with the project's secrets, the secrets of the run's own repository and the credentials of the run's MCP
servers (header values and secret-looking environment variables). Issues created from drafts and the tracker comments
the app posts later are masked with the secrets of every repository of the project and of every agent profile's MCP
servers. The hub validates the reported result again before it stores it.

For a label triage the pipeline posts (or updates) one comment on the issue with the same sections — the
investigated list and the drafts collapsed, values masked and sanitized, at most 60,000 characters — and sets
`agent:state:review` for every verdict.

## Reviewing and Creating Issues

On the triage page, a user with `operator` on the triage's project can:

- **Edit a draft** — kind, target repository (an enabled repository of the project), title and body. Edited drafts
  are marked; **Reset** restores the agent's version. The review does not run again on edits.
- **Create issues** — select drafts, optionally **Queue for implementation** (`agent:next`), and create them. The
  API creates each issue in the tracker of the target repository's template, with `agent:generated`, a footer
  naming the triage and attempt, and masked, sanitized text. The footer links a label triage's issue; an operator
  triage is named only by its short id, since its title is private text. Each issue is recorded as soon as it
  exists; a per-triage lock and the record make retries and double clicks safe. If an issue was created but could
  not be recorded, the error says so and names the issue, so nobody creates it again.
- **Re-run with feedback** (any state but running) or **Re-run with answers** (inconclusive) — starts a new attempt
  that reads the earlier attempts and your feedback.
- **Dismiss** with an optional reason. A dismissed triage keeps its history and can still be re-run.

When the triage's repository or tracker has left the project meanwhile (moved to another project, or removed), a
re-run is refused, because the tracker may be another team's by now: "This tracker is no longer in this project." You
can still dismiss the triage and create its issues in the project's current repositories; the comment and the label in
the old tracker are left out.

For a label triage the app also updates the issue: creating issues posts a summary comment and sets `agent:state:done`;
dismissing posts a short comment and sets `agent:state:wont-do`; a re-run posts the feedback as a comment and sets
`agent:triage`. These comments never name the app user (usernames are often e-mail addresses, and the tracker may be
public). A re-run whose comment or label cannot be written is refused, and no attempt is queued. After a re-run request
succeeds, the page says that the loop starts the next attempt from the label, and shows it once it runs.

Agents never create issues during a triage run: the hub refuses it, and a triage run's token refresh never includes
issue write access.

## Labels

| Label | Meaning |
|---|---|
| `agent:triage` | Queued for a triage run (label triage) |
| `agent:state:review` | The RCA is posted; the drafts wait for review in the app |

`agent:triage` → `agent:state:in-progress` → `agent:state:review` → `agent:state:done` (issues created) or `agent:state:wont-do`
(dismissed), or back to `agent:triage` for another attempt. A failed run sets `agent:state:error`, a cancelled one
`agent:state:cancelled`. A failed dispatch, or a run that ended because its agent credential was paused (quota used up or
login rejected; see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses)), returns the
issue to `agent:triage`, never to `agent:next`. A run whose fallback is on the same job template (Claude Code, or
OpenCode with the same Base URL) continues instead.

## The Triage Page and History

**Triage** in the navigation lists the triages of the project selected in the switcher (global roles may choose all
projects): status, problem, source, verdict and confidence, created issues, cost of the latest attempt (its tokens when
the tool reports no cost) and the last change. Tabs: All, Need you (RCA ready or questions), Investigating, Done; a
source filter and a title search.
Triages that need someone also appear on **Attention** and in its badge, and go as `triage.needs_you` to the notification destinations that select it (see [Notifications](notifications.md)).

A Triage run's run page shows its own steps — Preparation (including *Downloading issues and triage history*),
Investigation, RCA Review (hidden when the review is off) and Finalization (*Reporting RCA*) — and links back to the
triage.

Triages are deleted `TriageRetentionDays` (default 30) days after their last change, unless an attempt is running.
Created issues and tracker comments stay.

## Permissions

Viewing a triage needs `readonly` on its project; starting, editing, creating, re-running and dismissing need
`operator`. The Pipeline API checks the role against the project stored on the triage, on its UI surface
(`/api/ui/triages`, user tokens only), and records who acted from the token. Agent keys cannot reach it.

## Settings

| Setting | Where | Default |
|---|---|---|
| `TriageEnabled` | Template (Pipelines › template features) | off — gates only the `agent:triage` polling |

The review switch (`triageReviewEnabled`, on by default, per project) and the retention (`triageRetentionDays`) are in
[Configuration — Triage](configuration.md#triage).

## Limits

- The agent's write access is limited by the prompt, not enforced: the executor repository has a write token (as for
  decomposition) and MCP tools are used read-only by instruction.
- Known secret values are masked and text posted to a tracker is sanitized, and the review checks for secrets and
  personal data, but this is not airtight: a secret the configuration does not know (one the agent read from a log)
  is not masked, and neither is another repository's secret in the stored result or the analysis comment, because the
  run does not hold those secrets. Prefer links over pasted log lines in reports, and keep sensitive
  details out of label triages on public trackers.
- Moving an operator triage to a tracker, triaging a failed run from its page, and links to the app in tracker
  comments are not supported yet.
- A report or comment by someone outside the repository goes under "Unverified input", with hidden text removed. Open and
  closed issues by such authors that no person has accepted come without title and description, so the triage can miss
  that one of them reports the same problem. To include one, set a label that starts work on it, or quote it.
