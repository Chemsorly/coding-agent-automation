# Pipeline Projects

Projects group related Pipeline Job Templates together and provide per-project behavioral settings. A project gives operators fine-grained control over how different repositories are processed — different prompts, timeouts, retry policies, and review configurations — without editing the global pipeline config.

See also: [Configuration](configuration.md) for global pipeline settings, [Pipeline Orchestration](pipeline-orchestration.md) for the execution state machine, and [Issue Workflows](github-issue-workflows.md) for label-driven interactions.

## Why Projects?

Without projects, all templates share one global configuration. A Java repository and a .NET repository use the same prompts, the same timeouts, and the same code review settings. Projects solve this by introducing a grouping layer with per-project overrides:

- **Mono-repo setups** use a single project to group templates and apply shared settings (e.g., longer timeouts for a slow-building monolith)
- **Multi-repo setups** use a project with a centralized epic tracker (`EpicIssueProviderId`) to decompose high-level requirements into repository-specific issues

## Settings Inheritance

A project overrides global settings for all its templates. The settings it can override are marked **Project** in the [Settings Reference](configuration.md#settings-reference); [Where Settings Live](configuration.md#where-settings-live) shows every layer and how the layers combine.

```mermaid
flowchart LR
    A[Global settings] -->|empty = inherit| B[Project overrides]
    B -->|set = replace| C[Template: BrainReadOnly, labels, secrets, setup, steering, blacklist]
    C --> E[Final config sent to agent]
```

**Rules:**
- An empty project setting inherits the global value; a set one replaces it
- `codeReview` is merged field by field: only the sub-fields the project sets replace the global ones
- An override must be within the range of the setting it overrides; saving a project with one outside it is refused with a message that names the setting. An override stored outside its range (saved before this check) is skipped, so that setting keeps the global value while the project's other overrides still apply
- Settings are resolved when an agent claims a job, so changes apply to the next job without a restart

### Resolution Order

1. **Global settings** — Settings → Pipeline defaults
2. **Project overrides** — the project's set values replace the global ones
3. **Template** — `BrainReadOnly` on the pipeline job template can turn brain writes off, never on; the template also holds its workflow switches, housekeeping limit, and the repository's labels, secrets, setup steps, steering and commit blacklist
4. **Repository provider** — credentials only; the repository settings (labels, secrets, setup steps, steering, blacklist) are on the template

## Project Storage

Projects are persisted in PostgreSQL (the `Projects` table). Configuration is managed via the web UI (Settings → Projects) or the import/export HTTP API. The runtime store is always PostgreSQL — on first startup against an empty database, the API seed step creates the Default project and seeds the default reviewer configurations. In normal operation there is no file-based runtime storage.

The JSON bundle produced by `GET /api/config/export` includes a `projects` array. Each entry holds `id`, `name`, `enabled`, `description` and a `settings` string; `settings` is the project serialized in the shape documented below, without the `templateIds` list. The templates are separate entries of the bundle's `jobTemplates` array, each with its `projectId`. This bundle can be used to migrate project configuration between instances (see [Bootstrap](bootstrap.md)).

A project does not store its templates: each template names the project it belongs to. The API returns a project's templates as a read-only `templateIds` list, ordered by name; saving a project ignores that list.

### Example: Mono-Repo Project (Settings Only)

```json
{
  "id": "a1b2c3d4-e5f6-7890-abcd-ef1234567890",
  "name": "Backend Services",
  "description": "Java microservices with extended timeouts",
  "enabled": true,
  "epicIssueProviderId": null,
  "maxRetries": 5,
  "agentTimeout": "00:45:00",
  "analysisPrompt": "You are working on a Java 21 Spring Boot microservice...",
  "codeReview": {
    "maxIterations": 3,
    "inlineComments": { "maxInlineComments": 25 }
  },
  "baselineHealthCheckEnabled": true,
  "externalCiTimeout": "00:20:00"
}
```

### Example: Multi-Repo Project (Cross-Repo Decomposition)

```json
{
  "id": "b2c3d4e5-f6a7-8901-bcde-f12345678901",
  "name": "Platform Product",
  "description": "Cross-repo product with a central epic tracker",
  "enabled": true,
  "epicIssueProviderId": "epic-tracker-provider-id",
  "maxDecompositionSubIssues": 8
}
```

## Project-Only Settings

Besides overrides, a project holds settings of its own:

### Secrets & Steering

| Setting | Type | Description |
|---------|------|-------------|
| `Secrets` | Dictionary? | Project-level secrets injected as environment variables for every run. Merged with repo-level secrets at dispatch time (repo wins on key collision). Keys must match POSIX env var pattern (letters, digits and underscores, starting with a letter or underscore); a save or config import with another name is refused. |
| `SteeringContent` | string? | Markdown steering content written to agent workspace before each run. Provides persistent behavioral instructions (code style, tool preferences, constraints). |

### MCP Servers

| Setting | Type | Description |
|---------|------|-------------|
| `McpServers` | List? | Project-level MCP server configurations. Merged with the MCP servers of the work item's routed agent profile when an agent claims the work. `null` = inherit profile list unchanged. |

**Merge semantics**: When an agent claims the work, project-level MCP servers are merged with the servers of the routed agent profile:
- A project server with the same `Name` (case-insensitive) as a profile server **replaces** it
- Project servers with new names are **appended** to the profile list
- `null` (or empty list) = inherit profile list unchanged

This allows projects to selectively override or augment the profile's MCP configuration without redefining the entire list. See [Configuration — Project-Level MCP Servers](configuration.md#project-level-mcp-servers) for merge semantics and examples.

### Project Review

| Setting | Type | Description |
|---------|------|-------------|
| `ProjectReviewEnabled` | bool | Whether the project review runs. Default `false`. |
| `ProjectReviewers` | List | The project's reviewers, each a name and instructions. An empty name or prompt means the default, and an empty list means one default reviewer. The settings page edits the first one. |

With the project review on, a project reviewer joins every code review of the project's repositories, in implementation runs and PR review runs. It runs concurrently with the reviewers the repository's labels pick, and its findings go through the same inline comments and fix rounds. It reads read-only clones of the project's other repositories and the connected MCP servers, and checks the change against the whole project: the contracts between the repositories, the project's decisions and its documentation. See [PR Review — Project Review](pr-review.md#project-review) for what it is told and how the clones are kept read-only.

## The Default Project

On startup, when the Default project is missing, the system automatically creates a **Default** project:

- **ID:** `00000000-0000-0000-0000-000000000000` (stable well-known GUID)
- **Name:** "Default"
- **Contains:** the templates that belong to no existing project. Startup moves such templates here, and so does deleting a project
- **Cannot be deleted** — attempting to delete returns an error

The Default project behaves identically to any other project: you can rename it, disable it, override settings, and move templates in or out. It cannot be deleted, and as it holds templates that belong to no product, the settings page offers it no project review.

## Template Management

Every template belongs to exactly one project. There is no "unassigned" state. The template records its project, and that is the only record of membership.

### Template Rules

A template binds one repository to one implementation tracker. Among **enabled** templates:

- a repository belongs to one template, whichever connection names it: two connections to the same repository count as one;
- an issue tracker belongs to one template, in the same way;
- a name is unique within its project, ignoring case, because a project epic routes each sub-issue by template name.

Saving or moving an enabled template that breaks a rule is refused with the reason. Disabled templates are not checked, so one of two conflicting templates can always be switched off. Changing a connection is not refused; if it then names the repository or tracker of another template, the **Pipelines** page lists the conflict. A project's epic tracker may also be the tracker of one of its templates.

A saved template keeps its repository and issue tracker. **Edit** on the Pipelines page — or clicking the template name or the "Edit" link — navigates to the template's **repository page** (`/pipelines/{templateId}`), which holds everything about one repository split into two cards: the **Binding card** (what the operator decides: providers, brain, labels, enabled) and the **Behaviour card** (how the pipeline works: name, workflow switches, steering, setup steps, secrets, blacklist). Changes made on the repository page take effect from the next poll cycle. The template keeps its id and therefore its run and consolidation history. To bind another repository or tracker, add a new template.

Templates saved before these rules were enforced keep working. The **Pipelines** page lists any conflicts above the template table, and an enabled template that is part of one cannot be saved until the conflict is fixed, for example by disabling, moving or removing the other template.

### Moving Templates Between Projects

Templates can be moved between projects with the "Move to…" action, available in two places: each template row on the **Pipelines** page, and the project's **Templates** tab (Settings → Projects → *project*). When a template moves:

- Its project changes, so it leaves the source project's list and appears in the destination project's list
- The template itself is unchanged — only project ownership moves
- The move is refused if an enabled template in the destination project already has the same name

### Deleting a Project

When a non-Default project is deleted:

1. All templates in that project are moved to the Default project
2. The project record is removed from the database

This ensures no template is ever orphaned.

### Template Ordering

Templates within a project are ordered by name, ignoring case. There is no manual order. The order determines:

- **Poll sequence:** Templates are polled in this order within each project
- **Cross-project ordering:** Projects are sorted by name with an ordinal comparison (uppercase letters sort before lowercase), then templates within each project by name, ignoring case
- **Project epic executor:** The first enabled template with `DecompositionEnabled` runs the project's epics (the epics in its `EpicIssueProviderId` tracker). To choose it, rename it or enable decomposition only on that template
- **Triage executor:** The first enabled template with `TriageEnabled` runs the `agent:triage` issues of the epic tracker. An operator triage runs on the template its form names in "Start looking in", else on the first enabled template (see [Triage](triage.md))

## Use Case: Mono-Repo (Grouping + Settings)

A single-project setup where the goal is behavioral customization without cross-repo routing.

**Scenario:** You have a Java Spring Boot monolith with a slow build. You want longer timeouts, more retries, and a custom analysis prompt tuned for Java conventions.

### Setup

1. Create a project named "Java Monolith"
2. Move the relevant template into it
3. Override settings:
   - Agent Timeout: 45 minutes instead of 30
   - Max Retries: 5 instead of 3
   - CI Timeout: 20 minutes
   - Analysis Prompt: custom Java-focused instructions

**Result:** All runs dispatched from templates in this project use the overridden settings. Other projects continue using global defaults.

## Use Case: Multi-Repo (Cross-Repo Decomposition)

A multi-template project with a centralized epic tracker for decomposing high-level requirements across repositories.

**Scenario:** Your product spans a React frontend, a .NET API, and a shared library. Product requirements live in Polarion (or Jira). You want epics decomposed into repository-specific implementation issues automatically.

### Setup

1. Create a project named "Platform Product"
2. Add all three templates (frontend, backend, shared-libs)
3. Set `EpicIssueProviderId` to your Polarion issue provider
4. Configure decomposition settings as needed

### How It Works

```mermaid
flowchart TD
    A[Poll Cycle] --> B[Project has EpicIssueProviderId?]
    B -->|Yes| C[Poll Polarion for<br/>agent:epic / agent:epic-approved]
    C --> D{Epic found?}
    D -->|Yes| E[Queue it with the first<br/>decomposition-enabled template]
    E --> F[Run bound to the epic in Polarion]
    F --> G[Clone the template's repo, and the<br/>other project repos read-only]
    G --> H[Write .agent/project-context.md]
    H --> I[Run decomposition agent]
    I --> J[Agent proposes sub-issues with<br/>targetRepository field]
    J --> K[CreateSubIssuesStep routes each issue]

    K --> L{targetRepository<br/>matches template?}
    L -->|Yes| M[Create issue in that<br/>template's issue provider]
    L -->|No match or null| N[Create issue in the executor<br/>template's issue provider]

    M --> O[Issues labeled agent:next]
    N --> O
```

### Project Context File

The system generates `.agent/project-context.md` in the workspace for every decomposition run where the epic lives in a project's `EpicIssueProviderId` tracker (a project epic). This applies to any project — including the Default project — that has `EpicIssueProviderId` configured and at least one enabled template. Repo epics (epics in a template's own tracker) do not receive a project context file; their sub-issues stay in that tracker.

```markdown
# Project Context

**Project:** Platform Product

## Available Repositories

When proposing decomposed issues, assign each to the most appropriate
repository using the `targetRepository` field. Values must EXACTLY match
a repository name below (case-sensitive).

### frontend-app
- **Description:**
- **Decomposition enabled:** True
- **Status:** ✓
- **Local path:** `repos/frontend-app/`

### backend-api
- **Description:**
- **Decomposition enabled:** True
- **Status:** ✓
- **Local path:** `.` (workspace root — primary repository)

### shared-libs
- **Description:**
- **Decomposition enabled:** False
- **Status:** ✓
- **Local path:** `repos/shared-libs/`

## Routing Instructions

- Set `targetRepository` in each sub-issue JSON file to the exact template name above
- If an issue spans multiple repositories, assign to the PRIMARY repository and note cross-cutting dependencies in the issue body
- Issues without `targetRepository` will be created in the default repository
```

A repository that could not be cloned shows `⚠️ unavailable` as its status and has no local path.

### Routing Behavior

| `targetRepository` Value | Behavior |
|--------------------------|----------|
| Matches a template name in the project | Issue created in that template's issue provider |
| Does not match any template | Warning logged, issue created in the executor template's provider |
| Null or empty | Issue created in the executor template's provider (default) |

All created issues receive the `agent:next` and `agent:generated` labels regardless of routing target. The gateway only accepts the trackers of the project's enabled templates, and only from a project epic's decomposition run. A template whose name is empty or already used by an earlier template in the project is left out of the project context.

### Repo Epics and Project Epics

Both kinds of epic use the same flow; only their scope differs:

- **Repo epics:** Each template with `DecompositionEnabled` polls its own issue provider for epics. Their sub-issues stay in that tracker.
- **Project epics:** With `EpicIssueProviderId`, the project also polls the centralized tracker. Project epics may create sub-issues in every template's tracker.

See [Epic Decomposition — Epic Scope](epic-decomposition.md#epic-scope-repo-epics-and-project-epics) for the full comparison.

### Triage

A [triage](triage.md) always has the project's scope: the run clones every enabled repository of the project (the executor's with write access, the others read-only), gets the project's MCP servers and steering, and downloads the open and recently closed issues of every enabled tracker. Its issue drafts may target any enabled repository of the project; people create them in the app, in the tracker of the chosen repository's template. A project with an epic tracker can collect bug reports there with `agent:triage`.

## UI Management

Projects are managed in two places depending on your role:

- **Global admins** manage projects in the **Settings** page under the "Projects" group. The Settings page shows the project list, lets you create and delete projects, and allows project nodes in the navigation tree which link to the project's own page.
- **Project admins** visit their project's own page at `/projects/{id}`. This page is also reachable from the "Project settings" link in the sidebar navigation (shown when a project is selected and the user is `admin` on it) and from the project nodes in the Settings tree.

### Project Page

The project page at `/projects/{id}` requires `admin` on the project. It has seven tabs. Access to each tab's controls depends on the role:

| Tab | Project admin (`admin` on the project) | Global admin only |
|-----|---------------------------------------|-------------------|
| **Overview** | Name, description — Save button | Enabled toggle, Epic Issue Provider |
| **Templates** | View only | Add, remove and move templates |
| **Secrets** | Edit secrets — Save button | — |
| **Settings** | All overrides except the two brain switches — Save button | Brain Consolidation Review Enabled, Brain Read-Only |
| **MCP Servers** | Add/edit/remove MCP servers — Save button | — |
| **Notifications** | Add, edit, test and remove Teams or Discord destinations and the project's message templates — Save button | — |
| **Project Review** | Edit reviewer instructions — Save button | — |

Destination URLs are never shown again after saving (they are secrets); leave **** to keep a URL. Global destinations come from the Helm values and are not listed here.

Users with only `operator` or `readonly` on the project see "Project not found": the page shows the project's prompts, steering and MCP servers, which stay with its admins. Secret values are never shown to any user; only the key names are displayed. The Default project has no Project Review tab.

The API checks every save, so a request sent around the page changes no more than the page allows. When a project admin saves their project, the API reloads the stored project and keeps its `Enabled`, `EpicIssueProviderId`, `BrainReadOnly` and `BrainConsolidationReviewEnabled`. When a project admin saves a repository's Behaviour card, the API takes only the card's fields and keeps every other field of the stored template, such as the connections, the Binding card, the triage switch and the repository routes. A project admin can't create a project or a repository, or save another project's (`404`).

The **Pipelines** page groups templates by project with project name headers. Each template row has a "Move to…" action. The template name and the "Edit" link in each row navigate to the template's **repository page** (`/pipelines/{templateId}`). Projects with `EpicIssueProviderId` set show a puzzle icon (tooltip "Cross-repo epic decomposition configured").

### Repository Page

Each pipeline job template has its own repository page at `/pipelines/{templateId}`, reachable by clicking the template name or the "Edit" link on the Pipelines page. The page is split into two cards:

**Binding card** — what the operator decides. Editable only by global admins; others see the values read-only with "Managed by the operator". Contains:
- Repository and issue tracker (display-only once saved)
- Brain provider and brain read-only toggle
- Pipeline/CI provider
- Stack labels (pick the quality gates and reviewers, no agent), with a label preview
- Agent routing: the repository's own route per task type, saved with its own button. A task type without a row inherits the global routing. Others see the resolved route per task type (see [Agent Routing](agent-routing.md#repository-rows))
- Enabled toggle

**Behaviour card** — how the pipeline works on the repository. Editable by `admin` on the template's project (or a global admin). Contains:
- Template name (must be unique within its project)
- Workflow switches: Implementation, PR Review, Decomposition, Housekeeping, and Triage (only a global admin can change it; a project admin sees its state)
- Housekeeping concurrency limit and stale-branch cleanup (shown only when Housekeeping is on)
- Steering instructions, setup steps, secrets (write-only — stored values are never displayed), and commit blacklist

Both cards have a Save button. Changes apply from the next poll cycle. The page header also exposes the dispatch buttons (Browse issues, Browse pull requests, Browse epics) and the "Scan for refactorings" button (requires `operator` on the template's project), matching the Pipelines page dispatch controls but scoped to the single template.
