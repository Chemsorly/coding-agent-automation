# Projects — Internal Details

Internal reference for project system implementation specifics.

## Migration Behavior

On every startup, the API startup seed step creates the Default project row if absent and calls `ClaimOrphanedTemplatesAsync` to reparent any orphaned templates:

```mermaid
flowchart TD
    A[Startup] --> B{Default project exists?}
    B -->|No| D[Insert Default project row]
    B -->|Yes| C[Keep it]
    D --> E[Seed default reviewer configurations if the table is empty]
    C --> E
    E --> F[Move templates whose project row is missing to Default]
```

The migration is idempotent — running it multiple times produces the same result.

## Membership

Each template row (`PipelineJobTemplates.ProjectId`) records its project, and that is the only record of membership. `PipelineProject.TemplateIds` is filled from it when projects are loaded, ordered by `TemplateOrder` (name ignoring case, then exact name, then ID), and ignored when a project is saved. Moving a template changes one row.

## Connection Ownership

`ProviderConfigs.ProjectId` names the project that owns a connection (`ProviderConfig.OwnerProjectId`); null means global. The column has no foreign key, so a connection whose project is gone stays and can be used by nobody ("Unknown project").

- **The use rule** (`ConnectionUseRules`) runs on every save of a template, a project's epic tracker, a move and a change of owner. It checks only the fields that change.
- **One change at a time:** every route that writes connections, owners, or the templates and projects that name them takes the lock `connection-bindings` (`ConnectionLock`, a PostgreSQL advisory lock), because the rule reads one row and the save writes another. After 10 seconds the request is answered with `409`. Creating a job takes it too: a move or a change of owner is either saved before the job's connections are checked, or finds the job and is refused.
- **The owner is written only by its own operation.** A normal save keeps the stored owner, so a browser tab or an API replica of the previous release cannot turn a project connection into a global one.
- **Moves and deletes:** `MoveTemplateAsync` moves the connections of the template with it, and `DeleteProjectAsync` gives the project's connections to the Default project, each in one database save.
- **Jobs** (`JobConnectionCheck`): a work item is refused (`422` on `POST /api/work-items`) when its repository has a template in another project but none in its own, or when one of its connections belongs to another project. The check runs when a job is created, dispatched by hand, dispatched again or queued again, and before any label changes. A dispatch by hand or again is also refused when the repository was removed. A running job is covered by the refusal to change an owner while an open job uses the connection.
- **Review of a global brain:** the job has no project and no template, so everything that resolves settings, routes and secrets uses the global ones.

## Pipeline Loop Integration

The pipeline loop iterates projects instead of reading templates directly from the global config:

```
foreach project in enabled projects (ordered by name, ordinal comparison):
    foreach template in project.TemplateIds (ordered by name):
        if template.Enabled:
            apply project settings overrides
            poll for work (issues, PRs, epics)
```

- Disabled projects skip all templates within them
- Template ordering within a project determines poll priority
- Templates and connections of a deleted project move to the Default project; the startup repair (`ClaimOrphanedTemplatesAsync`) also moves templates whose project row is missing

## Observability Tags

Pipeline runs carry project metadata for filtering:

| Field | Source | Description |
|-------|--------|-------------|
| `ProjectId` | `PipelineRun.ProjectId` | Project GUID (set at dispatch) |
| `ProjectName` | `PipelineRun.ProjectName` | Human-readable name |
| OpenTelemetry tag | `pipeline.project_id` | On the root span of a pipeline run (`ExecutePipeline`), on `CreatePullRequest` and on the spans that most steps start (for example `AnalyzeIssue`, `RunQualityGates`). Not on the `Step …` wrapper spans, on nested spans such as `QualityGate.Tests` and `WaitForCi`, or on consolidation runs |
| OpenTelemetry tag | `pipeline.project_name` | On the same spans as `pipeline.project_id` |
| Metric dimension | `pipeline.project_name` | On `pipeline.run.outcomes` only, next to `run_type`, `outcome`, `failure_reason`, `provider` and `model`. The token and cost counters (`pipeline.run.tokens`, `pipeline.run.cost_usd`) are tagged by `run_type`, `phase`, `provider` and `model`, and no metric has `pipeline.project_id` |

## Data Flow (Mono-Repo)

```mermaid
flowchart LR
    Global[Global config, PipelineConfig table] --> Resolve[Settings Resolution]
    Project[Project overrides] --> Resolve
    Resolve --> Run[PipelineRun with merged settings]
```
