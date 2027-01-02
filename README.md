# Coding Agent Automation

A Kubernetes-native pipeline that lets AI coding agents work issues end to end: it analyzes the issue, writes the code, runs quality gates and code review, and opens a pull request. It also reviews pull requests, breaks epics into sub-issues, triages problem reports and keeps a shared knowledge base across runs. Every agent run is its own short-lived Kubernetes Job, installed with one Helm chart and operated from a web UI.

- **Agent tools:** Kiro CLI, OpenCode and Claude Code, picked per task type by a routing table
- **Issue trackers and repositories:** GitHub and GitLab, with GitHub Actions or GitLab CI as optional external CI
- **Stacks:** .NET, Java and Python; every agent image carries all of them

Note: This system has been built with a little help of AI. Just kidding, it's entirely made by it.

## Architecture

```mermaid
flowchart LR
    subgraph Cluster["Kubernetes cluster"]
        App[Coding Agent Automation]
        Agents[[Agent pods<br/>one Job per run]]
        App -->|starts| Agents
    end
    App --- PG[(PostgreSQL)]
    App -.- Redis[(Redis<br/>optional)]
    App --> Providers[GitHub / GitLab<br/>issues, repositories, CI]
    Agents --> Providers
```

## How It Works

0. **Add a repository** — One form connects the repository, its issue tracker and optionally CI and a brain repository
1. **Pick an issue** — Dispatch an issue from the web UI, or label it `agent:next` and let the pipeline loop pick it up
2. **Analysis** — The agent reads the issue and its linked issues, explores the codebase and writes an analysis, which a second agent critiques
3. **Confidence gate** — Unclear issues go back with `agent:state:needs-refinement`; issues that need no code change get `agent:state:wont-do`, with the reason as a comment
4. **Implementation** — The agent implements the change, guided by the analysis
5. **Code review** — Review agents (correctness, security, acceptance criteria, plus per-stack reviewers) run in parallel; the agent fixes critical findings
6. **Quality gates** — Build, tests and optionally external CI; on failure the agent gets the errors and retries (configurable max retries)
7. **Pull request** — On success a PR with a generated description, linked to the issue; when retries run out, a draft PR
8. **Reflection** — The agent proposes lessons from the run; the pipeline saves them with the run's evidence in the brain repository, for later runs

## Agent Execution Flow

A single implementation run orchestrates multiple agent sessions across three phases:

```mermaid
flowchart TD
    subgraph Phase1["Phase 1 — Analysis"]
        A0[🏗️ Baseline build + test<br/>runs alongside analysis]
        A1[🤖 Analysis Agent<br/>analyze issue + codebase]
        A2[🔍 Review Agent<br/>adversarial critique]
        A3[🤖 Analysis Agent<br/>implements feedback]
        A5{Confidence<br/>Gate}

        A1 --> A2
        A2 --> A3
        A3 --> A5
    end

    A5 -->|not ready| FAIL1[❌ Needs Refinement]
    A5 -->|wont do| SKIP[⏭️ Won't Do]
    A5 -->|ready| B1

    subgraph Phase2["Phase 2 — Code Generation"]
        B1[🤖 Implementation Agent<br/>write code]
        C1[🔍 Review Agents + AC check<br/>N agents in parallel]
        C2[🤖 Implementation Agent<br/>implements feedback]
        D1[🏗️ Build + Test + CI]
        D2[🤖 Implementation Agent<br/>implements error feedback]

        B1 --> C1
        C1 --> C2
        C2 -->|next iteration| C1
        C2 -->|done| D1
        D1 -->|fail, retries left| D2
        D2 --> D1
    end

    D1 -->|pass| E0
    D1 -->|fail, exhausted| E2

    subgraph Phase3["Phase 3 — Finalization"]
        E0[🧹 Cleanup<br/>final gate if code changed]
        E0b[🔍 Review of fixes<br/>only if code changed since the review]
        E1[✅ Create PR]
        E2[📝 Draft PR]
        E3[🤖 Generate PR Description]
        E4[🧠 Reflect + update brain]
        E5[🧠 Write run evidence to brain<br/>no agent call]

        E0 --> E0b
        E0b --> E1
        E1 --> E3
        E3 --> E4
        E2 --> E5
    end
```

