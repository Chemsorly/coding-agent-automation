# Pipeline Projects

Projects group related Pipeline Job Templates together and provide per-project behavioral settings. A project gives operators fine-grained control over how different repositories are processed — different prompts, timeouts, retry policies, and review configurations — without editing the global pipeline config.

See also: [Configuration](configuration.md) for global pipeline settings, [Pipeline Orchestration](pipeline-orchestration.md) for the execution state machine, and [Issue Workflows](github-issue-workflows.md) for label-driven interactions.

## Why Projects?

Without projects, all templates share one global configuration. A Java repository and a .NET repository use the same prompts, the same timeouts, and the same code review settings. Projects solve this by introducing a grouping layer with per-project overrides:

- **Mono-repo setups** use a single project to group templates and apply shared settings (e.g., longer timeouts for a slow-building monolith)
- **Multi-repo setups** use a project with a centralized epic tracker (`EpicIssueProviderId`) to decompose high-level requirements into repository-specific issues
- **Several teams** get a project each. A team's project admins add their own repositories, trackers, CI and brains, which only their project can use (see [Connections of a Project](#connections-of-a-project))

Projects are optional. Without projects of your own, everything is global: every repository is in the Default project, every connection is a global connection, and the pages ask nothing about projects.

Projects separate teams that work together. They are no boundary between tenants that must not trust each other: all projects share the agents, their credentials and capacity, every project admin can use every global brain, and what a repository contains runs next to the credentials of its agent (see [Authentication — What a project admin can do](authentication.md#what-a-project-admin-can-do)).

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
4. **Connections** — credentials and the project that owns them; the repository settings (labels, secrets, setup steps, steering, blacklist) are on the template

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
- **Contains:** the templates that belong to no existing project. Startup moves such templates here, and so does deleting a project, which also moves the project's connections here
- **Cannot be deleted** — attempting to delete returns an error

The Default project behaves like any other project: you can rename it, disable it, override settings, and move templates in or out. It cannot be deleted, and as it holds templates that belong to no product, the settings page offers it no project review. It takes no role bindings, so only the global admin manages its repositories. Connections added for one of its repositories are global. Connections can be managed on its own Pipelines tab only while it owns one, after a project was deleted or a repository with project connections was moved here.

## Connections of a Project

A connection holds the credentials and the address of a repository, an issue tracker, a CI system or a brain. It is one of two things:

| | Global connection | Project connection |
|---|---|---|
| Managed by | The global admin, in Settings → Connections | The project's admins on the project's Pipelines tab, and the global admin |
| Can be used by | Every project. Project admins can select global brains; only a global admin can select another kind of global connection | Only the project that owns it |

**The rule for every use:** the repository, issue tracker, CI and brain of a template, and the epic tracker of a project, must exist, be of the right kind, and be global or belong to the same project. A save, a move or a change of owner that breaks this is refused. Disabled templates and projects count too. Only what changes is checked, so an old broken template can still be switched off or repaired.

**Adding and changing (project admins).** The API checks a connection before it is saved and refuses it when the check fails:

- The credentials must have write access, not only reach a public repository. A repository needs pushes and pull requests, an issue tracker needs write access to issues (on GitLab at least the role Developer), a brain needs pushes to its base branch. A GitLab token also needs its scope: `api`, or `read_api` for CI (GitLab before 15.5 does not tell the scopes, so they are not checked there).
- The server must be `https://api.github.com`, `https://gitlab.com`, or a server the global admin listed (see [Allowed Servers](configuration.md#allowed-servers)).
- A stored credential only works for the target it was entered for. To point a connection at another repository, server or app, or a brain at another branch, enter the credentials again.
- A project has at most one connection of a kind to the same target. The one-repository and one-tracker rules of [Template Rules](#template-rules) apply too.

The global admin is not limited to the listed servers, and a missing right is only noted, not refused.

**Same as repository.** The "Add pipeline" form offers this for the issue tracker and for CI. It creates a connection of its own with a **copy** of the repository connection's credentials. When you replace a key, replace it in each of them.

**Changing the owner (global admin).** Two places change it:

- On the repository page, **Let the project manage this repository** gives the repository, issue tracker and CI connection to the project in one step.
- In Settings → Connections, the **Scope** of each connection is "Global" or a project. The column appears once there is a second project or a connection with an owner. The lists are grouped: the global connections, then those of each project. With a project chosen at the top, its connections come first, then the global ones, and those of other projects are left out. A connection whose project no longer exists is always listed, under "Unknown project".

Giving a connection to a project is refused while another project, or a queued or running job outside that project, uses it. The refusal names the uses, and nothing changes. Making a brain global shows it to everybody: every project can then select it and read what it holds. A connection whose project no longer exists shows "Unknown project" and can be used by nobody until it gets another owner.

> **Taking a repository back means taking all its connections.** Copies the team made with "Same as repository" keep the key. Give each repository its own app or token, and replace the key when a team should lose access.

**Deleting.** A connection cannot be deleted while a template, an epic tracker, or a queued or running job uses it. Removing a pipeline keeps its connections; the project's Pipelines tab then lists them under "Connections no pipeline uses", and a new pipeline can use them.

## Template Management

Every template belongs to exactly one project. There is no "unassigned" state. The template records its project, and that is the only record of membership.

### Template Rules

A template binds one repository to one implementation tracker. Among **enabled** templates:

- a repository belongs to one template, whichever connection names it: two connections to the same repository count as one;
- an issue tracker belongs to one template, in the same way;
- a name is unique within its project, ignoring case, because a project epic routes each sub-issue by template name.

Saving or moving an enabled template that breaks a rule is refused with the reason. Disabled templates are not checked, so one of two conflicting templates can always be switched off. These rules apply across all projects. A project admin who cannot see the other project only reads "This repository is already connected in another project. Ask a global admin." A project admin's change of a connection is checked the same way. A global admin's change is not refused; if the connection then names the repository or tracker of another template, the **Pipelines** page lists the conflict.

A project's epic tracker may also be the tracker of one of its own templates. Two projects cannot have the same epic tracker, also not through two connections, and a project admin cannot use a tracker that another project already uses.

A saved template keeps its repository and issue tracker. Clicking the template name on the Pipelines page, or "Edit pipeline" on the project's Pipelines tab, opens the template's **repository page** (`/pipelines/{templateId}`), which holds everything about one repository split into two cards: the **Binding card** (what the repository uses: connections, brain, labels, enabled) and the **Behaviour card** (how the pipeline works: name, workflow switches, steering, setup steps, secrets, blacklist). Changes made on the repository page take effect from the next poll cycle. The template keeps its id and therefore its run and consolidation history. To bind another repository or tracker, add a new repository.

Templates saved before these rules were enforced keep working. The **Pipelines** page lists any conflicts above the template table, and an enabled template that is part of one cannot be saved until the conflict is fixed, for example by disabling, moving or removing the other template.

### Moving Templates Between Projects

Templates can be moved between projects with the "Move to…" action, on the project's **Pipelines** tab. Only the global admin can move one. When a template moves:

- Its project changes, so it leaves the source project's list and appears in the destination project's list
- The project connections it uses move with it; global connections stay global
- The template itself is unchanged — only project ownership moves

The move is refused, and nothing changes, when:

- an enabled template in the destination project already has the same name;
- another repository or the epic tracker of the old project also uses one of the connections that would move. The refusal says what to change first, typically "Choose another brain for this repository first.";
- a queued or running job of the old project uses the repository.

After a move, a change of owner or a removal, nothing old runs with the connections: a re-dispatch of an earlier run and a re-run of a stored triage are refused, and the text says why. The issue in the tracker keeps its labels, because the tracker may belong to another project now.

### Deleting a Project

When a non-Default project is deleted:

1. All templates in that project, and all connections it owns, are moved to the Default project
2. The project record is removed from the database

This ensures no template and no connection is ever orphaned. A connection never becomes global on its own.

### Template Ordering

Templates within a project are ordered by name, ignoring case. There is no manual order. The order determines:

- **Poll sequence:** Templates are polled in this order within each project
- **Cross-project ordering:** Projects are sorted by name with an ordinal comparison (uppercase letters sort before lowercase), then templates within each project by name, ignoring case
- **Project epic executor:** The first enabled template with `DecompositionEnabled` runs the project's epics and their epic reviews (the epics in its `EpicIssueProviderId` tracker). To choose it, rename it or enable decomposition only on that template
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
2. Add all three repositories (frontend, backend, shared-libs)
3. Set the epic tracker (`EpicIssueProviderId`) to your Polarion connection
4. Configure decomposition settings as needed

### How It Works

```mermaid
flowchart TD
    A[Poll Cycle] --> B[Project has EpicIssueProviderId?]
    B -->|Yes| C[Poll Polarion for<br/>agent:epic / agent:epic-approved<br/>and epics awaiting review]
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

The example below shows the text of phase 2 (sub-issue generation):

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

In phase 1 the file asks for the plan's `Repository` column instead, and in an epic review for the `repository` field of each missing part.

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
- **Project admins** set up and manage their project on its own page at `/projects/{id}`: repositories, connections, overrides, secrets and more. This page is also reachable from the "Project settings" link in the sidebar navigation (shown when a project is selected and the user is `admin` on it) and from the project nodes in the Settings tree.

### Project Switcher

The switcher at the top chooses one project or "All projects". The lists of Overview, Work, Runs, Triage, Attention, Insights, Knowledge and Pipelines then show that project only. On a project page, choosing another project opens the same tab of that project; opening the page of another project moves the switcher along, unless it is on "All projects". In Settings, the connection lists show the connections of the chosen project and the global ones; the other sections apply to every project and link to the settings of the chosen one. Fleet and Consolidation always span all projects.

### Project Page

The project page at `/projects/{id}` requires `admin` on the project. It has seven tabs; a link can open one with `?tab=`, for example `/projects/{id}?tab=pipelines`. Access to each tab's controls depends on the role:

| Tab | Project admin (`admin` on the project) | Global admin only |
|-----|---------------------------------------|-------------------|
| **Overview** | Name, description, epic tracker (one the project owns, or none) — Save button | Enabled toggle, a global tracker as epic tracker |
| **Secrets** | Edit secrets — Save button | — |
| **Settings** | Steering instructions; the overrides: the list holds only what the project overrides, **Add override** offers every other setting with its global value, and "Remove" goes back to it — Save button | Overriding Brain Consolidation Review Enabled and Brain Read-Only |
| **MCP Servers** | Add/edit/remove MCP servers — Save button | — |
| **Pipelines** | Each pipeline with its repository, issue tracker, CI and brain. Add a pipeline; "Edit pipeline" opens its [page](#repository-page); remove one whose repository connection the project owns. For the connections the project owns: "Edit" (name, address and credentials), check, create the agent labels of a tracker. Below: the project's brains (start a review, delete) and the connections no pipeline uses | Move a pipeline, remove any; change the owner of a connection (in Settings → Connections) |
| **Notifications** | Add, edit, test and remove Teams or Discord destinations and the project's message templates — Save button | — |
| **Project Review** | Edit reviewer instructions — Save button | — |

Destination URLs are never shown again after saving (they are secrets); leave **** to keep a URL. Global destinations come from the Helm values and are not listed here.

Users with only `operator` or `readonly` on the project see "Project not found": the page shows the project's prompts, steering and MCP servers, which stay with its admins. Secret values are never shown to any user; only the key names are displayed. The Default project has no Project Review tab.

The API checks every save, so a request sent around the page changes no more than the page allows. When a project admin saves their project, the API reloads the stored project and keeps its `Enabled`, `EpicIssueProviderId`, `BrainReadOnly` and `BrainConsolidationReviewEnabled`; the page saves their epic tracker with a request of its own, which accepts only a tracker the project owns. When a project admin saves a repository's Behaviour card, the API takes only the card's fields and keeps every other field of the stored template, such as the Binding card and the repository routes. A project admin can't create a project, or save another project's (`404`).

An epic tracker that the global admin set stays until it is changed. A project admin who changes it cannot select it again; the page says so first.

The **Pipelines** page groups templates by project with project name headers. Everyone who administers the selected project has an **Add pipeline** button there. The page is for running pipelines: switches, loop status and manual dispatch. "Set up connections" in a project's header opens the project's Pipelines tab, where a pipeline is moved or removed and its connections are managed. The template name in each row opens the template's **repository page** (`/pipelines/{templateId}`). Projects with `EpicIssueProviderId` set show a puzzle icon (tooltip "Cross-repo epic decomposition configured").

### Adding a Repository

In the web UI a pipeline job template is called a **pipeline**: a repository with its issue tracker, CI, brain and settings. **Add pipeline** (on the project's Pipelines tab and on the Pipelines page) opens one form, at `/projects/{id}/pipelines/new`, for all of it:

1. **Repository, issue tracker and CI** — each part is a new connection or one that exists. Issue tracker and CI start as "Same as repository", which copies its credentials. They can also be on another provider, and CI can be "None: agents run only the local checks". Each part lists the permissions its app or token needs. When tracker and repository are on different providers, issues are not closed automatically when the change is merged.
2. **Create the agent labels in the tracker** — on by default. If that fails, the pipeline is added all the same and the page says so; "Create labels" at the tracker on the project's Pipelines tab repeats it. The polling loop also creates [the labels a pipeline needs](github-issue-workflows.md#which-labels-a-repository-gets).
3. **Settings: display name, stack labels, brain and workflow switches** — while you type stack labels, the form shows which quality gates and reviewers they pick; a project admin sees their names here, not what they run. The brain is optional: a global one, one of the project, or none. Everything else is set on the repository page.

Saving checks every new connection and shows the result at its part. Either everything is stored or nothing.

A global admin can also choose existing global connections, and decides who manages the new ones: the global admin (preselected) or the project. An existing repository connection decides for its copies: they get the same owner. New connections in the Default project are global, and the form does not ask.

A repository that a project admin adds is worked on at once, with the global agent routes. No global admin has to approve it.

### Repository Page

Each pipeline job template has its own repository page at `/pipelines/{templateId}`, reachable by clicking the template name on the Pipelines page or "Edit pipeline" on the project's Pipelines tab. The page is split into two cards:

**Binding card** — what the repository uses. Editable by `admin` on the template's project (or a global admin), except where noted; others see the values read-only. Contains:
- Repository and issue tracker (display-only once saved). "Connection ›" leads to where the connection is edited: the project that owns it, or Settings
- "Let the project manage this repository", for the global admin, while the repository uses global connections and is not in the Default project
- Brain and brain read-only toggle: any global brain, any brain the project owns, or none
- CI: one the project owns, or none. A global one that a global admin selected stays until it is changed; a project admin cannot select it again
- Stack labels (pick the quality gates and reviewers, no agent). The global admin sees a label preview, a project admin the names of the labels in use
- Enabled toggle: a project admin can switch it only when the project owns both the repository and the tracker connection; otherwise it reads "Managed by the global admin"
- Agent routing, for the global admin: the repository's own route per task type, saved with its own button. A task type without a row inherits the global routing. Others see the resolved route per task type (see [Agent Routing](agent-routing.md#repository-rows))

**Behaviour card** — how the pipeline works on the repository. Editable by `admin` on the template's project (or a global admin). Contains:
- Template name (must be unique within its project)
- Workflow switches: Implementation, PR Review, Decomposition, Housekeeping, and Triage (like Enabled, a project admin can change it only when the project owns the repository and the tracker connection)
- Housekeeping concurrency limit and stale-branch cleanup (shown only when Housekeeping is on)
- Steering instructions, setup steps, secrets (write-only — stored values are never displayed), and commit blacklist

Both cards have a Save button. Changes apply from the next poll cycle. The page header also exposes the dispatch buttons (Browse issues, Browse pull requests, Browse epics) and the "Scan for refactorings" button (requires `operator` on the template's project), matching the Pipelines page dispatch controls but scoped to the single template.
