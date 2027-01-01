# HTTP API Reference

The Pipeline API (`CodingAgent.Api`, port **8080**) exposes HTTP API endpoints for programmatic access to work item management, configuration, run history, and health probes.

## Availability

| Endpoint Group | Available |
|---------------|-----------|
| Work Items (`/api/work-items/`) | ✅ |
| Config Import/Export (`/api/config/`) | ✅ |
| Run Export (`/api/export/`) | ✅ |
| Health Probes (`/healthz`, `/readyz`) | ✅ |
| UI surface (`/api/ui/`) | ✅ |

> **Note:** The agents' SignalR hub (`/hubs/agent`) is a WebSocket transport endpoint, not a REST API, and is not covered in this reference. The UI hub (`/hubs/ui`) is described under [UI Surface Endpoints](#ui-hub-hubsui).

## Authentication

The API has two surfaces, and each accepts one kind of credential:

- **Service surface** — every path except `/api/ui/**`: the agent API keys below (`AgentApiKey`, `OperatorApiKey`).
- **UI surface** — `/api/ui/**`: a user token (`Authorization: Bearer <token>`) signed by the web host for the signed-in user. The browser never calls the API itself: the web host forwards its `/api/ui/**` and `/hubs/ui` requests and adds the token ([The web host and the browser client](authentication.md#the-web-host-and-the-browser-client)). API keys get `401` there, and user tokens get `401` on the service surface.

`/mcp` accepts only a user token marked `use=mcp`; see [MCP server](#mcp-server-mcp).

An endpoint without a declared policy is denied (`401` without credentials, `403` with an API key). Only `/healthz` and `/readyz` are anonymous.

`GET /api/status/summary` takes no bearer token: it accepts only the read-only status key in the `X-Status-Key` header (Helm `secrets.statusApiKey`; see [Observability](observability.md#status-summary-for-external-dashboards)).

Endpoints requiring the `AgentApiKey` policy accept credentials via two methods:

### Bearer Token (HTTP Header)

```
Authorization: Bearer <token>
```

### Query Parameter (WebSocket fallback)

```
GET /api/work-items/{id}/assignment?access_token=<token>
```

### Token Derivation

The service surface supports two kinds of API key:

1. **Master key (legacy)** — Use the raw `AGENT_API_KEY` value directly as the Bearer token. This works when no `agentId` query parameter is provided.

2. **HMAC-derived key (recommended)** — Each agent derives a unique key from the master key and its agent ID:
   ```
   derived_key = HMAC-SHA256(master_key, agent_id)  →  lowercase hex string
   ```
   Pass the derived key as the Bearer token and include `?agentId=<agent_id>` as a query parameter.

The `AGENT_API_KEY` environment variable of the Pipeline API (and of the Scheduler and Job Controller, which call it) sets the master key. See [Configuration](configuration.md#pipeline-api) for details.

---

## Work Item Endpoints

### GET /api/work-items/{id}/assignment

Retrieve the job assignment details for a work item. Agents call this after being dispatched to fetch the full job payload.

| Property | Value |
|----------|-------|
| **Auth** | `AgentApiKey` (required) |
| **Path parameter** | `id` — Work item GUID |

**Response codes:**

| Status | Description |
|--------|-------------|
| 200 | Success — returns `JobAssignmentMessage` JSON |
| 403 | An agent-derived key was used for a work item that is not assigned to that agent (its `AssignedAgentId` or `K8sJobName` does not match the `agentId`), or the key carries no agent identity |
| 404 | Work item not found or has no payload |
| 410 | Work item is in a terminal state (`Succeeded`, `Failed`, or `Cancelled`), or its agent route can no longer run. A refused route fails the work item with the reason as its error (`InfrastructureFailure`, and the reason code under `routeRefusal` in its payload, so a late `Running` report does not recover it). The reasons are `no_route` (the item was dispatched without a pinned route), `profile_unavailable` (the profile was deleted), `no_tool`, `template_changed` (the profile's job template changed after the item was dispatched), `config_collision` and `issue_not_accepted` (no person approved the issue as it is now). The agent exits without retrying |
| 503 | The assignment could not be enriched with fresh configuration (deleted provider, transient database failure). The agent retries; the work item stays `Dispatched` |

**Example request:**

```bash
curl -H "Authorization: Bearer $AGENT_API_KEY" \
  http://localhost:8080/api/work-items/550e8400-e29b-41d4-a716-446655440000/assignment
```

**Example response (200):**

```json
{
  "jobId": "550e8400-e29b-41d4-a716-446655440000",
  "issueIdentifier": "42",
  "issueDetail": { "identifier": "42", "title": "Fix login bug", "description": "...", "labels": ["agent:next"], "isAuthorVerified": true },
  "parsedIssue": { "requirementsSection": "...", "acceptanceCriteria": ["..."] },
  "issueComments": [],
  "repoProviderConfigId": "a1b2c3d4-...",
  "agentProviderConfigId": "b2c3d4e5-...",
  "providerConfigs": [],
  "pipelineConfiguration": { "maxRetries": 3, "agentTimeout": "00:30:00" },
  "initiatedBy": "manual",
  "qualityGateConfigs": [],
  "runType": "Implementation",
  "taskType": "Implementation"
}
```

The agent provider config in `providerConfigs` is built from the work item's route: its ID is the agent profile's, its provider type is the tool of the profile's job template, and its settings are the profile's tool settings plus the route's `model` and `effort` and, when set, its light tier (`lightModel`, `lightEffort`). When the item is on its main route and the row has a fallback on the same job template that the agent can switch to inside the run (Claude Code always, OpenCode only with the same Base URL, Kiro never), `fallbackAgentConfig` carries the fallback's provider config (built the same way, never in `providerConfigs`) and `fallbackCredential` its credential; otherwise both are null.

### POST /api/work-items

Queue a work item as `Pending`. The Scheduler calls this; the request names the task type and the repository. The API resolves the agent route (the repository's row, else the global task row, else the default) and pins its profile, model and effort on the work item when it is dispatched.

| Property | Value |
|----------|-------|
| **Auth** | `OperatorApiKey` (required) |
| **Content-Type** | `application/json` (a `JobDistributionRequest`) |

**Response codes:**

| Status | Description |
|--------|-------------|
| 201 | Queued — returns the work item's GUID. The work item is never refused for its route: the route is resolved when it is dispatched (spec 056), and a route that cannot run makes it wait |
| 409 | A live work item already exists for the issue |
| 422 | The project may not use the repository or one of the connections the request names: the repository was moved to another project, or a connection belongs to another project. The body is the text "The repository or one of its connections is no longer in this project." Nothing is queued and no label changes; the loop skips the issue |
| 503 | A change of connections was being saved for more than 10 seconds. Nothing is queued; the loop tries again in its next cycle |

### POST /api/work-items/{id}/dispatch

Start a `Pending` work item on a Kubernetes Job. The Scheduler's dispatch loop calls this.

| Property | Value |
|----------|-------|
| **Auth** | `OperatorApiKey` (required) |
| **Path parameter** | `id` — Work item GUID |

**Response codes:**

| Status | Description |
|--------|-------------|
| 200 | `{ "dispatched": true, "reason": "none" }`, or `{ "dispatched": false, "reason", "holdText", "templateKey", "credential", "fallbackCredential" }`: the item waits (stays `Pending`) and carries the reason as its hold, shown on the Work page. The API first resolves the item's route and pins it. Reasons: `no_route` (no row resolves, or the stored request cannot be read), `profile_unavailable`, `no_tool`, `no_template` (the profile's job template is not in the Helm values), `credential_paused` (a credential of the route is paused, and the row has no usable fallback or its fallback is paused too), `concurrency_limit` (the job template is at its limit), `global_concurrency_limit` (the limit for all agents is reached; the Scheduler ends its cycle), `pvc_unavailable` (no Kiro credential PVC is free), `tracker_unavailable` (the tracker cannot be read, so the label that queued the item is not confirmed) and `not_pending`. `queue_label_removed` is not a wait: the label that queued the item is gone, or its pull request is closed, so the item was cancelled and left the queue. Routing to the fallback is not a wait: such an item answers `dispatched: true` when it starts. `fallbackCredential` is the credential of the row's other route (the fallback's while the item is on its main route, the main route's while it is on the fallback) and null when the row has no usable fallback. `templateKey` and `credential` are what the item resolved to: the Scheduler skips the rest of the cycle's items of that template (`concurrency_limit`, `pvc_unavailable`) or credential and fallback credential (`credential_paused`; an item without a stored job template is still tried, because its route may have changed); the routing waits, `tracker_unavailable` and `queue_label_removed` stop nothing else. A wait that only an operator ends (`credential_paused`, `no_route`, `profile_unavailable`, `no_tool`, `no_template`) puts the item behind the other queued work; `tracker_unavailable` does too until the tracker may be asked again (a minute after the failed read) |
| 404 | Work item not found |
| 503 | Advisory lock timeout, running agents could not be counted (the Kubernetes Jobs could not be listed; dispatch attempt reason `agent_count_unavailable`), or Kubernetes Job creation failed. The item stays `Pending` and is retried next cycle |

---

### POST /api/work-items/{id}/status

Report a status transition for a work item. Agents call this to indicate progress (running), completion (succeeded), or failure.

| Property | Value |
|----------|-------|
| **Auth** | `AgentApiKey` (required) |
| **Path parameter** | `id` — Work item GUID |
| **Content-Type** | `application/json` |
| **Request size limit** | 1 MB |

**Request body:**

```json
{
  "status": "Running",
  "agentId": "agent-dotnet-1",
  "result": null,
  "errorMessage": null,
  "failureReason": null,
  "branchName": null
}
```

| Field | Type | Required | Description |
|-------|------|----------|-------------|
| `status` | string | ✅ | Target status (see valid values below) |
| `agentId` | string | ❌ | Identifier of the reporting agent |
| `result` | string | ❌ | Result payload (e.g., serialized output on success) |
| `errorMessage` | string | ❌ | Human-readable error description (set on failure) |
| `failureReason` | string | ❌ | Machine-readable failure classification (see valid values below) |
| `branchName` | string | ❌ | Feature branch the run works on. Stored on the work item so the Scheduler's housekeeping guard can see which branches have an active run |
| `podLogTail` | string[] | ❌ | The last lines of the agent pod's log, sent by the Job Controller when it fails a Job. The API sanitizes them and stores them on the run for diagnosis |

**Valid `status` values:**

| Value | Description |
|-------|-------------|
| `Pending` | Awaiting dispatch |
| `Dispatched` | Assigned to an agent, awaiting execution |
| `Running` | Agent has started execution |
| `Succeeded` | Completed successfully |
| `Failed` | Failed (timeout, infrastructure, or agent error) |
| `Cancelled` | Cancelled by user or system |

**Valid `failureReason` values** (only applicable when `status` is `Failed`):

| Value | Description |
|-------|-------------|
| `Timeout` | Work item exceeded configured timeout |
| `InfrastructureFailure` | Infrastructure-level failure (pod scheduling, OOM) |
| `AgentError` | Agent reported an error during execution |
| `TokenRefreshFailure` | Token refresh failed, lost API access |
| `ExitCodeFailure` | Agent process exited with non-zero code |
| `QualityGateExhausted` | Quality gates still failed when the retries ended (all used, or the fix agent changed nothing twice in a row) — run finalized as a draft PR |
| `GateRejected` | The analysis gate rejected the issue (needs refinement or won't do). Not an agent error |
| `ProviderUnavailable` | The agent's credential could not be used (quota used up or login rejected). The work is queued again as a new work item. Not an issue failure |

Values are matched case-insensitively. If `status` is `Failed` and no `failureReason` is provided, or the value is unknown, it defaults to `AgentError`.

**Response codes:**

| Status | Description |
|--------|-------------|
| 200 | Transition accepted |
| 204 | The work item is already at the requested status, or is already terminal. The first terminal report wins and later ones are no-ops |
| 400 | Invalid status transition (e.g., `Succeeded` → `Running`) |
| 403 | An agent-derived key was used for a work item that is not assigned to that agent |
| 404 | Work item not found |

**Example request:**

```bash
curl -X POST \
  -H "Authorization: Bearer $AGENT_API_KEY" \
  -H "Content-Type: application/json" \
  -d '{"status": "Succeeded", "agentId": "agent-dotnet-1", "result": "{\"prUrl\": \"https://github.com/org/repo/pull/123\"}"}' \
  http://localhost:8080/api/work-items/550e8400-e29b-41d4-a716-446655440000/status
```

---

### POST /api/work-items/{id}/priority

Set the dispatch priority weight for a pending work item. Operators call this to reorder items within the same task type tier before the Scheduler's dispatch loop starts them.

**Authentication:** OperatorApiKey

**Request body:**

```json
{ "priorityWeight": 100 }
```

`priorityWeight` is required and must be in the range `[0, 1000]`. A work item starts at `100` when it was dispatched manually and at `0` otherwise. Higher values dispatch first within the same task type tier (the task type's position in the `dispatchOrder` setting).

**Responses:**

| Status | Description |
|--------|-------------|
| 200 | Priority updated |
| 400 | `priorityWeight` missing or outside `[0, 1000]` |
| 404 | Work item not found |
| 409 | Work item is not in `Pending` status, or a concurrent update conflict occurred (retry) |

---

### GET /api/work-items/latest-outcome

Returns the status and optional final label of the most recently created work item for the given issue and provider. Used by the orphaned-label recovery sweep to distinguish a silently-succeeded run (hub completion report was lost) from a genuinely dead one.

**Authentication:** OperatorApiKey

**Query parameters:**

| Parameter | Type | Required | Description |
|-----------|------|----------|-------------|
| `issueIdentifier` | string | ✅ | Issue or PR number (e.g., `42`); `issueProviderConfigId` says in which repository |
| `issueProviderConfigId` | string | ✅ | Provider config ID that owns the issue |

**Responses:**

| Status | Description |
|--------|-------------|
| 200 | Returns `WorkItemLatestOutcome` JSON |
| 404 | No work item exists for the (issueIdentifier, issueProviderConfigId) pair |

**Example response (200):**

```json
{ "status": "Succeeded", "finalLabel": "agent:next" }
```

| Field | Type | Description |
|-------|------|-------------|
| `status` | string | Status of the most recently created work item (`Succeeded`, `Failed`, etc.) |
| `finalLabel` | string? | `FinalLabel` from the work item's completion payload, or `null` when absent or malformed |

---

### GET /api/work-items/active

List work items that are `Dispatched` or `Running` and were dispatched more than `olderThanSeconds` seconds ago. Items whose `DispatchedAt` is null are matched on `CreatedAt` instead. `Pending` and terminal items are never returned. Used by the Job Controller's reconciliation loop (timeout enforcement, the Dispatched sweep and orphan cleanup). The web Work page reads the same list through `GET /api/ui/work-items/active`, which also takes `projectId`.

**Authentication:** OperatorApiKey

**Query parameters:**

| Parameter | Type | Required | Description |
|-----------|------|----------|-------------|
| `olderThanSeconds` | integer | ✅ | Only items dispatched more than this many seconds ago are returned; `0` returns all active items |
| `projectId` | GUID | ❌ | Restrict the result to one project |

**Response:** `200` — JSON array of `ActiveWorkItemDto`

| Field | Type | Description |
|-------|------|-------------|
| `id` | GUID | Work item identifier (= `PipelineRun.RunId`) |
| `status` | string | `Dispatched` or `Running` |
| `dispatchedAt` | datetime? | When the item was dispatched (null when the dispatch time was never written; such items are matched on their creation time) |
| `agentSelector` | string | Label selector used to match an agent |
| `issueIdentifier` | string | Issue or PR number (e.g., `42`); a consolidation or an operator triage has its own key |
| `issueTitle` | string? | Issue title extracted from payload; null for older items |
| `k8sJobName` | string? | K8s Job name assigned at dispatch; null if not yet dispatched |
| `timeoutSeconds` | int | Per-item agent timeout in seconds, set when the item was queued. Items with 0 or less (rows from before the field existed) are skipped by timeout enforcement; there is no fallback to the global `AgentTimeout` |
| `currentStep` | string? | Current `PipelineStep` value from the in-memory run state. `null` when no live run is tracked (e.g., after API restart without Redis). |
| `createdAt` | datetime? | When the item was queued |
| `issueUrl` | string? | Web URL of the issue; null when the payload has none |
| `initiatedBy` | string? | Dispatch source from the payload (for example `loop:issue`, `manual`) |
| `projectId` | GUID? | Owning project; null for work without a project |
| `issueProviderConfigId` | string? | Tracker of the item; for a review, the repository. A consolidation or an operator triage has a fixed value |
| `taskType` | string? | `Implementation`, `Review`, `Rework`, `Decomposition`, `Consolidation` or `Triage` |
| `consolidationType` | string? | Consolidation run type; null for other work |
| `consolidationTemplateId` | string? | Consolidation template id; null for other work or global runs |
| `consolidationTemplateName` | string? | Consolidation template display name; null for other work or when unnamed |

---

## Triage Endpoints

The [triage](triage.md) endpoints, on the UI surface under `/api/ui/triages` (spec 051 2.7). They take only the signed-in user's token. Reading needs read on the triage's project; a list without `projectId` needs a global role. Starting, re-running, editing drafts, creating issues and dismissing need `operator` on the project. Every call that names a triage is checked against the project of the stored triage, so a triage the user cannot see answers `404`. The API records the acting user (`requestedBy`, `author`, `editedBy`, `createdBy`, `by`) from the token, whatever the body says. Bodies and responses use camelCase with snake_case enum values such as `need_you` or `cause_found`. A refusal answers with the reason as a JSON string.

| Method | Path | Description |
|--------|------|-------------|
| GET | `/api/ui/triages` | List: `projectId` (omit for all projects, global readers only), `tab` (`all`, `need_you`, `investigating`, `done`), `source` (`operator`, `issue`), `q` (title contains), `page` (from 1, default 1), `pageSize` (1 to 200, default 25). A page out of bounds is `400` with the reason. Returns `{ items, total }` |
| GET | `/api/ui/triages/similar` | Triages of `projectId` from the last 30 days whose titles share words with `title` (at most 3) |
| GET | `/api/ui/triages/preview` | What an operator triage of `projectId` would use, started in `startIn` (optional template id): the repositories (and which one runs the job), the MCP servers, tracker count, brain, steering, time limit, and why it cannot start, if so. Needs `operator` on the project |
| GET | `/api/ui/triages/by-run/{runId}` | `{ id }` of the triage a run belongs to, or `404` |
| GET | `/api/ui/triages/{id}` | The triage record with its status, the running attempt's WorkItem id and run facts per attempt |
| POST | `/api/ui/triages` | Start an operator triage: `{ projectId, request: { title, whatHappened, expected, from?, until?, environment?, where?, startInTemplateId?, version?, links?, alreadyTried? } }`. Writes the triage and its Pending WorkItem together |
| POST | `/api/ui/triages/{id}/rerun` | Start another attempt: `{ feedback?, answers?: [{ question, answer }] }` (the first 10 answers are kept; feedback and answers together have at most 40,000 characters). For a label triage it posts the feedback on the issue and sets `agent:triage`; the loop then starts the attempt |
| PUT | `/api/ui/triages/{id}/drafts/{draftId}` | Edit a draft: `{ kind, targetRepository, title, body }` (title at most 200, body at most 12,000 characters) |
| POST | `/api/ui/triages/{id}/drafts/{draftId}/reset` | Restore the agent's version of a draft |
| POST | `/api/ui/triages/{id}/create-issues` | Create issues from drafts: `{ draftIds, queue }` → `{ created, errors }`. Drafts already created are skipped |
| POST | `/api/ui/triages/{id}/dismiss` | Dismiss: `{ reason? }` |

**Status codes:** `400` invalid input (for example a repository or start-in template that is not an enabled template of the triage's project, or a project without an enabled template), `404` unknown triage, draft or project, `409` an attempt is running (re-run, create issues, dismiss), the draft's issue already exists, or the triage changed meanwhile, `502` a label triage's issue could not be updated for a re-run (no attempt was queued).

---

## Config Import/Export Endpoints

> ⚠️ **Warning:** The import endpoint is destructive — it clears ALL existing configuration before inserting the uploaded bundle. This operation is transactional (atomic commit or full rollback).

### GET /api/config/export

Download the full pipeline configuration as a JSON file.

| Property | Value |
|----------|-------|
| **Auth** | `OperatorApiKey` (required — agent-derived keys are rejected with 403) |
| **Response Content-Type** | `application/json` |
| **Response filename** | `pipeline-config-export.json` |

**Example request:**

```bash
curl -H "Authorization: Bearer $OPERATOR_API_KEY" \
  -o pipeline-config-export.json \
  http://localhost:8080/api/config/export
```

**Example response (200):**

```json
{
  "pipelineConfig": "{\"maxRetries\":3,\"agentTimeout\":\"00:30:00\",\"brainReadOnly\":false}",
  "providerConfigs": [
    {
      "id": "a1b2c3d4-e5f6-7890-abcd-ef1234567890",
      "kind": 1,
      "displayName": "GitHub — my-org",
      "providerType": "GitHub",
      "enabled": true,
      "configuration": "{\"displayName\":\"GitHub — my-org\",\"kind\":\"Repository\",\"providerType\":\"GitHub\",\"settings\":{\"clientId\":\"Iv1...\",\"installationId\":\"67890\",\"privateKeyBase64\":\"...\"}}"
    }
  ],
  "agentProfiles": [
    {
      "id": "b2c3d4e5-f6a7-8901-bcde-f12345678901",
      "name": "dotnet-standard",
      "configuration": "{\"displayName\":\"dotnet-standard\",\"jobTemplate\":\"dotnet\",\"settings\":{\"authMode\":\"subscription\"},\"mcpServers\":[]}"
    }
  ],
  "qualityGateConfigs": [
    {
      "id": "c3d4e5f6-a7b8-9012-cdef-123456789012",
      "name": "dotnet-build-test",
      "configuration": "{\"displayName\":\"dotnet-build-test\",\"compilationCommand\":\"dotnet\",\"compilationArguments\":[\"build\"],\"testCommand\":\"dotnet\",\"testArguments\":[\"test\"]}"
    }
  ],
  "reviewerConfigs": [
    {
      "id": "d4e5f6a7-b8c9-0123-def0-234567890123",
      "name": "security-reviewer",
      "configuration": "{\"displayName\":\"security-reviewer\",\"agents\":[{\"name\":\"Security\",\"prompt\":\"...\"}]}"
    }
  ],
  "projects": [
    {
      "id": "e5f6a7b8-c9d0-1234-ef01-345678901234",
      "name": "My Project",
      "enabled": true,
      "description": "Main product repository",
      "settings": "{\"maxRetries\":5}"
    }
  ],
  "jobTemplates": [
    {
      "id": "f6a7b8c9-d0e1-2345-f012-456789012345",
      "projectId": "e5f6a7b8-c9d0-1234-ef01-345678901234",
      "name": "dotnet-implementation",
      "configuration": "{\"repoProviderId\":\"a1b2c3d4-...\",\"issueProviderId\":\"...\",\"requiredLabels\":[\"dotnet\"]}"
    }
  ],
  "agentRouting": "{\"default\":{\"profileId\":\"b2c3d4e5-f6a7-8901-bcde-f12345678901\",\"model\":\"auto\",\"effort\":\"auto\"},\"byTaskType\":{}}",
  "agentCapacity": "{\"maxConcurrentAgents\":4,\"maxConcurrentByJobTemplate\":{\"dotnet,kiro\":3}}",
  "usageThresholds": "{\"fiveHourPercent\":75,\"sevenDayPercent\":90}",
  "notificationTemplates": "{\"templates\":{\"run.failed\":{\"title\":\"Run failed: {{issue.title}}\",\"body\":\"…\"}}}"
}
```

The `pipelineConfig`, `configuration`, `settings`, `agentRouting`, `agentCapacity`, `usageThresholds` and `notificationTemplates` fields contain serialized JSON strings (double-encoded). This preserves the exact format used internally. The `kind` of a provider config is exported as a number (`0` issue, `1` repository, `3` pipeline); the import also accepts the name. Its `projectId` is the project that owns the connection, or `null` for a global one; the import restores it. A bundle without it (from an older release) imports every connection as global.

`agentCapacity` holds the UI agent limits (Settings → Agents → Capacity; see [Configuration — Agent Capacity](configuration.md#agent-capacity)). Invalid limits are rejected before anything is cleared, with `Invalid agent capacity:` and the reasons. A limit for a job template this cluster does not define is kept and ignored. A bundle without `agentCapacity` (from an older release) imports with no UI limits.

`usageThresholds` holds the usage thresholds of the Claude subscription; a bundle without it (from an older release) leaves the defaults.

`notificationTemplates` holds the global notification template overrides (Settings → System → Notifications). Invalid templates are rejected before anything is cleared, with `Invalid notification templates:` and the reasons. A bundle without it (from an older release) imports with no overrides.

`agentRouting` is the global routing table; a repository's own rows are `agentRoutes` in its job template's configuration. A bundle from a release before agent routing has no `agentRouting` and carries agent provider configs and label-matched profiles: the import converts them in the same transaction, as the upgrade does (see the agent routing upgrade note in [Deployment](deployment.md)). A bundle whose routing or whose templates' rows name a profile it does not contain, an unknown task type, an invalid model, or an effort the profile's tool does not accept is rejected before anything is cleared. A fallback is checked like a route (its profile must be in the bundle too). A routing table without the switches gets **Light models** on when any row has a light model or light effort, and **Fallback routes** off. A job template this cluster does not define is not refused, so a bundle from another cluster imports; the Agent Profiles page flags those profiles.

A project's templates are the `jobTemplates` whose `projectId` points to it. A `templateIds` list in a bundle from an older version is ignored on import.

---

### POST /api/config/import

Upload a configuration bundle to replace all existing pipeline configuration.

| Property | Value |
|----------|-------|
| **Auth** | `OperatorApiKey` (required — agent-derived keys are rejected with 403) |
| **Content-Type** | `multipart/form-data` |
| **Form field** | `file` — The JSON bundle file |

**⚠️ This endpoint clears all existing configuration** (providers, profiles, quality gates, reviewers, projects, templates, agent routing, agent capacity limits, usage thresholds and global notification templates) before importing. Run history, work items, and consolidation data are preserved. A work item keeps its project when the bundle contains a project with the same `id`; a project that is not in the bundle is deleted, and its work items stay without a project.

**Example request:**

```bash
curl -X POST \
  -H "Authorization: Bearer $OPERATOR_API_KEY" \
  -F "file=@pipeline-config-export.json" \
  http://localhost:8080/api/config/import
```

**Example response (200 — success):**

```json
{
  "success": true,
  "message": "Imported: 2 providers, 1 profiles, 1 quality gates, 1 reviewers, 1 projects, 1 templates"
}
```

**Example response (400 — validation error):**

```json
{
  "success": false,
  "message": "Invalid JSON: '<' is an invalid start of a value. Path: $ | LineNumber: 0"
}
```

**Error conditions (400):**

| Condition | Message |
|-----------|---------|
| No file uploaded | `"No file uploaded"` |
| Invalid JSON | `"Invalid JSON: {details}"` |
| Not a configuration export: `providerConfigs`, `projects` or `jobTemplates` is missing (every export contains them, also when they are empty) | `"This file is not a configuration export. Nothing was changed."` |
| Settings out of range or unreadable | `"Invalid settings: {details}"` (the whole bundle is rejected; nothing is imported) |
| Agent routing unreadable or invalid | `"Invalid agent routing: {details}"` (the whole bundle is rejected; nothing is imported) |
| Agent capacity invalid | `"Invalid agent capacity: {details}"` (nothing is imported) |
| Usage thresholds unreadable or invalid | `"Invalid usage thresholds: {details}"` (nothing is imported) |
| Notification templates unreadable or invalid | `"Invalid notification templates: {details}"` (nothing is imported) |
| A quality gate is unreadable, has a blank name, or has neither a compilation nor a test command | `"Invalid quality gates: {details}"` (names each gate; nothing is imported) |
| A reviewer is unreadable, has a blank display name or no agents, or has an agent without a name or a prompt | `"Invalid reviewers: {details}"` (names each reviewer; nothing is imported) |
| A project or template has a secret name that is not letters, digits and underscores starting with a letter or underscore, or a template has a setup step without a name or a command | `"Invalid secrets or setup steps: {details}"` (names each project and template; nothing is imported) |

---

## Run Export Endpoint

### GET /api/export/runs.json

Download pipeline run history as a JSON file.

| Property | Value |
|----------|-------|
| **Auth** | `OperatorApiKey` (required — agent-derived keys are rejected with 403) |
| **Response Content-Type** | `application/json` |
| **Response filename** | `pipeline-runs-{date}.json` (e.g., `pipeline-runs-2026-07-15.json`) |

**Query parameters:**

| Parameter | Type | Default | Description |
|-----------|------|---------|-------------|
| `feedbackOnly` | boolean | `false` | When `true`, only returns runs that have structured feedback attached |
| `page` | integer | — | Page number (1-based, default 1 when `pageSize` is given). Providing `page` or `pageSize` returns a page slice instead of the full list |
| `pageSize` | integer | `50` | Page size, default 50. Providing it also turns paging on |

> **Note:** `feedbackOnly` is applied to the page slice when pagination is active — it does not filter across all pages before slicing. For full cross-run filtering, omit pagination and use `feedbackOnly` alone.

**Example request:**

```bash
# Download all runs
curl -H "Authorization: Bearer $OPERATOR_API_KEY" \
  -o runs.json http://localhost:8080/api/export/runs.json

# Download only runs with feedback
curl -H "Authorization: Bearer $OPERATOR_API_KEY" \
  -o feedback-runs.json "http://localhost:8080/api/export/runs.json?feedbackOnly=true"
```

**Example response (200):**

```json
[
  {
    "runId": "run-abc123",
    "issueIdentifier": "42",
    "issueTitle": "Fix login timeout",
    "finalStep": "Completed",
    "startedAtOffset": "2026-07-15T10:30:00+00:00",
    "completedAtOffset": "2026-07-15T10:45:22+00:00",
    "retryCount": 0,
    "pullRequestUrl": "https://github.com/my-org/my-repo/pull/123",
    "runType": "Implementation",
    "modelName": "claude-sonnet-4-20250514",
    "agentId": "agent-dotnet-1",
    "initiatedBy": "loop:issue",
    "harnessVersion": "6f1c9a0e3b7d42a85c10e9f4d2b8a7136e5c0f94",
    "totalTokens": 125000,
    "totalCost": 0.45,
    "feedback": null
  }
]
```

The response is a JSON array of run summary objects. Each object includes run metadata, timing, token/cost usage, and optional feedback. The full schema has 25+ fields — see `PipelineRunSummary` in the source for the complete list.

**`initiatedBy` values:**

| Value | Meaning |
|-------|---------|
| `loop:issue` | Issue-implementation run dispatched by the polling loop |
| `loop:review` | PR review run dispatched by the polling loop |
| `loop:rework` | PR rework run dispatched by the polling loop for a pull request labelled `agent:rework` |
| `loop:decomposition` | Epic decomposition run dispatched by the polling loop |
| `loop:triage` | Triage of an `agent:triage` issue dispatched by the polling loop |
| `manual` | Run dispatched manually from the UI |
| `consolidation:manual` | Consolidation run started by hand, on the Consolidation page or (a refactoring scan) on a repository's page |
| `consolidation:auto` | Consolidation run triggered automatically |
| `rehydrated` | Run re-created from a restarted orchestrator (original source unknown) |
| `recovery` | Run re-created by the orphan recovery of an agent that reconnected after an API restart (original source unknown) |

**`harnessVersion` field:**

Present on runs recorded after the version identity feature was introduced. Contains the git commit SHA of the agent image that executed the run (the `SERVICE_VERSION` value, for example `6f1c9a0e...`; `local` for locally built images). `null` for older runs predating this field. Set from the `SERVICE_VERSION` environment variable on the agent pod.

---

## UI Surface Endpoints

Every endpoint under `/api/ui` requires a user token whose grant has a role (global or on at least one project); a token without any role gets `403`. An endpoint can require more (for example a global role). Requests about a project the user cannot see answer `404`; requests the user can see but not change answer `403`.

### GET /api/ui/me

Returns the user and the roles their token grants, with project names resolved.

**Example response (200):**

```json
{
  "subject": "oidc:5f0c...",
  "username": "alice",
  "identitySource": "oidc",
  "globalRole": "readonly",
  "projectRoles": [
    { "projectId": "6f1c2a9e-0000-0000-0000-00000000000a", "projectName": "Alpha", "role": "operator", "known": true },
    { "projectId": "6f1c2a9e-0000-0000-0000-00000000000b", "projectName": null, "role": "readonly", "known": false }
  ]
}
```

`known: false` means no project has that ID; the binding grants nothing usable.

### GET /api/ui/health

Database and Redis state of the answering API replica, for the web UI's sidebar. Any role. It reads cached state only (the database monitor behind `/readyz`, the Redis connection flag). `redisConnected` is `null` when the API runs without Redis.

```json
{ "databaseConnected": true, "redisConnected": true }
```

### Configuration reads (any role)

These return slim views of the configuration for pages outside Settings. They never contain prompts, secrets or MCP servers.

| Path | Returns |
|---|---|
| `GET /api/ui/projects` | The projects the user can read, as `{ id, name, enabled }`, by name. A global reader gets all of them; a project-scoped user gets only its own. |
| `GET /api/ui/projects/{projectId}/templates` | The project's job templates as `{ id, name, enabled }`. `404` when the user cannot read the project or it does not exist. |
| `GET /api/ui/pipeline-settings` | `{ maxRetries, triageRetentionDays }`: global values, without project overrides. |
| `GET /api/ui/pipeline-names` | The pipelines the user can read, disabled ones included, by name, as `{ id, name, enabled, projectName, issueProviderId, repoProviderId }`. A global reader gets all of them; a project-scoped user gets only the pipelines of readable projects. |
| `GET /api/ui/pipelines` | The Pipelines page: `{ projects, templates, issueProviders, repoProviders, pipelineProviders, qualityGateConfigs, reviewerConfigs, agentProfiles, routes, maxRetries }`. Only the readable projects' templates (a template without a project only for global readers); projects carry only their id, name, enabled flag and template ids; templates, providers and agent profiles come with secrets masked. A template of a project the user does not administer also comes without its steering and with `****` as the command of each setup step. A project-scoped user gets only the providers their templates use, and empty quality gate and reviewer lists. `agentProfiles` is filled for a global `admin` only. `routes` maps each template ID to its resolved route per task type, as `{ taskType, profileName, tool, model, effort, source, jobTemplateKey, problem, credentialPausedText, fallbackText }`; `credentialPausedText` is the pause text when a credential of the route (of its model or its light model) is paused; `fallbackText` is set for a route with a fallback while Fallback routes is on, for example `Fallback: Claude key · claude-haiku-5-5 · low`; `source` is `Repository`, `GlobalTaskRow` or `GlobalDefault`. A route that does not resolve has only `problem`, the refusal text a work item would get. |

### Runs and work items (any role)

The lists take an optional `projectId`:
- Without it, the user needs global read; a project-scoped user gets `403`.
- With it, the user needs read on that project; otherwise `404`.

The run detail is checked against the run's own project. A run the user cannot read is `404`, like a missing one.

| Path | Returns |
|---|---|
| `GET /api/ui/runs` | Run history, newest first. The runs come without `outputTail` and `podLogTail` (the last lines of the agent output and of the pod log); `GET /api/ui/runs/{runId}` returns them. It has the same query parameters as `GET /api/pipeline-runs`: `page`, `pageSize`, `feedbackOnly`, `includeActive`, `finalStep`, `projectId`, `since`, `runType`, `runTypes` and `outcomes`. `page` starts at 1 and `pageSize` is 1 to 1000; a value out of bounds is `400` with the reason, never a clamped page. `outcomes` may repeat (`outcomes=NeedsRefinement&outcomes=WontDo`) and returns runs whose stored outcome is one of them. `runTypes` may repeat too (`runTypes=DecompositionAnalysis&runTypes=Decomposition`). Runs that finished before outcomes were stored were backfilled from their final step and their pull request, so they can only be `Succeeded`, `PrCreated`, `Failed`, `Cancelled` or `ConflictRestart`: a completed or merged run with a pull request is `PrCreated`, one without is `Succeeded`, a failed run is `Failed`, a cancelled or closed-PR run is `Cancelled`, and a conflicted run is `ConflictRestart`. The finer distinctions were never stored and cannot be recovered: a retry-exhausted draft PR, a timeout and a requeued run are all `Failed`, and a historical not-ready or won't-do run keeps the outcome of its final step (`Succeeded`) rather than `NeedsRefinement` or `WontDo`. |
| `GET /api/ui/runs/{runId}` | `{ run, agent }`: the run, and the agent it ran with as `{ profileName, model, effort, fallbackText }`. A run recorded before agent routing has only its `model`. `fallbackText` is the Run page's fallback line (`Fallback: Claude subscription paused (quota used up)`, or for a switch inside the run `Switched to Claude API key at codegen, 14:02 UTC: Claude subscription refused the call (quota used up)`), null for a run on its main route. |
| `POST /api/ui/runs/closed-issues` | From `{ runIds }` (at most 100, else `400`), the IDs of the runs that need nobody any more: their issue is closed in its issue provider, or it has a queued or running work item of the same kind. A run that does not exist or that the user cannot read is left out, and an issue counts as open when its provider fails. The API reuses a provider's answer for 5 minutes, so an issue closed or reopened just now can show its old state that long. |
| `GET /api/ui/work-items/pending?maxResults=&projectId=&taskType=` | The queue, in dispatch order. `taskType` (for example `Consolidation`) keeps only the items of that type. |
| `GET /api/ui/work-items/active?olderThanSeconds=&projectId=` | Dispatched and running work items. |

For a project-scoped user, a brain consolidation run's review outcome keeps only its counts: the lines, checks, flaky tests and pushed commit are left out. Global readers see the full outcome.

The actions on one work item need the `operator` role on the work item's stored project. A user who can only read that project gets `403`; a user who cannot see it gets `404`. A run's ID is its work item's ID, so cancelling a run uses the same endpoint.

| Path | Does |
|---|---|
| `POST /api/ui/work-items/{id}/cancel` | Cancels a queued item or an in-flight run. Returns `204` when it had already ended. |
| `PUT /api/ui/work-items/{id}/priority` | Sets the dispatch weight of a queued item from `{ priorityWeight }` (0–1000). Returns `400` outside that range and `409` once the item has left the queue. |

Re-dispatch needs the `operator` role on the run's stored project, with the same `403` and `404` rules.

| Path | Does |
|---|---|
| `POST /api/ui/runs/{runId}/redispatch` | Queues a new implementation run for the issue of a failed, cancelled or conflicted implementation run, with the run's providers and project. Returns `200` with the message to show, as a JSON string. The message says why the run waits when its route cannot run now, as for a [manual dispatch](#manual-dispatch-operator). Any other run, or an issue that already has queued or running work, is refused with `409` and the reason. Blocking labels such as `agent:state:error` are not cleared. |

### Backlog (any role)

`GET /api/ui/backlog?projectId=` returns the open issues of the enabled templates' issue providers, as `{ issues, isTruncated }`. Each issue names its tracker (`issueProviderConfigId`) and says whether it is ready to dispatch. It is not ready when it has open dependencies (`blockedBy`, `blockedByUrls`) or carries a label such as `agent:state:in-progress`, `agent:triage` or `backlog`. The API calls the providers with the stored credentials. `isTruncated` is set when a provider had more than 200 open issues. The `projectId` rule is the same as for the lists above.

### Template browse (any role)

The dispatch drawers browse a template's providers through `/api/ui/templates/{templateId}/…`. A template needs read on the project that owns it, and a template of no project needs global read. A template the user cannot read is `404`, like a missing one. When the template's provider is gone or fails, the API answers `502` with the message to show, as a JSON string. Pages hold 15 issues or pull requests, and `page` starts at 1 (`400` below that). `labels` can be repeated and is passed to the provider's label filter.

| Path | Returns |
|---|---|
| `GET …/issues?page=&labels=` | A page of the template tracker's open issues, as `{ items, page, pageSize, hasMore }`. |
| `GET …/issues/readiness?page=&labels=` | The dependency readiness of the same page's issues, by identifier. The checks are best-effort: when one fails, the issues checked so far are returned. |
| `GET …/labels` | The labels of the template's issue tracker. |
| `GET …/pull-requests?page=&labels=` | A page of the template repository's open pull requests. |
| `GET …/epics?page=&labels=` | The new and the approved epics (8 of each per page), merged. They come from the project's epic tracker when it has one, otherwise from the template's tracker. |
| `GET …/epic-labels` | The epic tracker's labels, without the epic workflow labels. |
| `GET …/active-issues` | The issues and pull requests of the template's trackers and repository that already have work, as `[{ issueIdentifier, issueProviderConfigId, status }]`. `Pending` means queued. `Running` covers dispatched and running work, and work that ended within the dedup cooldown. |

### Manual dispatch (operator)

The dispatch drawers enqueue work with `POST /api/ui/templates/{templateId}/…/dispatch`, and a pull request rework with `…/rework`. The request names only the template and the issue or pull request. The API reads the item from the template's providers, with the stored credentials. The caller needs operator on the template's project, and a template of no project needs global operator. A template the user cannot read is `404`; one they can read but not operate is `403`.

The answer is `200` with the message to show, as a JSON string. The work item is queued as `Pending`, and the Scheduler's dispatch loop starts it. When its route cannot run now (no route, a missing profile or job template, a paused credential), the message says why, for example `⏳ Queued #42. It waits: Kiro paused — quota used up, since …` (spec 056). A wait for an agent limit or a Kiro credential PVC shows only on the Work page. The item keeps waiting until it can start or is removed on the Work page; the loop's queue sweep does not cancel manually queued work. A refusal is `409`, and a provider that is gone or fails is `502`; both carry the reason as a JSON string.

| Path | Dispatches |
|---|---|
| `POST …/issues/{issueIdentifier}/dispatch` | An issue of the template's tracker, for implementation. An issue with open dependencies, or one with `agent:state:review`, is refused. A dispatch-ineligible label such as `agent:state:error` or `agent:state:done` is replaced with `agent:next` first. |
| `POST …/pull-requests/{number}/dispatch` | An open pull request of the template's repository, for review. |
| `POST …/pull-requests/{number}/rework` | An open pull request of the template's repository, for an agent to make the changes its comments ask for and push them. A pull request from a fork, or one with queued or running work, is refused. |
| `POST …/epics/{issueIdentifier}/dispatch` | An epic of the epic tracker (the project's, otherwise the template's own): for analysis, or for decomposition once it carries `agent:epic-approved`. |

### Agents

| Path | Returns |
|---|---|
| `GET /api/ui/agents` | The agent registry, in the same shape as `GET /api/agents`. A global reader gets every agent. A project-scoped user gets only the agents running work of their projects, so idle agents and other projects' runs are not shown to them. |
| `GET /api/ui/agents/credential-pool` | `{ total, available, claimed }` for the Kiro credential pool. `claimed` counts the PVCs of active work items; a PVC a chat holds is not counted. `total` is `0` when pooling is not configured. Needs a global role. |

### Agent credentials (spec 056)

The pause of each agent credential (`kiro`, `claude-subscription`, `claude-api-key`, `opencode`, and `opencode:<backend>` per OpenCode backend, e.g. `opencode:commandcode`; URL-encode it in a path): see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses).

| Path | Does |
|---|---|
| `GET /api/ui/agent-credentials` | Any role. `{ credentials, heldByReason, usageThresholds }`: every credential a profile or a route (main, light, fallback) uses, OpenCode backends included (light models while Light models is on, fallbacks while Fallback routes is on), plus any paused one, as `{ credential, displayName, paused, reason, source, since, until, detail, pausedBy, text, heldItems, profiles, usage, routed }`. `usage` (Claude subscription only) lists the last reading per window as `{ window, label, utilization, resetsAt, seenAt, thresholdPercent }`; `routed` is true when a route uses it: for its model, its light model (while Light models is on) or, while fallback routes are on, its fallback; `usageThresholds` is `{ fiveHourPercent, sevenDayPercent }`. `reason` is `quota_exhausted`, `auth_failed`, `usage_threshold` or `manual`; `source` is `auto` (an agent's report or a usage threshold) or `manual`; `until` is null for a pause until resumed; `detail` is the provider's masked line or the operator's note; `text` is the pause text the waiting work shows; `heldItems` counts the queued items waiting for it. `heldByReason` counts the queued items with a stored hold per hold reason. |
| `POST /api/ui/agent-credentials/{credential}/pause` | Global operator. Pauses the credential from `{ until, note }` (`until` null: until resumed; `note` at most 200 characters), replacing any pause. `204`. `400` for an end time in the past or a longer note, `404` for a credential that is not one of the names above (an OpenCode backend is `[a-z0-9._-]{1,64}`). Logged with the user. |
| `POST /api/ui/agent-credentials/{credential}/resume` | Global operator. Ends the pause; the work waiting for it becomes eligible at once. For the Claude subscription, windows at or over their usage threshold are let through until they reset. `204`, also when it was not paused; `404` for a credential that is not one of the names above (an OpenCode backend is `[a-z0-9._-]{1,64}`). Logged with the user. |
| `PUT /api/ui/agent-credentials/usage-thresholds` | Global admin. Replaces the usage thresholds of the Claude subscription from `{ fiveHourPercent, sevenDayPercent }` (0–100, 0 = off). `204`; `400` with one line per problem. Each change is logged with the user. |

The Scheduler reads `GET /api/agents/credentials` (operator key): `[{ credential, paused }]` for every credential in use (profiles' and routes' — main, light and fallback — OpenCode backends included; light models while Light models is on, fallbacks while Fallback routes is on), plus any paused one, for the `pipeline.agent_credential.paused` gauge.

### Agent Chat (operator)

Every path needs an operator role. A chat runs with the MCP servers, secrets and steering of the project it is launched for, so launching it needs operator on that project, and a chat without a project needs global operator. The API records who launched each chat. Only that user can prompt it, keep it alive or end it, as long as they can still operate on its project; an admin can use any chat. Anyone else gets `404`, as for a chat that does not exist, and so does any agent that was not launched here: pipeline agents cannot be prompted. Refusals carry the reason as a JSON string: `400` for a profile, model or effort that cannot be launched, `409` for a request that cannot be served or an agent limit set in the Helm chart, and `502` when the pod cannot be started.

| Path | Does |
|---|---|
| `GET /api/ui/chat/options` | Returns `{ profiles, connectTimeoutSeconds }`. `profiles` lists the agent profiles whose job template exists and has a tool, as `{ id, displayName, tool, models, efforts, defaultModel, defaultEffort, pausedText, modelEfforts }`; `pausedText` is set when a credential the profile uses, its own or that of a route naming it, is paused; several texts are joined with `; ` (the profile stays listed; a launch on a paused credential, the profile's or for an OpenCode model that of its backend, answers `409`). `models` is `auto`, the models routes name for the profile and the entries of the stored model list of the profile's credential; `efforts` are the efforts the tool accepts; `modelEfforts` holds them per model for a tool whose efforts depend on the model (OpenCode), otherwise it is null. With the query parameter `projectId` (operator on that project) the project's repository rows count, otherwise those of every project the caller can read. The defaults are the global default route's model and effort when that route names the profile, otherwise `auto`. |
| `POST /api/ui/chat` | Launches a chat pod from `{ profileId, projectId, model, effort }` on the profile's job template, then waits until the pod connects (up to `connectTimeoutSeconds`). Without `model` or `effort` the profile's defaults are used. Returns `{ agentId, model }`. A profile whose job template is gone, a model the options do not offer for the profile, or an effort its tool does not accept is refused with `400` and the reason. A launch on a paused credential (the profile's, or for an OpenCode model that of its backend) is refused with `409` and the pause text, for example `Kiro paused — quota used up, since 2026-11-02 06:26 UTC (until 2026-12-01 00:00 UTC)`, before the agent limits are checked. A chat counts toward the [agent limits](configuration.md#agent-capacity); a Helm limit that is reached refuses it with `409`, for example `4 of 4 agents are running for dotnet,kiro (limit set in the Helm chart). Try again when one finishes.` (for the all-agents limit: `4 of 4 agents are running (limit set in the Helm chart). …`). UI limits never refuse a chat. `502` when the running agents cannot be counted (`Could not check how many agents are running. Try again.`), when another agent start holds the lock for longer than a minute (`Another agent is starting. Try again.`), when no Kiro credential PVC is free (`No agent credentials available. Try again later.`), or when the pod does not connect in time. |
| `POST /api/ui/chat/{agentId}/prompt` | Sends `{ sessionId, text }`. The API adds the profile's and project's MCP servers, and on the first prompt also the project's secrets and steering. The reply streams to the chat's group on the [UI hub](#ui-hub-hubsui), tagged with the `sessionId`. Returns `204`. |
| `POST /api/ui/chat/{agentId}/keepalive` | Resets the idle clock of the chat's pod. Returns `204`. |
| `POST /api/ui/chat/{agentId}/terminate` | Ends the chat and stops its pod. Returns `204`. |

### Consolidation (global)

The Consolidation page's API. Several templates and projects can share one brain, so reading needs a global role and starting a brain consolidation the global `operator` role. A brain that a project owns is reviewed for that project alone, so `admin` on the project is enough to start its review. A refactoring scan covers one template, so `operator` on the template's project is enough to start it. The page lists consolidation runs with `GET /api/ui/runs?runType=Consolidation` and cancels a queued one with `POST /api/ui/work-items/{id}/cancel`.

| Path | Returns |
|---|---|
| `GET /api/ui/consolidation` | `{ templates, brains }`. `templates` lists the enabled templates of enabled projects, by project name, as `{ id, name, projectId, projectName, supportsRefactoringDetection }`. `brains` lists the brains those templates use, by name, as `{ id, name, templateIds, reviewTemplateId }`; `templateIds` are the enabled templates that use the brain, and `reviewTemplateId` is the template a review starts from, or `null` when the brain is read-only for all of them. |
| `GET /api/ui/consolidation/templates/{templateId}/refactoring-scan` | `{ maxProposals, maxProposalsIsProjectOverride, hotspotLookbackDays, reviewEnabled, reviewEnabledIsProjectOverride }`: the values a refactoring scan of the template runs with, which are the global settings with the template's project overrides. |
| `GET /api/ui/consolidation/auto-counters` | `{ brainCounters, refactoringCounters }`, each entry `{ count, threshold, blocked }`. `brainCounters` is keyed by brain ID and `refactoringCounters` by template ID. Only the run types whose automatic threshold is above zero are counted; `blocked` says why the next automatic run is suppressed. |
| `POST /api/ui/consolidation/runs` | Queues a run from `{ type, templateId, autoDispatch, refactoringFocus }`. `type` is `BrainConsolidation` or `RefactoringDetection`. `autoDispatch` labels a refactoring scan's issues `agent:next`. `refactoringFocus` (`All`, `Structure`, `Correctness`, `Design` or `Tests`, default `All`) picks which detection agents a refactoring scan runs (`All` runs all four). Returns `200` with the message to show, as a JSON string. A run of the same scope that is already queued or running, a configuration error or an unknown template is refused with `409` and the reason. A refactoring scan of a template needs operator on the template's project (`404` when the user cannot read that project, `403` when they can read but not operate it); a brain consolidation needs a global operator, or `admin` on the template's project when that project owns the brain (`403` otherwise). |

### Pipeline loop

Loop control is desired state. Start, Stop and Resume only record the request in the pipeline configuration and return `202`. The Scheduler leader checks every 5 seconds: it starts the loop if it should run and doesn't, stops it if it runs and shouldn't, and resumes it after a newer resume request. It then pushes the loop status to the API (`PUT /api/scheduler/loop-status`, operator key) when the status changes, and at least every 30 seconds. A Start the Scheduler refuses appears in the status's `validationErrors` a few seconds later. A Start while the Scheduler is down is applied when it comes back.

| Path | Who | Returns |
|---|---|---|
| `GET /api/ui/loop/status` | Any role | `{ isLoopActive, runRequested, statusMessage, currentIssueIdentifier, processedCount, failedCount, queueCount, isCircuitBroken, lastPollError, currentCycleTemplateIndex, currentCycleTemplateCount, validationErrors, templateStatuses, reportedAt }`. `runRequested` is whether Start was the last command; while it differs from `isLoopActive`, a Start or Stop is still being applied. `reportedAt` is `null` when the Scheduler has not reported in the last 2 minutes; the status then says it is waiting for the Scheduler. A project-scoped user gets only their projects' entries in `templateStatuses`, and no messages, errors or current issue, which can name other projects' templates and issues. |
| `POST /api/ui/loop/start` | Global `operator` | `202`. Asks for the loop to run. |
| `POST /api/ui/loop/stop` | Global `operator` | `202`. Asks for the loop to stop after the current cycle. |
| `POST /api/ui/loop/resume` | Global `operator` | `202`. Asks for a loop that its circuit breaker paused to resume. |

Saving the pipeline settings through `PUT /api/ui/settings/pipeline` keeps the stored loop request, so a settings page loaded before a Start or Stop does not undo it.

### UI hub (`/hubs/ui`)

The SignalR hub of the signed-in UI: live output of runs and replies of chats. It takes the user token (any role) over WebSockets, JSON protocol only; API keys and anonymous callers are refused. The connect token lasts the session and carries `use=hub`: only the hub accepts it, every `/api/ui` endpoint answers it with `403`, so it is no HTTP credential. The hub closes the connection when the token expires. A connection joins the groups of what it shows, and the hub has no other methods:

| Method | Allowed when | Then receives |
|---|---|---|
| `SubscribeToRun(runId)` / `UnsubscribeFromRun(runId)` | The user can read the project of the run's work item. | The output so far and, while the run is active, a `RunStateSnapshot` (`OnRunStateSnapshot`); then `OnOutputLines`, `OnStepTransition`, `OnQualityGateResult` and `OnRunCompleted`. `OnRunCompleted` is sent only when the agent itself reports the end over the hub. A cancelled, timed-out or failed run can end without it, so a client also reads `GET /api/ui/runs/{runId}`. |
| `SubscribeToChat(agentId)` / `UnsubscribeFromChat(agentId)` | The user launched the chat (or is a global `admin`) and can still operate on its project, as for the chat endpoints. | `OnChatResponse` and `OnChatCompleted` for every prompt of the chat; each carries the prompt's `sessionId`. |

A refused subscription fails with a `HubException` that reads the same whether the run or chat does not exist or belongs to someone else. `/hubs/agent` is for agent pods only: a connection without an `agentId` is closed, and user tokens are refused.

### MCP server (`/mcp`)

A read-only [MCP](https://modelcontextprotocol.io) server over Streamable HTTP, stateless, so any API replica answers. It takes a user token marked `use=mcp` (any role). The web host mints that token for a caller who signed in at the identity provider ([MCP server](authentication.md#mcp-server)); it opens no other endpoint, and every other credential gets `401` or `403` here. Only `POST` is served.

| Tool | Arguments (all optional unless stated) | Answers |
|---|---|---|
| `find_runs` | `project`, `number` (issue or pull request), `outcomes`, `types`, `since`, `limit` (1–50, default 20) | Runs, newest first, running ones included |
| `get_run` | `runId` (required), `outputLines` (0–200, default 50) | One run: outcome, failure reason, the run page's diagnosis with its next step, quality gates, agent, tokens and cost, changes, review counts, last output lines |
| `get_queue` | `project` | What runs now, and up to 50 waiting items in dispatch order with the reason each one waits |
| `get_status` | none | The pipeline loop, paused agent credentials, and the projects the caller can read |

`project` takes a name or an ID. A caller with a global role may leave it out for all projects, a caller with one project for that project; a caller with several projects must name one. A project or run the caller cannot read is answered like one that does not exist. Settings, secrets, steering, chats and brain review detail are never part of an answer. Issue titles, failure reasons and output lines can hold text by people outside the repository; the server's instructions tell the client to treat them as information.

### Settings (admin)

`/api/ui/settings/**` is the Settings page's API and requires the global `admin` role, except for the routes the project page and the repository page use. These need `admin` on the project: `GET /pipeline`, `GET /projects/{id}`, `PUT /projects`, `PUT /projects/{projectId}/templates`, `GET /projects/{projectId}/notifications/status`, `POST /projects/{projectId}/notifications/test`, and the [connections and repositories of a project](#connections-and-repositories-of-a-project). For a project admin, `PUT /projects` keeps the stored enabled flag, epic tracker and brain switches, and `PUT /projects/{projectId}/templates` takes only the Behaviour fields of a template already in that project, with the triage switch only when the project owns the repository and the tracker connection; a new project or template, or another project's, is `404` (see [Projects](projects.md#project-page)). The settings API covers the pipeline configuration, agent profiles, routing and capacity, quality gate configs, reviewer configs, projects, provider configs, templates (`PUT /projects/{projectId}/templates`, `DELETE /projects/{projectId}/templates/{templateId}`, `POST /templates/move`), config import and export, and the first-run banner (`GET /first-run`, `POST /first-run/dismiss`). These writes are not on the service surface: `/api/config/**` keeps only the configuration reads and export and import. Import validation is the same on both. Agent profiles are read only here: `/api/config/**` has no profile read, and its `GET /provider-configs?kind=Agent` is refused with `400`.

Agent profiles, routing and capacity:

| Path | Does |
|---|---|
| `GET /agent-profiles` | `{ profiles, jobTemplates }`: the profiles with MCP server secrets masked, and the job templates of the Helm values as `{ key, tool }`. |
| `PUT /agent-profiles` | Saves a profile. It needs a display name no other profile has, a job template the Helm values define with a tool, tool settings, and MCP servers with different names; a body without tool settings comes from a page of an older release and is refused with `This page is out of date; reload`. A Claude Code profile needs `authMode` `subscription` or `apiKey` (`Auth mode must be subscription or apiKey.`). A profile has no enabled flag (spec 056; an `enabled` field in the body is ignored). Refusals are `400` with the reason; a refusal because of routes names each row. |
| `DELETE /agent-profiles/{id}` | Deletes a profile. A profile that routes name is refused with `400`, naming each row. |
| `GET /agent-routing` | `{ routing, profiles, jobTemplates, modelLists, pausedCredentials }`: the global table as `{ default, byTaskType, lightEnabled, fallbackEnabled }`, each route `{ profileId, model, effort, lightModel?, lightEffort?, fallback? }` (the optional light tier; blank means the route's own model or effort; `fallback` is a route of the same shape without its own `fallback`); the profiles a route can name as `{ id, name, tool, jobTemplateKey, baseCredential }` (`baseCredential`: the profile's credential without a model); and the job templates. `modelLists` holds the stored model list of each credential list that has one, as `{ credential, tool, entries: [{ name, label, efforts }], updatedAt, jobName, lastError, lastErrorAt }` (`credential`: the list key, `kiro`, `claude-subscription`, `claude-api-key` or `opencode`). `efforts` are the efforts the list's source names for the model (OpenCode's variants, or the levels Anthropic's models endpoint reports for the API key), otherwise null. `pausedCredentials` maps every paused credential to its pause text. Repository rows are on the templates (`agentRoutes`). |
| `PUT /agent-routing` | Replaces the global table. Every row is checked: the default row is required once a profile exists, the profile must exist on a job template with a tool, the model must be set (`auto` lets the tool choose) and the effort one the tool accepts. A light model or light effort, when set, is checked like the route's own. A row's fallback is checked like the route under the label `<Row> (fallback)`, whatever the switches say, with two extra refusals: `<Row> (fallback): a fallback cannot have its own fallback.` and `<Row> (fallback): uses the same credential as the route (<name>), so it would be paused at the same time.` The switches are saved with the table; a switch missing from the body is saved as off. An invalid table is refused with `400` and one line per invalid row. A body that names a task type twice is refused with `400`. |
| `GET /agent-capacity` | `{ all, templates, unknownTemplateRuns, unknownTemplateChats, countsAvailable }`: one row for all agents (`templateKey` null) and one per deployed job template, each `{ templateKey, tool, runningRuns, runningChats, helmLimit, uiLimit, effectiveLimit, effectiveSource, credentialPausedText }`, the last set when a credential of the template's profiles, their own or that of a route naming them, is paused (several texts are joined with `; `). A limit of `0` means none; `effectiveSource` is `helm`, `ui` or null. When the agent Jobs cannot be listed, `countsAvailable` is `false` and the counts are `0`. See [Configuration — Agent Capacity](configuration.md#agent-capacity). |
| `PUT /agent-capacity` | Replaces the UI limits from `{ maxConcurrentAgents, maxConcurrentByJobTemplate }`, each 0–100 (0 = no limit). Returns `204`. A value out of range, an invalid or repeated template key, or more than 100 entries is refused with `400` and one line per problem. Limits for templates that are not deployed and `0` values are dropped. Each changed value is logged with the user. |

Notifications (spec 059):

| Path | Does |
|---|---|
| `GET /notifications` | `{ publicUrl, destinations, templates }`: the public URL (or null when not set), the global destinations from the Helm values in configured order as `{ name, type, host, events, valid, lastDelivery }` (never the URL; an invalid destination has `valid: false`, an empty host and no button), and the global template overrides by event key as `{ title, body }`. `lastDelivery` is null or `{ destinationId, destinationName, attemptedAt, outcome, statusCode, error, lastDeliveredAt }`. |
| `PUT /notifications/templates` | Body: `{ "<event>": { title, body }, … }`; replaces all global overrides, and `{}` removes them all. Returns `204`. An unknown event, an unknown placeholder or an invalid title/text is refused with `400` and one line per problem; a missing body is `400` with `The notification templates are missing.` |
| `POST /notifications/test` | Body: `{ destinationName }`. Sends the fixed test message with one attempt to a valid global destination and returns `{ success, statusCode, message }` (`200` even when delivery fails, with the reason in `message`). An unknown or invalid destination is `404`. Neither the answer nor an error contains the destination URL. |

Project notifications (spec 059):

| Path | Does |
|---|---|
| `GET /projects/{projectId}/notifications/status` | The last delivery of each stored destination that has a record, in the destinations' order, as `[ { destinationId, destinationName, attemptedAt, outcome, statusCode, error, lastDeliveredAt } ]`; never the URL. Admin on the project. A missing project or a non-Guid id is `404`. |
| `POST /projects/{projectId}/notifications/test` | Body: a destination `{ id?, name, type, url, host?, events?, enabled? }`. A masked `****` URL resolves only from this project's stored destination with the same id; an unknown masked URL is `400` with `Destination '<name>': the URL must be entered again.`. Sends the fixed test message with one attempt and returns `{ success, statusCode, message }` (`200` even when delivery fails). A refusal is `400` naming the destination, never the URL; admin on the project; a missing project or non-Guid id is `404`. |
| `PUT /projects` | Saves the project including its notifications. A project without a name is refused with `400`. destinations are checked on every save (at most 10, unique names, type `discord` or `teams`, the URL rules, at least one event), the server sets `id` and `host`, and refusals are `400` naming the destination, never the URL. A secret name that is not letters, digits and underscores starting with a letter or underscore is refused with `400` naming it, as on a template save. |

A template save checks its `agentRoutes` the same way. A save without `agentRoutes` keeps the stored rows; an empty object removes them. A project admin's template save keeps the stored rows whatever it sends.

Secrets never leave the API here, not even for an admin:
- The URL of a global notification destination is never returned, not even as ****: the page shows its name, type, host and events.
- These values come back as `****`:
  - project secrets;
  - repository secrets of a template;
  - every notification destination URL of a project;
  - every MCP server env value and header (in projects and agent profiles);
  - provider secrets;
  - the provider settings `privateKeyBase64`, `token` and `accessToken`.
- Saving `****` keeps the stored value under the same key (MCP servers are matched by name; a repository secret keeps the value of the same template as stored in the project it is saved into). A key that is left out is removed.
- Saving `****` keeps the stored URL of the destination with the same id; a `****` for a new destination is refused with `Destination '<name>': the URL must be entered again.` A save without notifications keeps the stored ones.
- A `****` with no stored value behind it is refused with `400` and the key named. This happens, for example, after renaming an MCP server, for a new provider or for a repository secret key the template does not have. Enter the value again.
- A stored provider credential is only used with its stored URL (`apiUrl`, `baseUrl`). A provider whose URL changed while a credential is still `****` is refused with `400`. Enter the credential again.
- The same holds for the MCP servers of a project: when the URL of an `http` or `sse` server, or the command or arguments of another server, changed while an env value or header is still `****`, the save is refused with `400`. An agent profile keeps the stored values.
- The only exception is `GET /api/ui/settings/export`: the backup file contains live credentials, so treat it as a secret.

The provider operations of the Settings page run in the API:

| Path | Does |
|---|---|
| `GET /provider-configs?kind=` | The provider configs of a kind, masked. |
| `PUT /provider-configs` | Saves the config. A config of kind `Agent` is refused with `400`: the tool settings are on the agent profile. A save never changes the owner of a stored config; a repository in use does not become a brain, nor the reverse (`400`). With `?copyFrom={id}&copyFromKind={kind}`, a new config takes its `****` credentials and its owner from that stored provider. Settings creates a repository's related issue, repository and pipeline providers this way. |
| `DELETE /provider-configs/{id}?kind=` | Deletes the config. A config that a template (repository, issue tracker, brain or CI), a project (epic tracker), or a queued or running job uses is refused with `400`, naming each use. |
| `PUT /provider-configs/owner` | Changes the owner of connections: `{ connectionIds, projectId }`, where `projectId` `null` makes them global. All or none. Refused with `400` and the connections named when another project uses one of them (`Only one project can own a connection.`), or when a queued or running job does that the new owner does not cover. |
| `POST /provider-configs/check` | Checks the GitHub App or GitLab credentials in the posted form, and the repository or project when one is named. Returns `{ success, message }`. A right the runs need and the credentials lack is named in `message`, but does not fail the check. |
| `POST /provider-configs/actions-access` | Whether the GitHub App can read the repository's workflow runs, as `{ success, message }`. |
| `POST /provider-configs/repositories` | The repositories the GitHub App installation can access, as `[{ fullName, owner, name }]`. Returns `400` with the reason when the credentials fail. |
| `POST /provider-configs/initialize` | Checks access and creates the agent labels the tracker needs (see [Which labels a repository gets](github-issue-workflows.md#which-labels-a-repository-gets)), as `{ success, message }`. `success` is `false` when some labels could not be created. Returns `400` with the reason when access fails. |
| `GET`, `POST /provider-configs/{id}/agent-labels` | Whether the stored issue provider's repository has the agent labels it needs, or creates them. Returns `true` or `false`. |
| `POST /models/{credential}/update` | Full path `POST /api/ui/settings/models/{credential}/update`: runs a model-fetch Job for the credential's list (`kiro`, `claude-subscription`, `claude-api-key`, `opencode`; `opencode:<backend>` updates the OpenCode list) and stores it. `200` with the stored list (as in `modelLists`), `400` `Unknown agent credential '{credential}'.` for an invalid credential, `409` while another update of the same list runs, `502` with the reason as a JSON string when the update fails (the previous list is kept). The Claude API key's list comes from Anthropic's `GET /v1/models`. The call can take up to about five minutes. |

Every operation takes the form as posted. Its `****` values are filled in from the stored config with the same ID and kind, under the URL rule above.

Changes that touch connections, their owners, or the templates and projects that name them run one at a time, across all API replicas. A change that waits longer than 10 seconds is refused with `409` and `Another change is being saved. Try again.` Creating a job takes the same lock, so a job never starts on connections that move to another project at that moment.

A save checks each connection that changes: a template's repository, issue tracker, brain and CI, and a project's epic tracker, must exist, be of the right kind, and be global or owned by the same project. Otherwise it is refused with `400`, naming the field. `POST /templates/move` moves the project connections of the template with it, and is refused with `400` when something else in the old project, or a queued or running job, still uses them. `DELETE /projects/{id}` gives the project's templates and connections to the Default project.

#### Connections and repositories of a project

Under `/api/ui/settings/projects/{projectId}`, for `admin` on the project. The owner of a new connection is always the project of the route, whatever the body says. A connection of another project and a global one do not exist here: their ID is answered with `404`. Credentials are always masked.

| Path | Does |
|---|---|
| `GET /connections` | `{ connections, globalBrains, epicTrackerName, allowedServers, stackLabels, brainReviewAfterRuns }`: the connections the project owns, each with its `uses` (and, for a brain, the template its review starts from or why it cannot start); ID and name of each global brain; the name of the epic tracker; the addresses a project admin may enter; the labels that quality gates and reviewers match. |
| `POST /connections` | Checks and adds a connection. The server creates its ID. Returns `{ id, message }`. |
| `PUT /connections/{connectionId}` | Checks and changes a connection. Its kind stays, and its role (repository or brain) while it is in use. For a project admin, `****` keeps the stored credential only when nothing but the name, and for a repository the base branch, changes; otherwise `400` with `Enter the credentials again. A stored credential only works for the repository it was entered for.` |
| `DELETE /connections/{connectionId}` | Deletes a connection that no template, epic tracker, and queued or running job uses. |
| `POST /connections/check` | `{ connectionId?, draft }`: checks a form without saving. Returns `{ success, message }`. |
| `POST /connections/repositories` | The repositories a GitHub App installation can access, for entered credentials only. |
| `POST /connections/{connectionId}/agent-labels` | Creates the agent labels an owned issue tracker needs. Returns `true` or `false`. |
| `POST /repositories` | Adds a repository with its connections, all or nothing. `repository`, `issueTracker` and `ci` (null for none) each hold exactly one of `existingId`, `sameAsRepository` and `draft`; the rest is `name`, `brainId`, `brainReadOnly`, `stackLabels`, the workflow switches, `createLabels` and, for a global admin, `managedByProject`. Returns `{ templateId, note }`; `note` says when the labels could not be created. A refusal is `400` with `{ part, message }`, where `part` is `Repository`, `IssueTracker`, `Ci` or null. |
| `PUT /repositories/{templateId}/binding` | `{ brainId, brainReadOnly, ciId, stackLabels, enabled }`. `enabled` counts only when the project owns the repository and the tracker connection; otherwise the stored value stays. A body without one of the fields is refused with `400`. |
| `DELETE /repositories/{templateId}` | Removes a repository whose repository connection the project owns (`400` otherwise); its connections stay. The global admin removes any repository with `DELETE /projects/{projectId}/templates/{templateId}`. |
| `PUT /epic-tracker` | `{ connectionId }`: a tracker the project owns, or null for none; the field is required. |

Saving and checking refuse with `400` and the reason:

- the server is not an [allowed server](configuration.md#allowed-servers), or the address is not a plain `https` address. A global admin is not limited to the listed servers;
- the credentials do not work, or lack a right the runs need (see [Required Permissions](deployment.md#required-permissions)). For a global admin a missing right is only noted;
- a setting the provider type does not have, or one that is missing, too long (names 128, addresses 2,048 characters) or holds control characters;
- the project already has a connection of that kind to the same target;
- the repository or tracker is already connected in another project, or is another project's epic tracker.

---

## Health Probe Endpoints

> No authentication required.

### GET /healthz

Kubernetes liveness probe. Returns 200 if the process is running. Never checks external dependencies — failure triggers pod restart.

**Example response (200):**

```json
{
  "status": "ok"
}
```

### GET /readyz

Kubernetes readiness probe. Returns 200 if ready to accept traffic, 503 during graceful shutdown drain, database connectivity loss, or Redis backplane disconnection.

**Example response (200):**

```json
{
  "status": "ready"
}
```

**Example response (503 — database unreachable):**

```json
{
  "status": "unhealthy",
  "reason": "database_unreachable"
}
```

**Example response (503 — Redis backplane disconnected):**

```json
{
  "status": "unhealthy",
  "reason": "redis_backplane_disconnected"
}
```

---

## Endpoint Summary Table

| Method | Path | Auth | Description |
|--------|------|------|-------------|
| POST | `/api/work-items` | OperatorApiKey | Queue a work item (its route is resolved when it is dispatched) |
| POST | `/api/work-items/{id}/dispatch` | OperatorApiKey | Start a pending work item |
| GET | `/api/work-items/{id}/assignment` | AgentApiKey | Fetch job assignment |
| POST | `/api/work-items/{id}/status` | AgentApiKey | Report status transition |
| GET | `/api/work-items/{id}/status` | OperatorApiKey | Current status of a work item (KubernetesWorkDistributor job status check and Job Controller reconciliation) |
| POST | `/api/work-items/{id}/priority` | OperatorApiKey | Set dispatch priority weight (Pending items only) |
| GET | `/api/work-items/pending` | OperatorApiKey | List Pending work items in dispatch order (Scheduler dispatch loop) |
| GET | `/api/work-items/active` | OperatorApiKey | List Dispatched and Running work items older than a threshold |
| GET | `/api/work-items/active-identifiers` | OperatorApiKey | Active or recently terminated issue/provider pairs for dispatch deduplication |
| GET | `/api/work-items/latest-outcome` | OperatorApiKey | Status and final label of an issue's latest work item (orphaned-label recovery) |
| GET | `/api/work-items/is-distributed` | OperatorApiKey | Whether an issue has a queued, running or recently terminated work item (Scheduler dedup and orphan sweep) |
| GET | `/api/work-items/staleness` | OperatorApiKey | Whether an issue has had an agent error since a time, and its last successful completion |
| GET | `/api/work-items/counts-by-status` | OperatorApiKey | Work item counts by status and agent selector, plus the oldest Pending timestamp (Scheduler Prometheus gauges) |
| GET | `/api/work-items/active-decomposition-count` | OperatorApiKey | Count of active decomposition work items (Scheduler concurrency limit) |
| GET, POST, PUT | `/api/ui/triages/…` | User token; read or operator on the triage's project | [Triage endpoints](#triage-endpoints): list, read, preview, start, re-run, edit drafts, create issues, dismiss |
| GET | `/api/config/export` | OperatorApiKey | Download config bundle |
| POST | `/api/config/import` | OperatorApiKey | Upload config bundle (destructive) |
| GET | `/api/config/pipeline` | OperatorApiKey | The stored pipeline configuration (Scheduler config read) |
| GET | `/api/config/projects` | OperatorApiKey | All projects with their templates joined in (Scheduler config read) |
| GET | `/api/config/provider-configs` | OperatorApiKey | Provider configs of a kind, secrets redacted unless `includeSecrets` is requested (Scheduler and dispatch config read) |
| GET | `/api/config/quality-gate-configs` | OperatorApiKey | Quality gate configurations (Scheduler config read) |
| GET | `/api/config/reviewer-configs` | OperatorApiKey | Reviewer configurations (Scheduler config read) |
| GET | `/api/config/templates` | OperatorApiKey | All pipeline job templates (Scheduler config read) |
| GET | `/api/feedback-comment-outbox/pending` | OperatorApiKey | Pending feedback-comment outbox entries (Scheduler delivery relay) |
| POST | `/api/feedback-comment-outbox/{id}/complete` | OperatorApiKey | Mark a feedback-comment outbox entry complete (Scheduler delivery relay) |
| POST | `/api/feedback-comment-outbox/{id}/fail` | OperatorApiKey | Record a feedback-comment delivery failure (Scheduler delivery relay) |
| GET | `/api/pipeline-runs/` | OperatorApiKey | Paginated run history, optionally merged with in-flight active runs (orchestrator and monitoring page) |
| POST | `/api/pipeline-runs/` | OperatorApiKey | Persist a completed run summary sent by the orchestrator (idempotent) |
| GET | `/api/pipeline-runs/active-branches` | OperatorApiKey | Branch names of active pipeline runs (Scheduler housekeeping guard) |
| GET | `/api/export/runs.json` | OperatorApiKey | Download run history |
| GET | `/api/ui/me` | User token | The signed-in user and their roles |
| GET | `/api/ui/health` | User token | Database and Redis state for the sidebar |
| GET | `/api/ui/projects` | User token | Projects the user can read |
| GET | `/api/ui/projects/{projectId}/templates` | User token | Templates of a readable project |
| GET | `/api/ui/pipeline-settings` | User token | Global settings pages outside Settings show |
| GET | `/api/ui/pipeline-names` | User token | Pipelines the user can read, disabled ones included (by name) |
| GET | `/api/ui/pipelines` | User token | The Pipelines page: readable projects' templates and the configuration the template table shows (secrets masked) |
| GET | `/api/ui/runs`, `/api/ui/runs/{runId}` | User token | Run history and run detail (per project) |
| POST | `/api/ui/runs/closed-issues` | User token | Which of the given runs have an issue that is closed or worked on again |
| GET | `/api/ui/work-items/pending`, `/api/ui/work-items/active` | User token | Queue and in-flight work items (per project) |
| POST, PUT | `/api/ui/work-items/{id}/cancel`, `/api/ui/work-items/{id}/priority` | User token, operator of the item's project | Cancel a run or queued item; set queue priority |
| POST | `/api/ui/runs/{runId}/redispatch` | User token, operator of the run's project | Queue a failed run's issue again |
| GET | `/api/ui/backlog` | User token | Open provider issues with their dispatch readiness (per project) |
| GET | `/api/ui/templates/{templateId}/…` | User token, read on the template's project | The drawers' issues, readiness, labels, pull requests, epics and active work |
| POST | `/api/ui/templates/{templateId}/…/dispatch` | User token, operator of the template's project | Queue an issue, pull request or epic from the drawers |
| GET | `/api/ui/agents` | User token | Agents (all for global readers; those running their projects' work for scoped users) |
| GET | `/api/ui/agents/credential-pool` | User token, global read | Kiro credential pool usage |
| GET | `/api/ui/agent-credentials` | User token, any role | Agent credentials and their pauses |
| POST | `/api/ui/agent-credentials/{credential}/pause`, `/resume` | User token, global operator | Pause or resume an agent credential |
| PUT | `/api/ui/agent-credentials/usage-thresholds` | User token, global admin | Usage thresholds of the Claude subscription |
| GET | `/api/agents/` | OperatorApiKey | Every registered agent, enriched with issue/run/PR context from its active run (Scheduler gauges read it) |
| GET | `/api/agents/credential-pool` | OperatorApiKey | Kiro credential pool snapshot: configured, available and claimed PVCs (Scheduler gauges read it) |
| GET | `/api/agents/capacity` | OperatorApiKey | Running agents and the limits that apply, in total and per job template; the Scheduler's agent gauges read it |
| GET | `/api/agents/credentials` | OperatorApiKey | Each agent credential in use (routes' and OpenCode backends included) and whether it is paused; the Scheduler's credential gauge reads it |
| GET, POST | `/api/ui/chat/options`, `/api/ui/chat` | User token, operator of the chosen project (global operator without one) | Launchable chat profiles; launch a chat pod |
| POST | `/api/ui/chat/{agentId}/prompt`, `/keepalive`, `/terminate` | User token, the chat's owner or an admin | Prompt, keep alive or end a chat |
| GET | `/api/ui/consolidation`, `/api/ui/consolidation/auto-counters`, `/api/ui/consolidation/templates/{templateId}/refactoring-scan` | User token, global read | The Consolidation page's brain and scan rows, automatic-start counters and refactoring scan settings |
| POST | `/api/ui/consolidation/runs` | User token; global operator, operator on the template's project for a refactoring scan, or admin on the project that owns the brain for its review | Queue a brain consolidation or refactoring scan run |
| GET | `/api/ui/loop/status` | User token | Pipeline loop status (template entries filtered for scoped users) |
| POST | `/api/ui/loop/start`, `/stop`, `/resume` | User token, global operator | Ask the Scheduler leader to start, stop or resume the loop |
| PUT | `/api/scheduler/loop-status` | OperatorApiKey | The Scheduler leader pushes the loop status |
| POST | `/api/scheduler/maintenance/retention-sweep` | OperatorApiKey | Run the database retention sweep (Scheduler hourly trigger, leader-gated) |
| GET | `/api/status/summary` | Status key (X-Status-Key) | Aggregate queued, in-flight and 24-hour succeeded/failed work item counts (external dashboards; only exists when a status key is configured) |
| POST | `/mcp` | User token marked `use=mcp` | The read-only MCP server: runs, queue and status |
| GET/PUT/POST/DELETE | `/api/ui/settings/**` | User token, admin (the project page's and the repository page's routes: admin on the project) | Settings, including notifications (secrets masked; export unredacted) |
| GET | `/healthz` | Anonymous | Liveness probe |
| GET | `/readyz` | Anonymous | Readiness probe |