**Session design:** One persistent session carries context from analysis → implementation → fixes. All review/critique agents use isolated sessions (no shared context with the generator) to avoid bias.

### Other Workflows

- **PR review** — Label a PR `agent:next` and review agents post their findings as a PR review with inline comments. Read-only: they never change code. To have an agent make the changes that a PR's comments ask for, label it `agent:rework`: see [PR Rework](docs/pr-review.md#pr-rework).
- **Epic decomposition** — An agent explores the codebase and posts a plan for human review; after approval (`agent:epic-approved`) it creates implementation-ready sub-issues. When all sub-issues are closed, a review compares the epic's goals with the code and proposes what is missing. See [Epic Decomposition](docs/epic-decomposition.md).
- **Triage** — A problem report (from the Triage page or an `agent:triage` issue) becomes a root cause analysis with proposed issue drafts. See [Triage](docs/triage.md).
- **Consolidation** — Runs, started by hand or automatically after a set number of runs or closed issues, that curate the brain repository and look for refactoring candidates. See [Feedback & Consolidation](docs/feedback-and-consolidation.md).
- **Chat** — An interactive session with any agent profile, in its own pod.

## Key Concepts

- **Pipeline job template** — Binds an issue tracker, a repository and optionally a brain repository and CI, and switches the workflows (implementation, review, decomposition, triage, housekeeping) on or off. Managed on the Pipelines page. Not to be confused with the Helm `jobTemplates[]`, which define agent pods.
- **Brain repository** — A separate repository with markdown knowledge (lessons learned, architecture decisions, project context). Each run clones it into the workspace's `.brain/` folder, never committed to the target repo; agents read it before starting, and after the run the pipeline adds a file with the run's evidence and the lessons the agent proposed. One brain can serve several projects.
- **Agent routing** — A routing table picks the agent profile, model and effort per task type, globally or per repository. A repository's stack labels pick its quality gates and review agents. When an agent reports a used-up quota or rejected login, its credential is paused and the work waits instead of failing, or runs on the route row's optional fallback profile. See [Agent Routing](docs/agent-routing.md).
- **Closed-loop mode** — The pipeline loop polls for labelled issues, PRs and epics and processes them without manual dispatch, honouring `Blocked by #N` / `Depends on #N` dependencies and a circuit breaker.
- **Projects** — Optional. Group repositories that belong to one product, optionally with an epic tracker, and share project-level configuration. A team's project admins can add their own repositories, trackers, CI and brains, which only their project uses. See [Pipeline Projects](docs/projects.md).
- **Notifications** — Teams and Discord messages when a run fails, a plan or triage needs a person, or an agent credential is paused.

## Web UI

- **Overview, Attention, Work, Fleet** — What is running, queued, waiting on you or paused; live agent output and pipeline step sidebar per run
- **Runs and Insights** — Run history, cost and token usage, quality-gate outcomes and agent feedback per project
- **Triage, Knowledge, Consolidation** — Problem reports, the brain's contents and review inbox, consolidation runs
- **Chat** — Interactive agent sessions
- **Settings** — Connections, agents and routing, projects, pipeline defaults, quality gates, system (import/export)

Sign-in is OIDC (Keycloak, Entra ID) or a local admin, with read-only, operator and admin roles, globally or per project. See [Authentication](docs/authentication.md).

## Quick Start

### Prerequisites

