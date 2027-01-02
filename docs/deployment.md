# Deployment

## Architecture

The application runs on Kubernetes as five distinct processes:

- **Web UI** (`CodingAgent.Web`) — The backend-for-frontend (BFF) of the browser UI, which runs as Blazor WebAssembly. It signs users in, keeps the session cookie, serves the client's files from the web image, and forwards `/api/ui/**` and the UI hub `/hubs/ui` to the Pipeline API with a user token it signs ([User Token Secret](#user-token-secret)); the token never reaches the browser. It renders no pages, holds no agent API key, no database or Redis connection, no provider credentials and no Kubernetes access, and references none of the server projects (specs 051, 052). See [Authentication](authentication.md#the-web-host-and-the-browser-client).
- **Pipeline API** (`CodingAgent.Api`) — HTTP and SignalR hub server. Authoritative database owner (EF Core + Postgres). Hosts `AgentHub` (agents), `UiHub` (the web UI), `AgentRegistryService`, `OrchestratorRunService`, `DatabaseMaintenanceService`, `ChatJobDispatcher`, `ChatSessionWatcher`, and `ChatHeartbeatTracker`.
- **Job Controller** (`CodingAgent.JobController`) — Reconciliation of dispatched work: `ReconciliationService` watches the K8s Jobs, enforces timeouts and records each Job's outcome on its work item. It dispatches nothing. Leader-elected via a `caa-{release}-dispatch-lock` Lease (name configured via `jobController.leaderElection.dispatchLeaseName`). Stateless; all state lives in Postgres via the API.
- **Scheduler** (`CodingAgent.Scheduler`) — Owns all scheduled/periodic background work: dispatch of queued work items (`WorkItemDispatchLoop` calls `POST /api/work-items/{id}/dispatch`, and the Pipeline API creates the K8s Job), orphaned label recovery, housekeeping, work-item metrics polling, and periodic maintenance sweeps. No direct Postgres connection — all persistence goes through the Pipeline API. Leader-elected via `caa-{release}-scheduler-lock` Lease.
- **Agent Host** (`CodingAgent.Agent`) — Ephemeral K8s Job pod. Connects to the Pipeline API hub using `AGENT_API_KEY` as a Bearer token. Picks up assignments via `GET /api/work-items/{id}/assignment`, reports progress and terminal status via hub methods and `POST /api/work-items/{id}/status`. Two execution modes: _work-item pods_ (started with `--mode=workitem --work-item-id=<guid>`) and _chat pods_ (started with `--mode=chat`). Both flags are required for work-item mode; `--mode` alone is sufficient for chat mode.

Supporting libraries (shared, not deployed independently):

- **Web.Client** (`CodingAgent.Web.Client`) — The pages, layout, UI services and the typed `/api/ui` and UI hub clients. It runs in the browser as WebAssembly (spec 052) and references Contracts and nothing of ASP.NET Core that needs a server (architecture tests in `LayerBoundaryTests.WebHost.cs` keep it that way). The web host adds the server-only parts: sign-in, token minting, forwarding, `App.razor`, `Login`.

- **Orchestration** (`CodingAgent.Orchestration`) — Dispatch logic, agent registry, run lifecycle, telemetry. Linked into the Pipeline API and the Scheduler. References `Infrastructure.Providers` directly; does not reference `Infrastructure.Persistence`.
- **Infrastructure.Persistence** (`CodingAgent.Infrastructure.Persistence`) — EF Core context, database migrations, config store. Directly referenced by `CodingAgent.Api` only. The Scheduler and the web host have no direct or transitive reference to Persistence.
- **Infrastructure.Providers** (`CodingAgent.Infrastructure.Providers`) — Provider implementations (GitHub, GitLab, filesystem), token vending. Linked into the Pipeline API, Agent, Scheduler, Job Controller, and Orchestration.
- **Pipeline** (`CodingAgent.Pipeline`) — Core pipeline model, step execution, `PipelineLoopService`, `HousekeepingService`, `DispatchScheduler`, interfaces, constants. Linked into the Scheduler (which registers and runs these services), the Pipeline API and the Agent.
- **Hub** (`CodingAgent.AgentGateway`) — Full hub implementation: `AgentHub` (split across partial classes) and the web's `UiHub`, authentication handlers (`AgentApiKeyAuthHandler`), chat pod dispatch and session management (`ChatJobDispatcher` — dispatch and lifecycle, `ChatSessionWatcher` — per-session idle-kill and watcher loop, `ChatHeartbeatTracker` — Redis cross-replica heartbeat storage), job lifecycle services (`AgentJobLifecycleService`, `AgentOrphanRecoveryService`, `AgentTokenRefreshService`), `AgentHubFacade`, and DI wiring. Linked into the Pipeline API.

### Agent API Keys

The Scheduler, the Job Controller and the agents authenticate to the Pipeline API with API keys; agents use HMAC-derived keys. The web host has none. Set a shared master secret:

```bash
echo "AGENT_API_KEY=$(openssl rand -hex 32)" > .env
```

The dispatcher derives each agent Job's own key, `HMAC-SHA256(master key, job name)`, and hands it to the pod through a per-Job Secret (`caa-key-{job name}`); the job name is the agent's `AGENT_ID`, and agent pods never receive the master key. A key is valid only for its own agent ID, so one pod cannot act as another pod or as the operator. A single key cannot be revoked: after a leak, rotate the master key.

### Agent Secret

The Secret `<release>-coding-agent-automation` holds the master key (`agent-api-key`) and the optional values `secrets.claudeOauthToken`, `secrets.claudeApiKey`, `secrets.opencodeConfigContent` and `secrets.otelHeaders`. When neither `secrets.agentApiKey` nor `existingSecret` is set, the secret-init hook manages it:

