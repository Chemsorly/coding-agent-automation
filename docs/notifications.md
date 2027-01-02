# Notifications

The platform posts a short message to Microsoft Teams or Discord when something needs a person: a run failed, an issue
needs refinement, a pull request is ready for review, an epic's plan or missing sub-issues wait for approval, a triage needs an answer, or an
agent credential was paused or is available again. Delivery is best effort; the Attention page stays the full list.

See also: [Observability — Notifications](observability.md#notifications) for the metrics, span and log lines, and
[Deployment](deployment.md#key-valuesyaml-settings) for the Helm values.

## Events

| Event | Sent when | Goes to |
|---|---|---|
| `run.failed` | a run ends Failed, Timed out or with a draft PR, or a work item is failed after the agent rejected it repeatedly | global and project destinations |
| `run.needs_refinement` | the analysis finds the issue not ready to implement | global and project destinations |
| `run.pr_ready` | a run opens a pull request ready for review (the pipeline never merges) | global and project destinations |
| `plan.ready` | the decomposition plan is posted and waits for `agent:epic-approved`, or an epic review proposes missing sub-issues and waits for approval | global and project destinations |
| `triage.needs_you` | a triage result needs a person: "RCA to review" or "Questions to answer" | global and project destinations |
| `credential.paused` | an agent's report, an operator or a usage threshold pauses a credential | global destinations only |
| `credential.resumed` | an operator resumes the credential, or the pause's end time passes | global destinations only |

Nothing is sent for consolidation runs, cancelled runs, won't-do verdicts, conflict restarts, or work queued again after a credential pause (the `credential.paused` message covers that). Each event is sent once, by the API replica that recorded the change.

Known gaps:

- a run completed by orphan recovery or by the cleanup after a failed completion sends nothing;
- a `run.failed` is not withdrawn when the work item later recovers;
- a pause whose end time passed is announced as resumed when the API next reads it, not at the end time;
- a triage result reported twice by the same job can send twice.

## Destinations

| | Global destination | Project destination |
|---|---|---|
| Defined by | the operator, in the Helm values `notifications.destinations` | a project admin, on the project page → Notifications |
| Receives | the events it selects from every project, including the credential events when selected | the events it selects of its own project; the five project events only |
| Webhook URL kept in | a Kubernetes Secret; the UI shows only the host, never the URL, and config exports do not include global destinations | the project record, shown as `****` in the UI, exported with the config bundle |
| A change applies | after `helm upgrade`, which restarts the API; a new URL in the same Secret needs a restart of the API Deployment | on save |
| Limit | none | 10 per project |

### Global Destinations (Helm)

```yaml
notifications:
  destinations:
    - name: ops
      type: discord
      existingSecret: caa-notify-ops
      secretKey: url
      events: [run.failed, credential.paused]
```

```bash
kubectl create secret generic caa-notify-ops --from-literal=url='https://discord.com/api/webhooks/<id>/<token>'
```

A destination name is 1–40 characters of `a-z`, `0-9` and `-`, starts with a letter or digit, and is unique. The chart refuses to render bad values.

`events` selects what the destination gets. An empty list (`events: []`, the default) means all seven events: the two credential events **and the five project events of every project**. A project event goes to every global destination that selects it and to that project's own destinations, so a global destination and a project destination that post to the same channel show each project event twice. To keep the operator channel to the credential events, list them: `events: [credential.paused, credential.resumed]`.

Settings → System → Notifications (global admin) lists the global destinations read-only, with their last delivery and a "Send test" button. An entry whose URL is not a valid webhook URL shows "invalid URL", is skipped, and the API logs an Error that names it and starts anyway.

### Project Destinations

The project page → Notifications tab (project admins) lists the project's destinations and their last delivery. A destination has a name, type, URL, events (all five are checked for a new one) and enabled. "Send test" works on the unsaved form; a stored URL stays `****` and is used as stored. Saving `****` keeps the stored URL. Remove asks for confirmation and takes effect when the notifications are saved. Destinations are saved with the project, so they follow its permissions, its export and its deletion.

## Setting Up Microsoft Teams

1. In the channel, add a workflow from the template "Send webhook alerts to a channel".
2. Choose the team and channel.
3. Copy the URL the trigger "When a Teams webhook request is received" shows. The trigger must allow **Anyone**; tenant-only triggers need a sign-in token and are not supported. The URL looks like `https://<…>.api.powerplatform.com/…/workflows/…/triggers/…?…sig=…`. Old `*.logic.azure.com` URLs stopped working on 2025-11-30 and are refused with a message that says so.
4. The workflow belongs to the person who created it: add a co-owner, or it stops when that person leaves.

Teams answers `202` as soon as the workflow run is queued, so "Delivered" means Teams accepted the message, not that the card was posted; failures inside the workflow (card too large, owner gone, broken connection, the "Post card" action's limit of about 25 posts per 5 minutes) show only in the workflow's run history (28 days).

## Setting Up Discord

1. In Discord: Server Settings → Integrations → Webhooks → New Webhook (needs the Manage Webhooks permission).
2. Choose the channel.
3. Copy Webhook URL.

Accepted hosts are `discord.com`, `discordapp.com`, `ptb.discord.com` and `canary.discord.com`; the platform always posts to `https://discord.com/api/v10/webhooks/<id>/<token>?wait=true`. Messages never mention anyone (`allowed_mentions` is empty) and Markdown characters from issue titles and texts are escaped. A deleted webhook answers `404`, shown as "webhook deleted": create a new webhook and replace the URL.

## Messages and Templates

A message holds a title, a body, a colour and fixed buttons (in Discord, links under "Links"), each only when its URL is known. The colours are red for `run.failed` and `credential.paused`, amber for `run.needs_refinement`, `plan.ready` and `triage.needs_you`, and green for `run.pr_ready` and `credential.resumed`. The buttons are "Open issue", "Open PR" and "Open run" for run events; "Open triage" and "Open issue" for triage; and "Open credentials" for credential events. "Open run", "Open triage" and "Open credentials" need `web.publicUrl`.

Built-in defaults:

| Event | Title | Body |
|---|---|---|
| `run.failed` | `Run failed: {{issue.title}}` | `{{run.type}} for {{issue.id}} in {{project}} ended as {{run.outcome}}.<br>{{failure}}` |
| `run.needs_refinement` | `Needs refinement: {{issue.title}}` | `The analysis found {{issue.id}} in {{project}} not ready to implement. The reasons are in a comment on the issue.` |
| `run.pr_ready` | `PR ready for review: {{issue.title}}` | `{{issue.id}} in {{project}} has a pull request ready for review.` |
| `plan.ready` | `Epic waits for you: {{issue.title}}` | `{{run.type}} for {{issue.id}} in {{project}} is done. Read the newest comment on the epic. To create the sub-issues it proposes, change the label to agent:epic-approved.` |
| `triage.needs_you` | `Triage needs you: {{triage.title}}` | `{{triage.state}} in {{project}}.` |
| `credential.paused` | `Credential paused: {{credential}}` | `Reason: {{reason}} ({{source}}). Paused until: {{until}}.<br>{{detail}}` |
| `credential.resumed` | `Credential available again: {{credential}}` | `{{credential}} was resumed ({{source}}).` |

Allowed placeholders:

| Events | Placeholders |
|---|---|
| `run.failed`, `run.needs_refinement`, `run.pr_ready`, `plan.ready` | `event`, `project`, `time`, `issue.title`, `issue.id`, `issue.url`, `run.type`, `run.outcome`, `run.url`, `pr.url`, `failure`, `agent`, `model` |
| `triage.needs_you` | `event`, `project`, `time`, `triage.title`, `triage.state`, `triage.url`, `issue.url`, `drafts` |
| `credential.paused`, `credential.resumed` | `event`, `project`, `time`, `credential`, `reason`, `source`, `until`, `detail` |

An unknown value (no PR, no public URL) renders as empty text, except `{{until}}`, which reads `unknown` for a pause without an end time; `{{failure}}` and `{{detail}}` are masked and cut to 300 characters.

- A template is plain text with `{{name}}` placeholders from the list of its event, nothing else (no conditions, loops or formatting).
- Line breaks are kept.
- An unknown placeholder is refused on save with its name.
- The title template is 1–200 characters, the body template at most 2000; the rendered title is cut to 200 and the body to 1500 characters, ending in "…".
- A global admin overrides templates for the instance (Settings → System → Notifications), and a project admin for the project's five events. A project override applies only to the messages to that project's own destinations (a missing one falls back to the global override, then the built-in default), while global destinations always use the global override or the built-in default.
- "Reset to default" removes an override; the editor shows the allowed placeholders and a preview with sample values.
- Global overrides are part of the config bundle (`notificationTemplates`); project overrides travel with the project.

## Delivery

- One in-memory queue of 500 per API replica; a full queue drops the new event, counted and logged.
- One sender per replica sends in order, one destination after another.
- A request times out after 10 seconds.
- A network error, a timeout or a `5xx` is retried up to 3 times after 1–5 seconds.
- A `429` is retried after the wait the service names when that is at most 30 seconds, otherwise the delivery ends `rate_limited`.
- Any other `4xx` ends `rejected` without retry.
- A `2xx` is `delivered`.
- At least 2 seconds between two requests to one Discord webhook (its limit is 30 per minute) and 250 ms for a Teams workflow.
- Redirects are not followed and private or cluster-internal addresses are refused.
- On shutdown, queued events are not sent (counted, logged).

Each destination shows its last delivery (time, outcome, HTTP status and an error text without the URL), for example "Delivered 12 min ago" or "Rejected 2 h ago: 404 (webhook deleted)". "Send test" sends "Test notification from Coding Agent" with a single attempt and updates it. The last delivery is runtime data: it is not exported, and a project's entries are deleted with the project.

Nothing is stored for later and no alert rule watches the deliveries; the counter and the last delivery show failures (see [Observability — Notifications](observability.md#notifications)).

## Security

- A webhook URL is a secret (Discord's token is in its path, Teams' `sig` in its query). A global destination's URL is kept in a Kubernetes Secret, never shown in the UI (only the host is), and not exported with the config bundle; a project's URL is kept in the project record, shown as `****` in the UI, and exported in the config bundle, so keep exports private. It is never written to a log, span, metric or stored error, nor sent to agent pods.
- A message carries only the rendered title and body and the issue, PR and cockpit links, never prompts, logs or secrets.
- Text from issues, failures and triages is unverified input: masked, cut, escaped for Discord and sent as plain text runs to Teams, so it cannot format the card or mention anyone.
- Each type is locked to its vendor's hosts and `https`, and the API pods connect out to Discord and Teams; the chart's NetworkPolicy covers agent pods only.
- See [Design decisions](internals/decisions.md#notifications-operator-destinations-in-helm-project-destinations-in-the-ui-best-effort-delivery).

## Permissions

| Action | Needs |
|---|---|
| Define global destinations | the operator (Helm values) |
| Edit the global templates, send a test to a global destination | global `admin` |
| Add, edit or remove a project's destinations and templates, send them a test | `admin` on that project |

## Troubleshooting

| What you see | Why | What to do |
|---|---|---|
| Last delivery "Rejected 2 h ago: 404 (webhook deleted)" | the Discord webhook was deleted | create a new webhook and replace the URL |
| "Rejected" with a `400` or another `4xx` | the service refused the message or the URL | check the URL; for Teams check the trigger allows Anyone |
| "invalid URL" on a global destination | the URL in the Secret breaks the URL rules | fix the Secret and restart the API |
| Teams shows Delivered but nothing in the channel | the workflow failed after accepting the message | open the workflow's run history |
| no "Open run" button | `web.publicUrl` is not set | set it in the Helm values |
| `rate_limited` | the service asked to wait more than 30 seconds | fewer events per destination, or another destination |
| a message is missing after an API restart | it was still queued | see the `shutdown` count of `pipeline.notifications.dropped` |