- **Kubernetes cluster** ≥ 1.25 (k3s, Docker Desktop, Rancher Desktop or a managed cluster), **kubectl** and **Helm** ≥ 3.12
- **PostgreSQL** — reachable from the cluster
- **Redis** — only for more than one Pipeline API replica (the default is two); otherwise install with `api.replicas=1`
- **Issue tracker / repository access** — a GitHub App (Issues, Contents, Pull Requests; for housekeeping in a private repository also read access to Checks and Commit statuses) or a GitLab access token
- **Agent credentials** — for at least one agent tool: a Claude subscription token or API key, an OpenCode provider config, or Kiro credential volumes (see [Deployment](docs/deployment.md#credential-pool-initialization))

### Deploy with Helm

Define at least one agent pod template; without one there is nothing to run work on. For example, `my-values.yaml`:

```yaml
jobTemplates:
  - labels: "claude"
    image: "chemsorly/coding-agent:coding-agent-claude-latest"
    providerType: claude      # kiro, opencode or claude
    maxConcurrent: 2
    resources:
      limits:
        cpu: "4"
        memory: "8Gi"

secrets:
  claudeOauthToken: "<token from `claude setup-token`>"
```

```bash
helm install coding-agent ./helm/coding-agent-automation \
  --namespace coding-agent --create-namespace \
  -f my-values.yaml \
  --set database.host=<postgres-host> \
  --set database.auth.existingSecret=<k8s-secret-name> \
  --set signalr.redis.connectionString=<redis-host>:6379 \
  --set 'agentNetworkPolicy.clusterCidrs={<pod-cidr>,<service-cidr>}'
```

The chart in this repository runs the `-latest` images, which move with every merge to `main`. For a fixed version, install the published chart: run `helm repo add chemsorly https://chemsorly.github.io/helm-charts` and use `chemsorly/coding-agent-automation` in place of `./helm/coding-agent-automation`. It runs the images of its own version.

The agent API key and the web UI's signing keys are generated on first install. Open the web UI (port-forward the web service, or set `web.ingress.enabled=true`) and sign in as `admin` with the password from the `<release>-coding-agent-automation-admin` Secret. See [Deployment](docs/deployment.md) for all values, image verification and upgrade notes.

### First-Time Setup

1. **Set up agents** — Settings → Agents: an agent profile on your job template and the default route; then quality gates and reviewers for your stacks under Settings → Quality.
2. **Add a repository** — On the Pipelines page, choose **Add pipeline**. One form connects the repository, its issue tracker and optionally CI and a brain, and enables the workflows you want.
3. **Start a run** — Browse issues and dispatch one, or start the pipeline loop to process `agent:next` issues automatically.

The [Bootstrap](docs/bootstrap.md) guide covers moving configuration from an existing instance.

## Documentation

Detailed documentation lives in the [`docs/`](docs/) folder:

1. [Deployment](docs/deployment.md) — Architecture, Helm chart, agent pod templates, capacity limits, network policy, local development
    - [Authentication](docs/authentication.md) — Sign-in (OIDC, local admin), role bindings and the read-only MCP server
    - [Notifications](docs/notifications.md) — Teams and Discord messages, their destinations and templates
    - [Concurrency Model](docs/architecture/concurrency-model.md) — Locking strategy of the orchestration layer
2. [Configuration](docs/configuration.md) — Pipeline settings, pipeline job templates, provider setup, MCP servers
3. [Agent Routing](docs/agent-routing.md) — Agent profiles, routing per task type, credentials and pauses, stack labels
4. [Pipeline Orchestration](docs/pipeline-orchestration.md) — Core state machine, step descriptions, retry logic, error handling
5. [Issue Workflows](docs/github-issue-workflows.md) — Label system, user flows, closed-loop mode
6. [PR Review](docs/pr-review.md) — PR review pipeline, inline comments, configuration
7. [Epic Decomposition](docs/epic-decomposition.md) — Workflow, label state machine, approval process
8. [Triage](docs/triage.md) — Problem reports turned into a root cause analysis and proposed issue drafts
9. [Pipeline Projects](docs/projects.md) — Multi-repository grouping, project-level configuration
10. [Feedback & Consolidation](docs/feedback-and-consolidation.md) — Agent feedback loops, brain consolidation
11. [Observability](docs/observability.md) — Metrics, traces, OTLP configuration
12. [Bootstrap](docs/bootstrap.md) — Migrating config from an existing instance, fresh-install setup
13. [HTTP API Reference](docs/api-reference.md) — REST endpoints, authentication, request/response examples

## Development

The services are .NET 11 (`CodingAgentAutomation.sln`). See [Deployment — Local Development](docs/deployment.md#local-development) to run the web host and Pipeline API locally.

## License

This project is for internal use.
