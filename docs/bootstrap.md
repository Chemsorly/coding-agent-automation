# Bootstrap Guide

How to set up a fresh Kubernetes deployment or migrate configuration from an existing instance.

<!-- Spec 045 Task 8b: config import/export endpoints moved to the API service (port :8080). -->

## Scenario A — Fresh Install

1. Deploy the Helm chart:
   ```bash
   helm install coding-agent ./helm/coding-agent-automation \
     --set database.host=postgres.coding-agent.svc.cluster.local \
     --set database.auth.existingSecret=postgres-secret \
     --set signalr.redis.connectionString=<redis-host>:6379 \
     --set 'agentNetworkPolicy.clusterCidrs={<pod-cidr>,<service-cidr>}'
   ```

   Without Redis, set `api.replicas=1` instead of `signalr.redis.connectionString` (the web UI never needs Redis).

   > **`secrets.agentApiKey` is optional.** When omitted, the chart auto-generates a cryptographically secure key on first install via a pre-install hook Job and stores it in the chart-managed Secret. The generated key is preserved across upgrades (the hook never changes an existing key). To use your own key, add `--set secrets.agentApiKey="$(openssl rand -hex 32)"`.
   >
   > To retrieve the auto-generated key after install:
   > ```bash
   > kubectl get secret <release>-coding-agent-automation -n <ns> \
   >   -o jsonpath='{.data.agent-api-key}' | base64 -d
   > ```

2. Open the web UI. A first-run banner will appear linking to the Pipelines page, where you add repositories.

   > **First-startup seeding:** On first boot against an empty database, the API automatically creates the Default project and seeds the default reviewer configurations. No manual action is required.

4. Configure the two areas:
   - Go to **Settings** and configure, in this order: Agents → Profiles (the job template and the tool's settings), Agents → Routing (the default route: profile, model and effort), Quality → Quality gates and Reviewers, and, if you want one, a brain under Connections → Repositories
   - Go to **Pipelines** and choose **Add repository**. One form connects the repository, its issue tracker and CI, and creates the agent labels. It shows the permissions the GitHub App or GitLab token needs (see [Required Permissions](deployment.md#required-permissions)).

   Until the default route is set, work is queued but waits ("No agent route for Implementation — set it in Settings → Agents → Routing" on the Work page); it starts once the route is saved. See [Agent Routing](agent-routing.md).

5. Start a run from the Pipelines page, or start the pipeline loop to process `agent:next` issues automatically.

   > **Several teams?** Create a project per team in Settings → Projects and give the team a project admin in the Helm values. The team then adds its own repositories (see [Authentication — What a project admin can do](authentication.md#what-a-project-admin-can-do)). Without projects, everything stays in the Default project.

---

## Scenario B — Migrate from an Existing Instance (HTTP export/import)

Use the HTTP API to export configuration from the old instance and import it into the new one.

> ⚠️ **`POST /api/config/import` is destructive:** it replaces the whole configuration with the bundle's in one transaction; run history, work items and consolidation data are kept. What it clears and validates is listed in [HTTP API Reference — POST /api/config/import](api-reference.md#post-apiconfigimport).

> **Authentication:** Both endpoints require the `Authorization: Bearer <OPERATOR_API_KEY>` header with the operator-tier key. Agent pod keys (derived keys) are rejected with HTTP 403. Use the master key from `secrets.agentApiKey` in your Helm values for bootstrap operations. See [Authentication](#authentication) below.

### Step 1 — Export from the old instance

```bash
curl -H "Authorization: Bearer $OPERATOR_API_KEY" \
  -o pipeline-config-export.json \
  https://old-instance:8080/api/config/export
```

The response is a JSON file download (`pipeline-config-export.json`) containing all configuration as a single bundle. **Provider secrets (Settings and Secrets dictionary values) are exported unredacted** — the bundle contains live credentials. This is intentional: the import endpoint writes the bundle verbatim, so a redacted export would restore every credential as `"****"` and silently break every provider. The endpoint is operator-tier gated; the UI warns before download.

> **Security note:** Treat the export file as a secret. Delete it after a successful import. Do not commit it to version control. If you need to archive it, encrypt it at rest.

### Step 2 — Import into the new instance

The import endpoint accepts a `multipart/form-data` POST with a single form field named `file`:

```bash
curl -X POST \
  -H "Authorization: Bearer $OPERATOR_API_KEY" \
  -F "file=@pipeline-config-export.json" \
  https://new-instance:8080/api/config/import
```

On success, the response body is:

```json
{
  "success": true,
  "message": "Imported: 2 providers, 1 profiles, 1 quality gates, 1 reviewers, 1 projects, 1 templates"
}
```

On validation failure, HTTP 400 is returned with an error message and nothing is imported; the conditions are listed in [HTTP API Reference — POST /api/config/import](api-reference.md#post-apiconfigimport).

A bundle exported before agent routing (with agent provider configs and label-matched profiles) is converted during the import, as the upgrade converts the stored configuration: see the agent routing upgrade note in [Deployment](deployment.md).

### Authentication

Both endpoints require the `Authorization: Bearer <OPERATOR_API_KEY>` header. The operator API key is the master key set via the `secrets.agentApiKey` Helm value (or the `AGENT_API_KEY` environment variable in the API pod). Agent-derived keys — held by agent pods — receive HTTP 403 on these endpoints (Tier 2 enforcement per Spec 042 Req 6.5).

See [HTTP API Reference](api-reference.md) for full endpoint details.

---

## Bundle Format

The bundle's fields, which of them hold serialized JSON strings, and a full example are in [HTTP API Reference — GET /api/config/export](api-reference.md#get-apiconfigexport).