- The hook generates `agent-api-key` once and never changes it.
- Every install, upgrade and Argo CD sync writes each of the four values that is set in Helm into the Secret and replaces what is there. An empty value leaves the key in the Secret as it is, so a key you patched in by hand stays. `helm rollback` does not run the hook.
- To remove a credential, empty the Helm value and delete the key, for example `kubectl patch secret <release>-coding-agent-automation -n <ns> --type json -p '[{"op":"remove","path":"/data/claude-oauth-token"}]'`.
- To set `secrets.agentApiKey` later, set it to the generated key ([Bootstrap](bootstrap.md) shows how to read it). With another key, the running pods keep the old one until you restart them. From then on the chart renders the Secret, and Helm takes over the existing one. The chart always writes `secrets.otelHeaders`, so put a value that you patched in by hand into your Helm values first. If the upgrade that brings this chart version also sets the key, Helm stops with `invalid ownership metadata`: run that upgrade with `--take-ownership` (Helm 3.17 or later).
- Agent pods read the values when they start: the next run or chat uses a new one, running pods keep the old one. The web, API, Job Controller and Scheduler pods use only the `secrets.otelHeaders` value, and a change of it does not restart them: run `kubectl rollout restart deployment -n <ns> -l app.kubernetes.io/name=coding-agent-automation,app.kubernetes.io/instance=<release>`.
- A credential that was paused because its login was rejected stays paused until someone resumes it (see [Agent Routing — Credentials and Pauses](agent-routing.md#credentials-and-pauses)).

### User Token Secret

The web host signs short-lived user tokens that the Pipeline API checks on its UI surface (`/api/ui/**`, see [Authentication](authentication.md)). The key comes from the `<release>-coding-agent-automation-web-user-token` Secret, key `signing-key`, mounted as `UserToken__SigningKey` into the web and API pods only. The Secret also holds `data-protection-key`, mounted as `DataProtection__Key` into the web pods only: the one key that encrypts the login cookie and antiforgery tokens on every web replica. The web host keeps no key ring in Redis or on disk.

- The secret-init hook creates the Secret once, with random keys, and keeps it across upgrades.
- To bring your own, set `userToken.existingSecret` to a Secret with both keys (each at least 32 characters).
- To rotate, delete the Secret and run `helm upgrade`; restart the web and API pods if they are not restarted by the upgrade. Users sign in again.
- The web and API hosts refuse to start when `UserToken__SigningKey` is missing or shorter than 32 characters; the web host also refuses without a `DataProtection__Key` of at least 32 characters. For local `dotnet run`, set `UserToken__SigningKey` to the same value for both hosts, and `DataProtection__Key` for the web host.
- Upgrading to this version signs every user out once: sessions encrypted with the former Redis key ring are no longer accepted.

### Token Vending

The Pipeline API generates short-lived GitHub installation tokens for agents on demand. GitHub App private keys are kept by the Pipeline API and read by the Scheduler, which needs them to poll the trackers; agents never receive them, only time-limited tokens for API calls.

Each token holds only what its run does with the repository. The API picks the scope from the run type of the stored work item, when the agent claims it and on every refresh, never from what the agent asks for:

| Run | Repository token | CI token |
|---|---|---|
| Implementation (rework included): pushes its branch, opens and updates its pull request | `contents: write`, `pull_requests: write`, `actions: read` | `contents: read`, `actions: read` |
| PR review: posts its review | `contents: read`, `pull_requests: write` | `contents: read` |
| PR rework: pushes commits to the pull request's branch | `contents: write`, `pull_requests: write`, `actions: read` | `contents: read`, `actions: read` |
| Decomposition, triage: clone only | `contents: read` | `contents: read` |
| Brain consolidation: works on the brain only | — | — |
| Refactoring scan: clones and creates its issues | `contents: read`, `issues: write` | — |

A refactoring scan creates its issues with a second token, for the issue tracker of its template, which can be another repository than the code: `contents: read`, `issues: write`. A run's brain keeps `contents: write`, `pull_requests: write` and `actions: read` unless the brain is read-only (then `contents: read`). The other repositories a run only clones get `contents: read`. A run whose type the API cannot tell gets `contents: read`. The GitHub App installation still needs the widest of these permissions. GitLab and personal access tokens cannot be narrowed: the agent gets the stored token.

### Per-Process Environment Variables

Secrets injected for a pipeline run (the project's and the repository's) are scoped to the **setup step processes and the child agent process**. They are set on `ProcessStartInfo.Environment` before each of these processes launches and do not affect the agent host process, any other running agent, or any other process the host starts. This means there is no risk of secret leakage between concurrent runs or into the agent host's own environment. On OpenCode routes the secrets go to the OpenCode server process, which the worker starts once per pod with the run's secrets; OpenCode chats get none.

---

## Helm Chart (Kubernetes)

For Kubernetes deployments, a Helm chart is provided at `helm/coding-agent-automation/`.

### Prerequisites

- kubectl ≥ 1.25
- Helm ≥ 3.12
- A running PostgreSQL instance accessible from the cluster
- Redis, unless the Pipeline API runs with one replica (the web UI never needs Redis)

### Install

> **Upgrading to the release with epic reviews:** a decomposition now ends with `agent:state:epic` instead of `agent:state:done`, and the finished epic is reviewed once, which starts one agent run. Epics that were decomposed earlier keep `agent:state:done`; replace it with `agent:state:epic` to have one reviewed. The label `agent:epic-check` is not used any more; delete it where it exists.

> **Upgrading to the release with PR rework:** the label `agent:rework` is new. Added to a pull request, it has an agent make the changes that the comments ask for (see [PR Rework](pr-review.md#pr-rework)). The pipeline loop creates it in the code repository of each template with `ImplementationEnabled`. Create it there by hand only if the loop does not run or its token may not create labels.

> **Upgrading to the release with `agent:state:*` labels:** the labels the pipeline sets have new names, and the former names are not recognized any more. Before the upgrade, pause the loop and wait until no run is queued or active. Then rename the labels in every issue tracker and code repository, so that issues and pull requests keep them: `agent:in-progress`, `agent:done`, `agent:error`, `agent:needs-refinement`, `agent:wont-do` and `agent:cancelled` get the prefix `agent:state:`, and `agent:epic-review` becomes `agent:state:review`. Where `agent:triage-review` exists, set `agent:state:review` on its open issues and delete it. Upgrade, then resume the loop. It creates the labels that are missing. A rollback needs the former names back.

> **Upgrading to the release with project connections (Spec 062):** every connection stays global, and the pipeline works as before. Check four things:
>
> - **The review of a shared brain runs without a project.** It uses the global settings and the global Consolidation route, and gets no MCP servers, steering or secrets of a project. Without a global Consolidation row (or default route) it waits. When only one project uses a brain, give the brain to that project (Settings → Connections → Repositories → Scope) to keep the project's MCP servers, steering, secrets, time limit and route. The Default project cannot own a brain this way: set MCP servers in the agent profile and the time limit in the global settings.
> - **Every project admin can select every global brain** from the first minute. Give a brain that not every team may read to its project, before or right after the upgrade.
> - **List self-hosted servers** that teams may use in `connections.allowedServers`.
> - **Before you go back to the previous release**, set `autoBrainConsolidationAfterRuns` to 0. The old release reviews a shared brain with the first project's tools again, and cannot run a review that belongs to no project. It keeps the stored owners.

> **Upgrading to the release with fallback routes (Spec 061):**
> - **Switches.** Settings → Agents → Routing has two switches. **Light models** starts on when any global or repository row has a light model or light effort, else off; **Fallback routes** starts off. No work runs on a fallback until an admin gives a row a fallback and switches Fallback routes on.
> - **OpenCode credentials per backend.** OpenCode now has one credential per backend, `opencode:<backend>`, the part of the route's model before the first `/`, shown as "OpenCode · \<backend>". A stored `opencode` pause applies only to OpenCode routes with a blank or `auto` model, or one without a backend prefix, so if OpenCode was paused before the upgrade, pause the backends in use by hand or resume it.
> - **Model lists per credential.** Model lists are now stored per credential, not per tool: the Claude Code list becomes the Claude subscription's; press **Update models** for the Claude API key, whose list is empty until then. The endpoint is now `POST /api/ui/settings/models/{credential}/update`.
> - **From v0.4.16:** that release already has the database migration, the stored switches, the dispatch to the fallback, the switch inside a run, the OpenCode credentials per backend, the model lists per credential and `POST /api/ui/settings/models/{credential}/update`. The switches on the Routing page, the API key's own list and the Run page line are new. v0.4.16 used light models whatever its stored switch said: if you use them, check that **Light models** is on.
> - **While replicas roll:** an old agent ignores the fallback and ends a refused run as before, which is queued again; a new agent with an old API gets no fallback; open browser tabs must reload.
>
> No chart change is needed; the migration `AddWorkItemFallbackCredential` adds one nullable column to `WorkItems`.

> **Upgrading to the release that writes changed agent credentials:** on an install without `secrets.agentApiKey` and `existingSecret`, the upgrade writes the non-empty `secrets.claudeOauthToken`, `secrets.claudeApiKey`, `secrets.opencodeConfigContent` and `secrets.otelHeaders` from your values into the agent Secret. Earlier releases ignored them after the first install. If you patched a newer value into the Secret by hand, update or empty the Helm value before you upgrade, or the old value comes back. See [Agent Secret](#agent-secret).

> **Upgrading to the release that limits the readiness drain:** the render fails when `web.env.readinessDrainDelaySeconds` or `api.env.readinessDrainDelaySeconds` is above 35. Lower the value before you upgrade; a longer wait was cut off before, too. `api.env.readinessDrainDelaySeconds: 0` now turns the wait off instead of setting 15 seconds.

> **Upgrading to the release without `database.migrateOnStartup`:** the Pipeline API now always applies pending migrations when it starts. If your values set it to `false`, the render fails until you remove it.

> **Upgrading to the release with notifications (Spec 059):** nothing is sent until a destination exists. Global destinations are Helm values (`notifications.destinations`, each with a Secret that holds the webhook URL; see [Key values.yaml Settings](#key-valuesyaml-settings)); project admins add their own on the project page → Notifications. Set `web.publicUrl` to the cockpit's public address so messages link to the run, the triage and the credentials page; without it they link only to the issue and the pull request. With a destination set, the API pods connect out to `discord.com` or `*.api.powerplatform.com`: allow that where egress from the API pods is restricted. Config exports now carry the global template overrides (`notificationTemplates`) and the project destinations with their webhook URLs, so keep exports private; an older bundle imports with the built-in templates. While replicas roll, a change recorded by an old API replica sends nothing. No database migration: the last delivery of each destination is one row in the existing key-value store. See [Notifications](notifications.md).

> **Upgrading to the release with credential pauses (Spec 056):**
> - **Claude auth mode.** `auto` is gone. At startup every Claude Code profile with `auto` (or no or an unknown mode) is set to `subscription` and the change is logged (`Claude auth mode conversion`). Check that the agent Secret has `claude-oauth-token` (`secrets.claudeOauthToken`), or switch the profile to `apiKey` in Settings → Agents → Profiles. A deployment that ran `auto` with only an API key pauses the "Claude subscription" credential on the first Claude run instead of using the key; switch those profiles to `apiKey`. A config import converts the same way.
> - **No enabled flag.** Agent profiles have no Enabled switch any more; a disabled profile is enabled again by the upgrade (routes may name it). To stop work on a tool, pause its credential.
> - **Routing at dispatch.** The route is resolved when queued work is dispatched, not when it is created: a routing change applies to queued work at its next dispatch, and work is never refused for having no route — it waits, with the reason on the Work page. `POST /api/work-items` no longer answers `422`.
> - **Credential pauses.** When an agent reports a used-up quota or a rejected login, the credential is paused, the run ends without a draft PR and the work is queued again. Global operators pause and resume credentials from the banner on Work and Fleet or the Credentials card on Fleet, and global admins also in Settings → Agents → Credentials. A full Kiro PVC pool now makes only Kiro work wait instead of ending the Scheduler's dispatch cycle.
> - **While replicas roll** (minutes): an old Scheduler stops all not-yet-routed work for a cycle on the first new-style hold and fails to read the run history while it contains a requeued run; an old API replica can still answer `422` and dispatch held work without a pause check; an open browser tab of the old web app shows every profile as disabled until it reloads (the new-version banner offers the reload). Old agents send no provider failure, so their runs fail as before.
>
> No chart change is needed; the migration `AddWorkItemHolds` adds four nullable columns to `WorkItems`.

> **Upgrading to the release with CI re-run on unchanged code:** A CI failure on code that is really broken now starts its fix one CI cycle later, because CI is re-run once first.

> **Upgrading to the release with model lists (Spec 058):** route models are picked from a stored list per tool, filled by **Update models** under Settings → Agents → Routing → Model lists. The lists start empty, so press Update models once per tool after the upgrade. The built-in Claude Code model list is gone: until the first update, a Claude row offers `auto`, the models the routes already name and Custom…. The former Fetch Models list was never stored, so there is nothing to migrate. `GET /api/ui/settings/models` is replaced by `POST /api/ui/settings/models/{tool}/update`. A Kiro update now waits for a free credential PVC instead of sharing one, and fails at once when all are in use; the wait for any fetch pod is capped at 200 s. Claude Code and OpenCode fetch pods now receive their tool's credentials (the same Secret keys their runs get). No chart change and no migration are needed.

> **Upgrading to the release with agent capacity limits (Spec 057):** chats now count toward `jobTemplates[].maxConcurrent`: an open chat takes a slot that pipeline work had before, and a template at its limit refuses a new chat. A change to `jobTemplates` now restarts the API and the Job Controller. Settings → Agents → Capacity can set lower limits, per job template and for all agents, without a restart; every UI limit is empty after the upgrade. The alerts `WorkItemsPendingTooLong` and `DispatchLatencyHigh` fire more often when limits hold work longer. Running agents are counted per namespace: two releases in one namespace count each other's agents. No chart change is needed. See [Agent Capacity Limits](#agent-capacity-limits).

> **Upgrading to the release that writes the brain inbox by API:** a brain repository on GitLab needs an access token with the `api` scope, because each run's inbox file is written through GitLab's API. With `write_repository` alone the run still completes, but its inbox file is not written, and the run reports a failed brain push. GitHub needs no change.

> **Upgrading to the release with a read-only agent app:** in the agent images `/app` is now owned by root, and only `/app/workspaces` is writable by the agent user. A custom image built on these that writes under `/app` at runtime must write under `/app/workspaces` instead. Nothing changes for the standard images.

> **Upgrading to the release with verified issue authors:** work items queued before the upgrade keep working. An agent image newer than the API works, but reads every issue as written by someone outside the repository until the API is upgraded too, so upgrade the API first or together. Reading or listing issues can take one extra provider API call per author whose association does not settle it, so a listing with many outside authors can cost one call per author each time.

> **Upgrading to the release with verified pull request authors:** a review queued before the upgrade reads its PR's author as outside the repository until it runs again. Listing and reading pull requests can take one extra provider API call per author whose association does not settle it.

> **Upgrading to the release with the light tier:** nothing changes until a route sets a light model or effort. Don't set one until every API pod runs the new release: a save that an old pod serves drops it. Open browser tabs must reload.

> **Upgrading to the release with agent routing (Spec 053):** take a config export first (Settings → System → Import / Export); there is no way back for the data move. Before you upgrade, check that every `jobTemplates[]` entry in your values has a `providerType`: the tool now comes from the job template, so the move disables each profile on a template without one, and work routed to it is refused. On its first start the API moves the configuration once: agent profiles keep their IDs and lose their match labels and priority, each profile takes the tool settings of its agent provider config, today's routes are written down as global and repository routing rows, the agent provider configs are deleted, and repository labels that only named an agent tool are dropped. Afterwards check the move's summary line in the API log and Settings → Agents → Routing. Repositories that had no matching profile now run on the default route, and a warning names each of them. While old and new pods overlap, dispatches and claims can fail for a few minutes: agents retry their claim on another replica, and the Scheduler dispatches again once it runs the new release. Don't save a repository's page until every API pod runs the new release: a save that an old pod serves drops the repository's routing rows, and its work falls back to the global rows. Open browser tabs must reload. No chart change is needed, unless a `jobTemplates[]` entry lacks its `providerType`. See [Agent Routing](agent-routing.md).

> **Upgrading to the release with the WebAssembly UI (Spec 052):** the upgrade is a hard cut. The UI may be unavailable briefly while the web pods roll out, and every open tab reloads once; the pipeline keeps running. Sticky-session annotations are now optional and can stay. With Traefik, no values change is needed. With ingress-nginx, the UI's long calls now pass through the ingress: chat launch (up to 2 minutes), triage, browse, dispatch and provider calls, and config import. Add `nginx.ingress.kubernetes.io/proxy-read-timeout: "300"` and `nginx.ingress.kubernetes.io/proxy-body-size: "16m"` to `web.ingress.annotations`; the defaults are 60 seconds and 1 MB.

> **Upgrading to the release with sign-in (Spec 049):** every page of the web UI now requires a signed-in user. Serve the UI at the root of its own host (`web.ingress`, or `kubectl port-forward` for the local admin) before you upgrade; path-prefix proxies such as the Rancher service proxy stop working. Read the generated admin password as shown in [Authentication](authentication.md#local-admin-password), then configure OIDC and role bindings.

> **Upgrading from v0.4.8 or older:** releases after v0.4.10 replace the database migrations with one baseline. Upgrade to v0.4.9 or v0.4.10 first so the Pipeline API applies the original migrations; a database that stopped before them makes the newer API refuse to start, with a message that says so.

```bash
# 1. Install the chart
helm install coding-agent ./helm/coding-agent-automation \
  --set secrets.agentApiKey="$(openssl rand -hex 32)" \
  --set database.host=<postgres-host> \
  --set database.auth.existingSecret=<k8s-secret-name> \
  --set signalr.redis.connectionString=<redis-host>:6379 \
  --set 'agentNetworkPolicy.clusterCidrs={<pod-cidr>,<service-cidr>}'
```

The Pipeline API and the web UI default to two replicas each. Several API replicas need Redis; the web UI does not. For an install without Redis, set `api.replicas=1` instead of `signalr.redis.connectionString`.

> **Docker build args:** All service images (`api.Dockerfile`, `web.Dockerfile`, `jobcontroller.Dockerfile`, `scheduler.Dockerfile`) accept a `BUILD_COMMIT_SHA` build arg at image build time. This arg is exposed as the `SERVICE_VERSION` runtime environment variable and is reported in `build-info.json` inside the container for version identification. Pass it via `--build-arg BUILD_COMMIT_SHA=$(git rev-parse HEAD)` in CI. Omitting it defaults to `"local"` (safe for dev builds). The web image also accepts BUILD_VERSION (CI passes the output of git describe --tags), shown as the version in the sidebar footer and on the About page; it defaults to "local".

### Verify Images

CI signs every image it pushes to `docker.io/chemsorly/coding-agent` with [cosign](https://github.com/sigstore/cosign) keyless signing: the multi-arch manifest list behind each `-<sha7>`, `-latest` and `-<version>` tag, its platform manifests, and the per-arch `-<sha7>-<run id>-amd64`/`-arm64` tags that CI builds the list from. Pushes from `main` and from `vX.Y.Z` release tags are signed; pull requests do not push and are not signed. The manifest list is signed on its immutable `-<sha7>` tag before `-latest` and `-<version>` are moved to it, so those tags never point at an unsigned image. Only pushes to `main` move `-latest`; a release tag pushes `-<version>`. The per-arch tags without a commit (for example `coding-agent-web-amd64`) are no longer updated. There is no signing key: the certificate is issued by Sigstore's Fulcio for the CI workflow's GitHub OIDC identity, and every signature is recorded in the public Rekor transparency log.

Verify an image before you deploy it (cosign v3 or later):

```bash
cosign verify \
  --certificate-identity-regexp '^https://github\.com/Chemsorly/coding-agent-automation/\.github/workflows/ci\.yml@refs/(heads/main|tags/v[0-9]+\.[0-9]+\.[0-9]+)$' \
  --certificate-oidc-issuer https://token.actions.githubusercontent.com \
  --certificate-github-workflow-repository Chemsorly/coding-agent-automation \
  docker.io/chemsorly/coding-agent:coding-agent-web-latest
```

A tag is resolved to its digest at verification time, so verifying a mutable tag such as `-latest` checks the image the tag points at now. Signatures are stored as cosign v3 Sigstore bundles attached to the image digest as OCI 1.1 referrers, not as extra tags; cosign v2 without `--new-bundle-format` reports no signatures. The chart does not enforce signatures at admission. If you add a policy engine (for example Kyverno `verifyImages` or the Sigstore policy-controller), use the identity above and first confirm that your version verifies Sigstore bundles stored as OCI referrers.

### Architecture

The chart deploys:
- **1 Web Deployment** — `CodingAgent.Web`, the BFF that serves the WebAssembly UI. Forwards the UI's calls to the API as the signed-in user; no database connection, no agent API key and no service-account token.
- **1 Pipeline API Deployment** — `CodingAgent.Api`. Authoritative database owner, agent hub, and config/run-history server.
- **1 Job Controller Deployment** — `CodingAgent.JobController`. Runs reconciliation of agent Jobs. Leader-elected.
- **1 Scheduler Deployment** — `CodingAgent.Scheduler`. Owns all periodic background work (orphaned label recovery, housekeeping, metrics polling). No direct Postgres connection. Leader-elected.
- **No persistent agent Deployments** — All agents are ephemeral K8s Jobs that the Pipeline API creates on demand.

### Key values.yaml Settings

| Path | Description |
|------|-------------|
| `web.image`, `api.image`, `jobController.image`, `scheduler.image` | `repository` and `tag` of each service image. `tag` is empty by default: a released chart then runs the images of its own version (for example `coding-agent-api-0.4.16`), and the chart in the repository runs `-latest`. A tag you set is used as it is. `-latest` moves with every merge to `main`, and a node that already has it does not pull it again while `image.pullPolicy` is `IfNotPresent` (the default). |
| `web.replicas` | Number of web replicas (default: `2`). Sticky sessions are optional: any replica serves the browser's next request. Login sessions work on every replica through the shared `data-protection-key`; the web host needs no Redis. |
| `web.service.annotations` | Annotations on the web Service, for example Traefik's sticky-session annotations (optional). See [Authentication](authentication.md#exposing-the-ui). |
| `web.ingress.annotations` | Annotations on the web Ingress. With ingress-nginx, set `nginx.ingress.kubernetes.io/proxy-read-timeout: "300"` and `nginx.ingress.kubernetes.io/proxy-body-size: "16m"` for the UI's long calls and the config import. See [Authentication](authentication.md#exposing-the-ui). |
| `web.ingress.httpsRedirect` | With a `tls` section on the Ingress, redirect clients that reached it over plain HTTP to HTTPS (default: `true`). Set `false` when TLS ends in front of the ingress. See [Authentication](authentication.md#exposing-the-ui). |
| `api.replicas` | Number of Pipeline API replicas (default: `2`). Values > 1 require `signalr.redis.connectionString` to be set — the chart fails at render time otherwise, since without Redis in-memory state cannot be shared across replicas. |
| `web.affinity`, `api.affinity`, `jobController.affinity`, `scheduler.affinity` | Pod affinity of each Deployment (default: `{}`). Empty means that several replicas prefer different nodes (soft anti-affinity); a value replaces that rule. |
| `jobTemplates[]` | List of K8s Job templates defining pod specs per label set. Each entry controls which image, resources, securityContext, initContainers, `affinity`, and `maxConcurrent` to use when dispatching work-item pods. `maxConcurrent` is the infrastructure ceiling for the template's agent pods, chats included (0 or no value = no limit). See [Agent Capacity Limits](#agent-capacity-limits). |
| `secrets.agentApiKey` | HMAC master key for agent auth |
| `secrets.statusApiKey` | Read-only key for `GET /status/summary` (external dashboards); at least 32 characters; leave empty (default) to disable the endpoint. Needs `secrets.agentApiKey` to be set too, or the render fails; with `existingSecret`, put the key into that Secret as `status-api-key` instead. |
| `userToken.existingSecret` | Existing Secret with `signing-key` and `data-protection-key` (default: empty — the secret-init hook creates `<release>-coding-agent-automation-web-user-token`). See [User Token Secret](#user-token-secret). |
| `secrets.otelHeaders` | OTLP auth headers See [Agent Secret](#agent-secret). |
| `secrets.opencodeConfigContent` | OpenCode config JSON for opencode agents (Secret key `opencode-config-content`; passed to the pod as `OPENCODE_CONFIG_CONTENT`, which the image's entrypoint writes to `~/.config/opencode/opencode.json`). The image runs OpenCode 2, which accepts the v1 shape as well as its native one. The models it defines under `provider.<id>.models` are what OpenCode route rows offer after Update models ([Model Lists](agent-routing.md#model-lists)). See [Agent Secret](#agent-secret). |
| `secrets.claudeApiKey` | Anthropic API key for claude agents (Secret key `claude-api-key`; optional) See [Agent Secret](#agent-secret). |
| `secrets.claudeOauthToken` | Subscription token from `claude setup-token` for claude agents (Secret key `claude-oauth-token`; optional, one-year lifetime) See [Agent Secret](#agent-secret). |
| `secrets.annotations` | Extra annotations on the agent Secret the chart renders when `secrets.agentApiKey` is set (default: `{}`). `helm.sh/resource-policy: keep` is always set; Argo CD ignores it, so an Argo CD install that may later drop `agentApiKey` can add `argocd.argoproj.io/sync-options: Prune=false` here, or the prune deletes the Secret with its manually added keys. The Secret the secret-init hook creates and an `existingSecret` do not get them. |
| `existingSecret` | Use a pre-existing K8s Secret instead of chart-managed one. Optional keys `opencode-config-content`, `claude-api-key`, `claude-oauth-token` and `status-api-key` are read from it too (e.g. synced by external-secrets). |
| `auth.admin.enabled` / `auth.admin.existingSecret` | Local `admin` login (default: enabled). The admin password comes from `<release>-coding-agent-automation-admin`, generated by the secret-init hook, or from an existing Secret. See [Authentication](authentication.md). |
| `auth.oidc.*` | The OIDC identity provider: `enabled`, `name`, `issuer`, `clientId`, `clientSecret.existingSecret`/`key`, `scopes`, `usernameClaim`, `groupsClaim`. See [Authentication](authentication.md). |
| `auth.mcp.enabled` | Read-only MCP server at `<web.publicUrl>/mcp` for people's own coding agents (default: `false`). Needs `auth.oidc` and `web.publicUrl`, or the render fails, and a public client at the identity provider. See [Authentication](authentication.md#mcp-server). |
| `auth.rbac.defaultRole` / `auth.rbac.bindings` | Roles (`readonly`, `operator`, `admin`) bound to OIDC groups or users, globally or per project. See [Authentication](authentication.md#roles). |
| `auth.sessionDuration` / `auth.loginRateLimitPerMinute` | Session lifetime (default `12h`) and admin login attempts per client IP per minute (default `5`). |
| `otel.endpoint` | OTLP collector endpoint |
| `otel.webServiceName` | `OTEL_SERVICE_NAME` for the web service (default: `coding-agent-web`). Every process reads `OTEL_SERVICE_NAME` at startup, with the fallbacks `coding-agent-web`, `coding-agent-api`, `coding-agent-jobcontroller` and `coding-agent-scheduler`. |
| `otel.apiServiceName` | `OTEL_SERVICE_NAME` for the Pipeline API process (default: `coding-agent-api`). Separates API spans and metrics from the Blazor web process in Tempo and Prometheus. ⚠️ If upgrading from a release where this defaulted to `coding-agent-web`, update any Grafana dashboards or alerts that filter on `service.name="coding-agent-web"` for API traffic. |
| `web.env.faroCollectorUrl` | Grafana Faro collector URL for frontend RUM monitoring. Leave empty to disable (default: `""`). See [Faro configuration](configuration.md#frontend-observability-grafana-faro) for details. |
| `web.env.basePath` | Base path for the Blazor web UI, injected as the `<base href>` in the HTML shell (default: `"./"`, the app root). With the default or another relative value, the web host renders a relative base that climbs from the requested route back to the app root (`./` on `/overview`, `../` on `/runs/{id}`), so directly loaded nested routes find their assets both at a root-path deployment and behind a reverse proxy that strips its prefix (e.g., Rancher's service proxy). An absolute path (e.g., Rancher: `"/k8s/clusters/c-xxxxx/proxy/"`) pins the base and is used as is; a trailing `/` is appended if missing. **Not supported together with sign-in (Spec 049):** login redirects need the UI at the root of its host; use an Ingress instead. |
| `web.publicUrl` | Public address of the cockpit with its base path, e.g. `https://caa.example.com` (default: empty). Notifications use it for links to the run, the triage and the credentials page; empty means messages link only to the issue and the pull request. Must start with `http://` or `https://`, or the render fails. Passed to the API pods as `WebUI__PublicUrl`. The MCP server (`auth.mcp`) derives its address from it and then needs it to be `https` without a path. |
| `database.host` | PostgreSQL hostname (required) |
| `database.port` | PostgreSQL port (default: `5432`) |
| `database.auth.existingSecret` | K8s Secret containing database credentials (keys: `POSTGRES_USER`, `POSTGRES_PASSWORD`, `POSTGRES_DB`) |
| `database.sslMode` | Npgsql SSL mode: `Disable`, `Prefer`, `Require`, `VerifyCA`, `VerifyFull`. Defaults to `Require` in production if not set. Use `Disable` for in-cluster Postgres without TLS. |
| `workDistribution.dispatch.rateLimitPerSecond` | Max dispatches per second (default: `10`) |
| `workDistribution.dispatch.chatJobMaxDurationSeconds` | Max lifetime (seconds) of a **chat session** K8s Job pod (default: `7200`). Sets `activeDeadlineSeconds` on chat pods only. Work-item agent jobs and consolidation jobs derive their deadline from `PipelineConfiguration.AgentTimeout` (per-project overridable, default 30 min). |
| `workDistribution.dispatch.chatPodConnectTimeoutSeconds` | Max seconds to wait for a chat pod to connect to the hub after Job creation (default: `120`). Chats only; work items without a Job are failed after a fixed 120 seconds. |
| `workDistribution.dispatch.chatTerminationGracePeriodSeconds` | `terminationGracePeriodSeconds` on chat pod spec (default: `120`). |
| `workDistribution.dispatch.chatIdleTimeoutSeconds` | Seconds a chat pod may remain idle (no client keepalive) before automatic termination (default: `90`). Minimum: `10`. |
| `workDistribution.reconciliation.staleRetentionDays` | Days the Pipeline API keeps terminal work items (`Succeeded`, `Failed`, `Cancelled`) before the hourly retention sweep deletes them (default: `7`). Passed to the API as `WorkDistribution__Reconciliation__StaleRetentionDays`. |
| `workDistribution.reconciliation.pipelineRunRetentionDays` | Days the Pipeline API keeps completed pipeline runs (including consolidation run history) before the hourly retention sweep deletes them (default: `30`). `0` keeps every run. Passed to the API as `WorkDistribution__Reconciliation__PipelineRunRetentionDays`. |
| `workDistribution.maxConcurrentAgents` | Infrastructure ceiling for all agent pods together: pipeline runs, consolidation, triage and chats (default: `0` = no limit). Passed to the API as `WorkDistribution__MaxConcurrentAgents`. Settings → Agents → Capacity can set a lower limit, never a higher one. See [Agent Capacity Limits](#agent-capacity-limits). |
| `credentialPools.kiro` | List of PVC names for Kiro agent credential data. PVCs **must** use `ReadWriteOnce` or `ReadWriteOncePod` to prevent concurrent access from multiple agent Jobs. The pipeline API claims one PVC per dispatched Job. |
| `signalr.redis.enabled` | Documents intent to enable Redis backplane (default: `false`). Note: the Helm templates only check `signalr.redis.connectionString` — setting `enabled: true` without a non-empty `connectionString` has no effect. To activate the backplane, set `signalr.redis.connectionString` to a non-empty value. |
| `signalr.redis.connectionString` | Redis connection string (deploy Redis independently) |
| `connections.allowedServers` | Servers project admins may connect to besides `api.github.com` and `gitlab.com`, as a list of `host` or `host:port` (default: `[]`). An entry with a scheme or a path fails the render. Passed to the API as `Connections__AllowedServers__<n>`. See [Configuration — Allowed Servers](configuration.md#allowed-servers). |
| `agentNetworkPolicy.enabled` | Default-deny NetworkPolicy for agent pods (default: `true`). See [Agent network policy](#agent-network-policy). |
| `agentNetworkPolicy.clusterCidrs` | Required while enabled: the cluster's pod and service CIDRs, IPv4 and IPv6 in one list. The render fails without it. |
| `agentNetworkPolicy.dnsSelector` | Egress peer for cluster DNS (default: namespace `kube-system`, label `k8s-app: kube-dns`). |
| `agentNetworkPolicy.otel` | Optional `{namespace, port}` overriding what `otel.endpoint` says. |
| `agentNetworkPolicy.extraEgress` | Extra egress rules, used as written, for destinations inside the cluster. |
| `monitoring.prometheusRules.enabled` | Create PrometheusRule resources for alerting (requires Prometheus Operator) |
| `notifications.destinations` | Global notification destinations (default: `[]`). Each entry: `name` (1–40 characters, `a-z`, `0-9`, `-`, unique), `type` (`teams` or `discord`), `existingSecret` and `secretKey` (default `url`) of the Secret that holds the webhook URL, and `events` (empty = all seven). The render fails on a bad name, a duplicate, an unknown type or event, or a missing `existingSecret`. Passed to the API pods only; a new URL in the same Secret needs a restart of the API Deployment. The API pods call the Discord and Teams hosts directly: the chart's NetworkPolicy covers agent pods only, so nothing in the chart restricts this. |

### Defining Agent Pod Templates

All agent pod specs are defined in `jobTemplates[]`. Each entry produces a K8s Job spec rendered into a ConfigMap that the Pipeline API reads when it creates agent Jobs. `maxConcurrent` caps how many agent pods of that template run at once (see [Agent Capacity Limits](#agent-capacity-limits)):

```yaml
jobTemplates:
  - labels: "kiro,dotnet,dotnet10"
    image: "chemsorly/coding-agent:coding-agent-kiro-latest"
    providerType: kiro
    maxConcurrent: 3
    resources:
      requests:
        cpu: "100m"
        memory: "256Mi"
      limits:
        cpu: "4"
        memory: "8Gi"
    podSecurityContext:
      runAsUser: 1000
      runAsGroup: 1000
      fsGroup: 1000
    nodeSelector:
      kubernetes.io/hostname: k8s-worker-1
    initContainers:
      - name: fix-perms
        image: busybox:latest
        command: ["sh", "-c", "chown -R 1000:1000 /home/ubuntu/.local/share/kiro-cli"]
    tolerations:
      - key: agents
        operator: Exists
        effect: NoSchedule
```

Agent pods of all templates prefer a node without another agent pod (soft anti-affinity), and share a node when no other one fits. A template's `affinity` replaces this rule, for example to allow at most one agent per node:

```yaml
    affinity:
      podAntiAffinity:
        requiredDuringSchedulingIgnoredDuringExecution:
          - topologyKey: kubernetes.io/hostname
            labelSelector:
              matchLabels:
                caa/agent-pod: "true"
```

With this example, an agent that finds no free node waits as a Pending pod while its run's time limit already counts, and a chat gives up after `chatPodConnectTimeoutSeconds`. Unless a cluster autoscaler adds nodes, set `workDistribution.maxConcurrentAgents` to at most the number of nodes agents can run on, so that work waits in the queue instead.

Each agent tool has one image with every tech stack (`coding-agent-kiro`, `coding-agent-opencode`, `coding-agent-claude`), so one job template per tool is enough; add another template of a tool only for different capacity or resources. Agent profiles name their job template, and the routing table names the profiles. A repository whose work should run on another template than the default route's needs its own routing rows (see [Agent Routing — Repository Rows](agent-routing.md#repository-rows)). See [Agent Routing — Agent Images](agent-routing.md#agent-images).

#### Agent Capacity Limits

Four optional limits cap how many agents run at once:

|  | Per job template | All agents |
|---|---|---|
| **Helm chart** (infrastructure ceiling) | `jobTemplates[].maxConcurrent` | `workDistribution.maxConcurrentAgents` |
| **UI** (the operator's limit) | Settings → Agents → Capacity | Settings → Agents → Capacity |

- The Helm values say what the infrastructure can carry, for example 4 Kiro credential PVCs → at most 4 Kiro pods. The UI values say how much of that the agents may use now.
- The lowest limit that is set applies. A UI value above the Helm value is saved, but Helm applies; the page shows "capped by the Helm chart at N". 0 or no value means no limit, in Helm and in the UI.
- Running agents are counted from the agent Jobs in the namespace (label `app.kubernetes.io/component=agent-job`) that have not ended: pipeline runs, consolidation, triage and chats. Model-fetch Jobs (`app.kubernetes.io/component=model-fetch`) are not counted and skip the limits, but the credential PVC a Kiro model-fetch Job mounts counts as held for every start.
- A run that succeeded keeps its slot until its pod has exited, usually a few seconds after the run ends, so the next agent finds that node free. The Job Controller deletes the Job of a pod that still runs 2 minutes later. A failed or cancelled run frees its slot at once, because its Job is deleted.
- Chats count toward every limit. A Helm limit refuses a new chat; a UI limit never does, it only holds pipeline work.
- Lowering a limit never stops a running agent; new agents wait until fewer run than the limit.
- When the all-agents limit is reached, the Scheduler ends its dispatch cycle; when a template limit is reached, it stops that template for the cycle. Held work stays Pending on the Work page.
- A UI change applies at the next dispatch on every API replica, without a restart. The API reads the Helm values at start. The API and Job Controller pods carry a `checksum/job-templates` annotation, so a change to `jobTemplates` restarts them; `maxConcurrentAgents` is an environment variable of the API, so a change to it restarts the API.
- Counting is per namespace. Job labels carry no release, so two releases in one namespace count each other's agents, as the PVC check does.

### Agent network policy

The chart renders one NetworkPolicy, `<release>-coding-agent-automation-agent`, for every pod labelled `caa/agent-pod: "true"`. It is on by default and uses only the vanilla `networking.k8s.io/v1` API. It is default deny, with this allow-list:

| Direction | Allowed |
|---|---|
| Ingress | Nothing. Agents dial out; nothing connects to them. |
| DNS | The peer in `agentNetworkPolicy.dnsSelector`, UDP and TCP 53 |
| Pipeline API | This release's API pods on `api.service.port`, while `api.enabled` |
| OpenTelemetry | The namespace and port read from `otel.endpoint`, or `agentNetworkPolicy.otel` |
| Outside the cluster | `0.0.0.0/0` and `::/0`, except `agentNetworkPolicy.clusterCidrs` |
| Anything else | `agentNetworkPolicy.extraEgress` |

**Finding the CIDRs.** `clusterCidrs` must list the pod and the service CIDR. The chart cannot discover them.

- k3s: `10.42.0.0/16` and `10.43.0.0/16`, unless the server sets `--cluster-cidr` or `--service-cidr`.
- kubeadm: `kubectl -n kube-system get configmap kubeadm-config -o yaml | grep -E 'podSubnet|serviceSubnet'`.
- Others: `kubectl cluster-info dump | grep -m 2 -E 'cluster-cidr|service-cluster-ip-range'`, or your provider's cluster settings.

List IPv4 and IPv6 ranges together; the chart sorts them by family. To also block node addresses or a cloud metadata address, add them to the list.

**OpenTelemetry.** `http://<service>.<namespace>[.svc[.<domain>]]:<port>` allows that namespace on that port, and a bare host means the release's namespace. An IP address, an external host or a URL with no port gives no rule, and `NOTES.txt` warns when an endpoint is set and no rule rendered. A policy port is a pod port, so when the collector's Service port differs from its pod port, set `agentNetworkPolicy.otel: {namespace: <namespace>, port: <pod port>}`.

**Limits.**

- It needs a CNI that enforces NetworkPolicy. Without one, the policy does nothing, with no signal.
- A wrong or incomplete `clusterCidrs` fails open, with no signal.
- Kubernetes leaves the order of policy evaluation and DNAT undefined. The DNS, API and OTel rules rely on evaluation after DNAT, which is how k3s behaves. A CNI that differs blocks agents at connect.
- Node addresses are not in the pod and service ranges. NodePort services, host-network pods, the kubelet and the Kubernetes API stay reachable unless you list them. The agent's service account has no token.
- Pods of Jobs created before the upgrade are not selected until they end.
- Two releases in one namespace select each other's agent pods; their rules add up, which is harmless.

A blocked connection leaves no signal of ours: it shows as an MCP or tool error in the run log. An in-cluster MCP server, or a Git or issue provider inside the cluster, needs `extraEgress`.

> **Upgrading:** `agentNetworkPolicy.clusterCidrs` is now required, and `helm upgrade` fails without it, with a message that points here. Set it, or set `agentNetworkPolicy.enabled: false` if your own policy isolates the agent pods. In-cluster destinations other than DNS, the API and the collector now need `extraEgress`.

### Leader Election Without Kubernetes

When the Kubernetes client is unavailable (e.g., local `dotnet run` without a kubeconfig), `LeaderElectionService` logs a warning and remains non-leader for the lifetime of the process, so a local Scheduler runs none of its leader-only services, the pipeline loop included. With a kubeconfig, the Scheduler takes its Lease in that cluster and runs them. Only a host without a registered `ILeaderElectionService` (the E2E test Scheduler) runs the loop without a leader gate.

> **Note on Redis and multi-replica API:** When Redis is configured (`signalr.redis.connectionString` is set), `AgentRegistryService` and `OrchestratorRunService` switch to distributed Redis-backed implementations (`DistributedAgentRegistryService` / `DistributedRunService`). This enables safe agent selection and run tracking across multiple API replicas. The in-process implementations are used only when Redis is absent (local dev or single-replica deployments).
>
> **Note:** Redis is not what prevents the PVC dispatch race. Every agent start, work-item dispatch and chat launch alike, takes one Postgres advisory lock, `dispatch-agents`, from the count of running agents to the creation of the Job, so two starts cannot claim the same PVC. A Kiro model-fetch Job takes its PVC under the same lock, from the PVCs no unfinished agent or model-fetch Job holds. An occasional `503` from a dispatch is transient: the work stays queued and is retried on the next cycle. See [Concurrency Model — PVC Dispatch Race in Multi-Replica Deployments](architecture/concurrency-model.md#pvc-dispatch-race-in-multi-replica-deployments) for details.

> **Note on Data Protection:** The web host uses ASP.NET Core Data Protection to encrypt the login cookie and antiforgery tokens. Its key ring is read-only and holds one key, built from `DataProtection__Key` (the `data-protection-key` of the [User Token Secret](#user-token-secret)). Every replica builds the same key, so a cookie issued by one replica is accepted by the others and after restarts. Nothing can add a key to the ring. The web host has no Redis connection and keeps no page state, so several web replicas need no sticky sessions. The sidebar's database and Redis indicators show the Pipeline API's view (`GET /api/ui/health`).

### Graceful Shutdown

The chart supports zero-downtime rolling updates:
- The web host and the Pipeline API stop accepting traffic before terminating: `web.env.readinessDrainDelaySeconds` and `api.env.readinessDrainDelaySeconds` (default: 15s each, range: 0–35). The wait runs inside the 40 seconds after which both hosts stop, and the chart refuses a higher value
- Let in-flight agent Jobs finish before upgrading — no drain hook exists

### Leader Election

Dispatch and reconciliation are leader-elected across the system. Each process has its own `LeaderElectionService` instance with a distinct Kubernetes Lease, preventing duplicate dispatches and conflicting reconciliation across replicas.

#### How It Works

`LeaderElectionService` is a singleton `IHostedService` that performs Lease-based leader election using the `k8s.LeaderElection` library. It exposes:

- **`IsLeader`** — `true` when this instance holds the lease
- **`LeaderToken`** — a `CancellationToken` that is cancelled when leadership is lost, enabling dependent services to stop immediately

#### Leader-Dependent Services

Two independent leases are used — one per relevant process (the Pipeline API and the web host have no leader election):

**Job Controller** (`caa-{release}-dispatch-lock` lease):

| Service | Behavior When Leader | Behavior When Non-Leader |
|---------|---------------------|--------------------------|
| `ReconciliationService` | Runs startup reconciliation, watches K8s Jobs, enforces timeouts | Waits (linked `LeaderToken` is cancelled, re-checks on leadership change) |

**Pipeline API** — No leader election. All API replicas handle requests concurrently. `DatabaseMaintenanceService` is a singleton triggered by the Scheduler via HTTP (`POST /api/scheduler/maintenance/retention-sweep`); `ChatJobDispatcher` launches chats on any replica; it takes the same `dispatch-agents` lock as work-item dispatch and is refused by the Helm limits (see [Agent Capacity Limits](#agent-capacity-limits)). Set `signalr.redis.connectionString` when running more than one API replica.

**Web host** — No leader election and no Kubernetes API access. It reads and controls the loop through the Pipeline API's `/api/ui` surface with the signed-in user's token, and calls no Scheduler. Its pod mounts no service account token.

**Scheduler** (`caa-{release}-scheduler-lock` lease):

| Service | Behavior When Leader | Behavior When Non-Leader |
|---------|---------------------|--------------------------|
| `PipelineLoopService` | Polls the trackers and queues eligible issues, PRs, epics and triages as Pending work items (`POST /api/work-items`) | Pauses (leader gate blocks loop entry) |
| `OrphanedLabelRecoveryService` | Sweeps for issues with stale `agent:state:in-progress` labels | Waits |
| `HousekeepingService` | Manages open agent PRs (branch updates, conflict rework) and stale branch cleanup | Waits |
| `WorkItemCountsService` | Emits work-item count metrics and the agent capacity gauges to `CodingAgent.WorkDistribution` | Waits |
| `WorkItemDispatchLoop` | Dispatches Pending work items through `POST /api/work-items/{id}/dispatch`, in the order of the `dispatchOrder` setting (see [Pipeline Orchestration — Dispatch Priority](pipeline-orchestration.md#dispatch-priority)) | Waits |
| `RetentionSweepSchedulerService` | Triggers the hourly retention sweep in the Pipeline API | Waits |
| `LoopWatchdogService` | Every 5 seconds starts, stops or resumes the pipeline loop to match what Start, Stop and Resume saved, and reports the loop status to the Pipeline API | Waits |
| `AutoConsolidationService` | Every 15 minutes starts the consolidation runs whose automatic threshold is reached (see [Feedback & Consolidation](feedback-and-consolidation.md)) | Waits |
| `FeedbackCommentRelayService` | Every 60 seconds posts feedback comments that were not delivered when their run ended | Waits |
| `AgentRegistryCleanupService`, `RunServiceCleanupService` | Remove expired agents and runs from the Redis sets (only with Redis) | Wait |

#### Configuration

Bound from the `LeaderElection` configuration section:

| Setting | Default | Description |
|---------|---------|-------------|
| `LeaseName` | `caa-leader` | Base name of the Kubernetes Lease resource. Overridden per-process by Helm (see above) |
| `Namespace` | *(auto-detected)* | Namespace for the Lease. Auto-reads from `POD_NAMESPACE` env var or mounted service account namespace file |
| `LeaseDuration` | 15s | Duration non-leaders wait before attempting acquisition |
| `RenewDeadline` | 10s | Deadline for the leader to renew before the lease expires. Must be less than `LeaseDuration` |
| `RetryPeriod` | 2s | Interval between acquisition/renewal attempts |
| `Identity` | *(auto-detected)* | Pod identity. Auto-reads from `POD_NAME` → `HOSTNAME` → `MachineName` |
| `FailOnNonKubernetesEnvironment` | false | If true, startup fails outside K8s. If false, logs a warning and remains non-leader (graceful degradation for local dev) |

Helm sets the lease name via `jobController.leaderElection.dispatchLeaseName` (Job Controller, defaults to `caa-{release}-dispatch-lock`) and `scheduler.leaderElection.leaseName` (Scheduler, defaults to `caa-{release}-scheduler-lock`). The Pipeline API and the web host have no leader election lease. Earlier releases also created a `caa-{release}-pipeline-loop-lock` lease for the web host; nothing uses it any more, and it can be deleted.

#### RBAC Requirements

The Helm chart creates a ServiceAccount for each process, and a namespaced Role with its RoleBinding for the Pipeline API, the Job Controller and the Scheduler. It creates no ClusterRole.

**Web host** (`CodingAgent.Web`): no Role, and `automountServiceAccountToken: false`. The internet-facing pod makes no Kubernetes API calls — `ChatJobDispatcher` and work-item Job creation both run in the Pipeline API.

**Pipeline API** (`CodingAgent.Api`) ServiceAccount:

```yaml
rules:
  - apiGroups: ["batch"]
    resources: ["jobs"]
    verbs: ["create", "get", "list", "watch", "delete"]
  - apiGroups: [""]
    resources: ["secrets"]
    verbs: ["create", "delete"]   # per-Job derived-key Secrets (GC'd via ownerReference)
  - apiGroups: [""]
    resources: ["pods"]
    verbs: ["get", "list"]
  - apiGroups: [""]
    resources: ["configmaps"]
    verbs: ["get"]
```
The Pipeline API has no leader election, so it does not need a `coordination.k8s.io/leases` rule.

**Job Controller** (`CodingAgent.JobController`) ServiceAccount:

```yaml
rules:
  - apiGroups: ["batch"]
    resources: ["jobs"]
    verbs: ["get", "list", "delete"]
  - apiGroups: ["coordination.k8s.io"]
    resources: ["leases"]
    verbs: ["create", "get", "update"]
  - apiGroups: [""]
    resources: ["pods"]
    verbs: ["get", "list"]
  - apiGroups: [""]
    resources: ["pods/log"]
    verbs: ["get"]                 # per-Job: pod log tail of failed agent pods, kept on the run summary
```

**Scheduler** (`CodingAgent.Scheduler`) ServiceAccount:

```yaml
rules:
  - apiGroups: ["coordination.k8s.io"]
    resources: ["leases"]
    verbs: ["create", "get", "update"]
```

The Scheduler only needs leader-election Lease access; it reaches everything else through the Pipeline API.

### Health Probe Endpoints

All deployments expose `/healthz` (liveness) and `/readyz` (readiness) endpoints on port 8080. No authentication required. Liveness does not check dependencies; a Redis or database outage takes the API out of rotation through /readyz without restarting it. The Pipeline API waits for the database at startup (10 attempts with a growing delay), and its startup probe allows 10 minutes for that and for the migrations.

> **Note:** The Scheduler Dockerfile uses `/health` in its `HEALTHCHECK` instruction rather than `/healthz`. Both paths return the same response — the difference only affects the Docker-level health check, not the Kubernetes probes, for which the chart's Scheduler template uses `/healthz` and `/readyz`.

| Process | `/healthz` behavior | `/readyz` behavior |
|---------|--------------------|--------------------|
| Pipeline API | `200 ok` | `503` during graceful drain (`readinessDrainDelaySeconds` window), when DB is unreachable, or when Redis backplane is configured and disconnected |
| Web | `200 ok` | `503` during graceful drain (`readinessDrainDelaySeconds` window); the web host has no database to check |
| Job Controller | `200 ok` | `200 ok` (non-leader is considered ready; availability is controlled by leader election) |
| Scheduler | `200 ok` | `200 ok` (same rationale as Job Controller) |

### Credential Pool Initialization

Kiro agents require CLI authentication tokens stored on persistent volumes. In Kubernetes mode, the Pipeline API claims a PVC from the credential pool for each kiro Job it creates, mounting it at `/home/ubuntu/.local/share/kiro-cli`. Before the first dispatch, each PVC must contain valid tokens.

PVCs **must** use `ReadWriteOnce` or `ReadWriteOncePod` to prevent concurrent access from multiple agent Jobs.

#### One-Time Setup Per PVC

**1. Create a temporary auth pod mounting the target PVC:**

```bash
kubectl run kiro-auth-1 -n coding-agent \
  --image=chemsorly/coding-agent:coding-agent-kiro-latest \
  --restart=Never \
  --overrides='{
    "spec": {
      "nodeSelector": {"kubernetes.io/hostname": "YOUR-NODE"},
      "securityContext": {"runAsUser": 1000, "fsGroup": 1000},
      "containers": [{
        "name": "kiro-auth-1",
        "image": "chemsorly/coding-agent:coding-agent-kiro-latest",
        "command": ["sleep", "3600"],
        "volumeMounts": [{"name": "creds", "mountPath": "/home/ubuntu/.local/share/kiro-cli"}]
      }],
      "volumes": [{"name": "creds", "persistentVolumeClaim": {"claimName": "kiro-creds-pvc-1"}}]
    }
  }'
```

Replace `YOUR-NODE` with the node hosting the PVC's underlying storage (required for hostPath-backed PVs with node affinity).

**2. Exec into the pod and authenticate:**

```bash
kubectl exec -it kiro-auth-1 -n coding-agent -- kiro-cli login
```

Follow the device code URL printed to the terminal — open it in a browser and complete the OAuth flow.

**3. Delete the auth pod:**

```bash
kubectl delete pod kiro-auth-1 -n coding-agent
```

**4. Repeat for each PVC** in the pool (`kiro-creds-pvc-2`, `kiro-creds-pvc-3`, etc.).

#### Token Lifecycle

- Tokens include a refresh token with long expiry (weeks to months depending on the identity provider)
- Regular pipeline runs keep the refresh token active automatically
- If a PVC's token expires, re-run the auth pod workflow for that PVC
- Token validity can be verified: `kubectl exec ... -- kiro-cli auth status`

#### Troubleshooting

| Symptom | Cause | Fix |
|---------|-------|-----|
| Job pod fails immediately with auth error | PVC has no tokens or tokens expired | Re-run auth pod workflow |
| Job pod hangs during CLI startup | Token refresh failing (network/IdP issue) | Check pod logs, verify IdP connectivity |
| Queued Kiro work waits with "No Kiro credential is free" on the Work page; the Pipeline API logs "no PVC available for kiro agent selector …" | All PVCs claimed by running Jobs | Wait for Jobs to complete, or add more PVCs to the pool |
| Auth pod can't mount PVC | PVC bound to a different node | Ensure nodeSelector matches the PV's node affinity |

---

## Local Development

For local development, use [Rancher Desktop](https://rancherdesktop.io/) or [Docker Desktop](https://www.docker.com/products/docker-desktop/) with Kubernetes enabled.

Set up a `~/.kube/config` pointing at your local cluster. The Kubernetes client uses in-cluster config when running inside a pod and falls back to `~/.kube/config` when running locally (`dotnet run`).

```bash
# Run the web host locally against a running Pipeline API
dotnet run --project src/CodingAgent.Web/
```

> `PipelineApi__BaseUrl` must be set — the web host has no database connection and will fail to start without the Pipeline API URL. It also needs `UserToken__SigningKey` and `DataProtection__Key` (the API needs the same signing key). `Database__Host` is required by the **Pipeline API** (`src/CodingAgent.Api/`), not the web host. The web host also needs a login method with its secret, for example `Auth__Admin__Password=<password>` for the local `admin` account; the web host validates the auth settings at startup (see [Authentication](authentication.md)).

For the agent project (work-item mode, connecting to the Pipeline API hub on port 8080):
```bash
ORCHESTRATOR_URL=http://localhost:8080 AGENT_ID=local-agent-1 AGENT_API_KEY=<key> \
  dotnet run --project src/CodingAgent.Agent/ -- --mode=workitem --work-item-id=<guid>
```

For chat mode (no `--work-item-id`):
```bash
ORCHESTRATOR_URL=http://localhost:8080 AGENT_ID=local-chat-1 AGENT_API_KEY=<key> \
  dotnet run --project src/CodingAgent.Agent/ -- --mode=chat
```

`ORCHESTRATOR_URL`, `AGENT_ID`, and `AGENT_API_KEY` are environment variables, not CLI arguments. `--mode` (workitem or chat) is required. On Linux the worker marks itself as not dumpable at startup, so attaching a debugger to a running worker and writing a crash dump are refused. Windows and macOS are unchanged.

---

## Provider Configuration

The pipeline supports multiple provider backends. Each provider type requires specific settings.

### GitHub

```json
{
  "providerType": "GitHub",
  "settings": {
    "apiUrl": "https://api.github.com",
    "owner": "my-org",
    "repo": "my-repo",
    "clientId": "<github-app-client-id>",
    "privateKeyBase64": "base64-encoded-pem-key",
    "installationId": "78901234",
    "baseBranch": "main"
  }
}
```

### GitLab

```json
{
  "providerType": "GitLab",
  "settings": {
    "apiUrl": "https://gitlab.com",
    "accessToken": "glpat-xxxxxxxxxxxxxxxxxxxx",
    "projectId": "12345",
    "baseBranch": "main"
  }
}
```

### Required Permissions

The app shows these next to the fields of each connection. The check of a project admin's connection refuses credentials without them; for a global admin a missing one is only noted.

| Connection | GitHub App | GitLab access token |
|---|---|---|
| Repository | Contents and Pull requests (read and write), Actions (read) | Scope `api`, role Developer or higher |
| Brain | Contents and Pull requests (read and write), Actions (read) | Scope `api`, a role that may push to the base branch (by default Maintainer) |
| Issue tracker | Issues (read and write) | Scope `api`, role Developer or higher |
| CI | Actions (read) | Scope `read_api`, role Reporter or higher |

A refactoring scan needs one permission more than the table names: the GitHub App of its template's issue tracker also needs Contents (read), because the scan's tracker token asks for it. Without it GitHub refuses the token and the scan fails at the start. Neither the app nor the connection check asks for this permission.

One app or token can serve several of them when it has all their permissions.

A brain repository's GitLab token needs the `api` scope: the pipeline writes each run's inbox file through GitLab's API. `write_repository` alone is not enough.