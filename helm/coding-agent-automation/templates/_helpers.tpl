{{/*
Expand the name of the chart.
*/}}
{{- define "coding-agent-automation.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Create a default fully qualified app name.
*/}}
{{- define "coding-agent-automation.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{/*
Create chart name and version as used by the chart label.
*/}}
{{- define "coding-agent-automation.chart" -}}
{{- printf "%s-%s" .Chart.Name .Chart.Version | replace "+" "_" | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Common labels
*/}}
{{- define "coding-agent-automation.labels" -}}
helm.sh/chart: {{ include "coding-agent-automation.chart" . }}
{{ include "coding-agent-automation.selectorLabels" . }}
{{- if .Chart.AppVersion }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
{{- end }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{/*
Selector labels
*/}}
{{- define "coding-agent-automation.selectorLabels" -}}
app.kubernetes.io/name: {{ include "coding-agent-automation.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{/*
Affinity of a control-plane Deployment. Accepts a dict with "values" (the component's values), "component" (its
app.kubernetes.io/component label) and "root". The component's affinity value wins. Without one, several replicas prefer
different nodes: a soft rule, so no pod stays Pending on a cluster with fewer nodes than replicas.
*/}}
{{- define "coding-agent-automation.affinity" -}}
{{- if .values.affinity -}}
affinity:
  {{- toYaml .values.affinity | nindent 2 }}
{{- else if gt (int .values.replicas) 1 -}}
affinity:
  podAntiAffinity:
    preferredDuringSchedulingIgnoredDuringExecution:
      - weight: 100
        podAffinityTerm:
          labelSelector:
            matchLabels:
              {{- include "coding-agent-automation.selectorLabels" .root | nindent 14 }}
              app.kubernetes.io/component: {{ .component }}
          topologyKey: kubernetes.io/hostname
{{- end }}
{{- end }}

{{/*
Tag of one of the four service images. Accepts a dict with "name" (the image's tag prefix, e.g. coding-agent-api),
"tag" (the tag from the values) and "root". An explicit tag wins. Without one, a released chart runs the images of
its own version (<name>-<appVersion>), and the chart in the repository, whose appVersion is "local", runs
<name>-latest.
*/}}
{{- define "coding-agent-automation.imageTag" -}}
{{- if .tag -}}
{{- .tag -}}
{{- else if eq .root.Chart.AppVersion "local" -}}
{{- printf "%s-latest" .name -}}
{{- else -}}
{{- printf "%s-%s" .name .root.Chart.AppVersion -}}
{{- end -}}
{{- end }}

{{/*
ServiceAccount name
*/}}
{{- define "coding-agent-automation.serviceAccountName" -}}
{{- if .Values.serviceAccount.create }}
{{- default (include "coding-agent-automation.fullname" .) .Values.serviceAccount.name }}
{{- else }}
{{- default "default" .Values.serviceAccount.name }}
{{- end }}
{{- end }}

{{/*
Secret name — either existing or chart-managed
*/}}
{{- define "coding-agent-automation.secretName" -}}
{{- if .Values.existingSecret }}
{{- .Values.existingSecret }}
{{- else }}
{{- include "coding-agent-automation.fullname" . }}
{{- end }}
{{- end }}

{{/*
URL that agent pods use to reach the Pipeline API (injected as ORCHESTRATOR_URL).

Only the Pipeline API builds agent Job specs:
  - work-item and consolidation pods, via DispatchLifecycleService
  - model-fetch pods, via ModelFetchJobService
  - chat pods, via ChatJobDispatcher

The API is the sole host of /hubs/agent and /api/work-items/* from Spec 044 onward, so this
must never resolve to the web Service — agent pods pointed there fail to connect to
the hub and cannot fetch their assignment.
*/}}
{{- define "coding-agent-automation.agentOrchestratorUrl" -}}
{{- if .Values.api.serviceUrl -}}
{{- .Values.api.serviceUrl -}}
{{- else if .Values.api.baseUrl -}}
{{- .Values.api.baseUrl -}}
{{- else -}}
{{- printf "http://%s-api.%s.svc.cluster.local:%d" (include "coding-agent-automation.fullname" .) .Release.Namespace (.Values.api.service.port | int) -}}
{{- end -}}
{{- end }}

{{/*
Base URL that in-cluster components (web, Job Controller) use to reach the
Pipeline API over HTTP. Honours api.baseUrl so an externally deployed API
(api.enabled=false) is reachable, and otherwise derives the in-cluster Service URL.
*/}}
{{- define "coding-agent-automation.apiBaseUrl" -}}
{{- if .Values.api.baseUrl -}}
{{- .Values.api.baseUrl -}}
{{- else -}}
{{- printf "http://%s-api.%s.svc.cluster.local:%d" (include "coding-agent-automation.fullname" .) .Release.Namespace (.Values.api.service.port | int) -}}
{{- end -}}
{{- end }}

{{/*
Secret env vars injected into every component:
  AGENT_API_KEY           — required for API authentication
  OTEL_EXPORTER_OTLP_HEADERS — optional telemetry auth header

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.secretEnv" . | nindent 12 }}
*/}}
{{- define "coding-agent-automation.secretEnv" -}}
- name: AGENT_API_KEY
  valueFrom:
    secretKeyRef:
      name: {{ include "coding-agent-automation.secretName" . }}
      key: agent-api-key
{{ include "coding-agent-automation.otelHeadersEnv" . }}
{{- end }}

{{/*
The optional OTLP exporter headers from the release Secret. The web pod gets only these: it calls the
API as the signed-in user and holds no agent API key (spec 051 4.1).
*/}}
{{- define "coding-agent-automation.otelHeadersEnv" -}}
- name: OTEL_EXPORTER_OTLP_HEADERS
  valueFrom:
    secretKeyRef:
      name: {{ include "coding-agent-automation.secretName" . }}
      key: otel-headers
      optional: true
{{- end }}

{{/*
OpenTelemetry env vars. Accepts a dict with "serviceName", "deploymentName", and "root" keys.
Renders OTEL_SERVICE_NAME, OTEL_EXPORTER_OTLP_ENDPOINT, OTEL_EXPORTER_OTLP_PROTOCOL,
K8S_NAMESPACE_NAME (Downward API), K8S_POD_NAME (Downward API), and OTEL_RESOURCE_ATTRIBUTES.
OTEL_EXPORTER_OTLP_HEADERS is handled by secretEnv.

The Downward API env vars (K8S_NAMESPACE_NAME, K8S_POD_NAME) are emitted BEFORE
OTEL_RESOURCE_ATTRIBUTES so that Kubernetes $(VAR_NAME) substitution resolves them correctly —
K8s only resolves $(VAR) references to variables defined earlier in the same env list.

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.otelEnv" (dict "serviceName" "coding-agent-api" "deploymentName" "my-release-api" "root" .) | nindent 12 }}
*/}}
{{- define "coding-agent-automation.otelEnv" -}}
- name: OTEL_SERVICE_NAME
  value: {{ .serviceName | quote }}
- name: OTEL_EXPORTER_OTLP_ENDPOINT
  value: {{ .root.Values.otel.endpoint | quote }}
- name: OTEL_EXPORTER_OTLP_PROTOCOL
  value: {{ .root.Values.otel.protocol | quote }}
- name: K8S_NAMESPACE_NAME
  valueFrom:
    fieldRef:
      fieldPath: metadata.namespace
- name: K8S_POD_NAME
  valueFrom:
    fieldRef:
      fieldPath: metadata.name
{{- $userAttrs := .root.Values.otel.resourceAttributes | trimSuffix "," }}
- name: OTEL_RESOURCE_ATTRIBUTES
  # TODO: The value is composed inside a raw YAML double-quoted string. If otel.resourceAttributes
  # contains YAML-special characters (colons, hash signs, leading/trailing whitespace) the rendered
  # YAML will be syntactically invalid and the deployment will fail. Switching the entire value to
  # use Helm's YAML-safe quoting would fix this, but the composed string also
  # contains Kubernetes $(VAR_NAME) substitution tokens which must not be Helm-quoted away.
  # A safe approach: validate that otel.resourceAttributes only contains OTel-legal characters
  # (alphanumeric, '.', '_', '-', '=', ',') via a regex or document the constraint clearly.
  # See review finding (issue #2969).
  value: "{{ if .root.Values.otel.resourceAttributes }}{{ $userAttrs }},{{ end }}k8s.deployment.name={{ .deploymentName }},k8s.namespace.name=$(K8S_NAMESPACE_NAME),k8s.pod.name=$(K8S_POD_NAME)"
{{- end }}

{{/*
WorkDistribution env vars shared by api, jobcontroller, and web.
Renders all WorkDistribution__* keys as env list items.

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.workDistributionEnv" . | nindent 12 }}
*/}}
{{- define "coding-agent-automation.workDistributionEnv" -}}
- name: WorkDistribution__OrchestratorUrl
  value: {{ include "coding-agent-automation.agentOrchestratorUrl" . | quote }}
- name: WorkDistribution__AgentApiKeySecretName
  value: {{ include "coding-agent-automation.secretName" . | quote }}
- name: WorkDistribution__AgentServiceAccountName
  value: "{{ include "coding-agent-automation.fullname" . }}-agent"
- name: WorkDistribution__Namespace
  valueFrom:
    fieldRef:
      fieldPath: metadata.namespace
- name: WorkDistribution__OpencodeConfigSecretName
  value: {{ include "coding-agent-automation.secretName" . | quote }}
- name: WorkDistribution__ClaudeAuthSecretName
  value: {{ include "coding-agent-automation.secretName" . | quote }}
- name: WorkDistribution__JobTemplatesPath
  value: "/app/config/job-templates.yaml"
- name: WorkDistribution__MaxConcurrentAgents
  value: {{ .Values.workDistribution.maxConcurrentAgents | default 0 | quote }}
{{- /* TODO [WARNING]: The Dispatch__* env vars
     below are injected into the API container but the WorkItemDispatchService that consumed them was
     removed in issue #2547. The API no longer starts a dispatch background loop, so these values are
     dead configuration for the API container (they are still used by the Scheduler, which sources
     them via its own env block in scheduler-deployment.yaml). The dead env vars are harmlessly ignored
     at runtime but may confuse operators into thinking the API still dispatches. Consider moving these
     to the Scheduler-only env block when the workDistributionEnv helper is next refactored. */}}
- name: WorkDistribution__Dispatch__RateLimitPerSecond
  value: {{ .Values.workDistribution.dispatch.rateLimitPerSecond | quote }}
- name: WorkDistribution__Dispatch__ChatJobMaxDurationSeconds
  value: {{ .Values.workDistribution.dispatch.chatJobMaxDurationSeconds | quote }}
- name: WorkDistribution__Dispatch__ChatPodConnectTimeoutSeconds
  value: {{ .Values.workDistribution.dispatch.chatPodConnectTimeoutSeconds | quote }}
- name: WorkDistribution__Dispatch__ChatTerminationGracePeriodSeconds
  value: {{ .Values.workDistribution.dispatch.chatTerminationGracePeriodSeconds | quote }}
- name: WorkDistribution__Dispatch__ChatIdleTimeoutSeconds
  value: {{ .Values.workDistribution.dispatch.chatIdleTimeoutSeconds | quote }}
- name: WorkDistribution__Dispatch__ChatReplicaCount
  value: {{ .Values.api.replicas | quote }}
{{- range $i, $pvc := (.Values.credentialPools).kiro | default list }}
- name: WorkDistribution__CredentialPools__Kiro__{{ $i }}
  value: {{ $pvc | quote }}
{{- end }}
{{- end }}

{{/*
SignalR Redis env var. Renders the env entry only when connectionString is set.

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.signalrEnv" . | nindent 12 }}
*/}}
{{- define "coding-agent-automation.signalrEnv" -}}
{{- if .Values.signalr.redis.connectionString }}
- name: SignalR__Redis__ConnectionString
  value: {{ .Values.signalr.redis.connectionString | quote }}
{{- end }}
{{- end }}

{{/*
Leader election lease name. Accepts a dict with "override", "suffix", and "root" keys.
Returns the override value if non-empty, otherwise "caa-<release>-<suffix>".

Usage:
  value: {{ include "coding-agent-automation.leaseName" (dict "override" .Values.jobController.leaderElection.dispatchLeaseName "suffix" "dispatch-lock" "root" .) }}
*/}}
{{- define "coding-agent-automation.leaseName" -}}
{{- if .override -}}
{{- .override | quote -}}
{{- else -}}
{{- printf "caa-%s-%s" .root.Release.Name .suffix | quote -}}
{{- end -}}
{{- end }}

{{/*
Spec 049 — authentication helpers.

generateAgentKey: the secret-init hook must create the agent API key Secret (no existingSecret,
no explicit secrets.agentApiKey). Returns "true" or "".
*/}}
{{- define "coding-agent-automation.generateAgentKey" -}}
{{- if and (not .Values.existingSecret) (not .Values.secrets.agentApiKey) }}true{{- end }}
{{- end }}

{{/*
JSON merge patch with the operator-supplied values for the agent Secret that the secret-init hook created, for example
{"data":{"claude-oauth-token":"<base64>"}}. It holds only keys whose value is set, never agent-api-key. Empty when the
hook does not manage that Secret (existingSecret or secrets.agentApiKey is set) or when no value is set.
*/}}
{{- define "coding-agent-automation.agentCredentialsPatch" -}}
{{- if include "coding-agent-automation.generateAgentKey" . -}}
{{- $values := dict "otel-headers" .Values.secrets.otelHeaders "opencode-config-content" .Values.secrets.opencodeConfigContent "claude-api-key" .Values.secrets.claudeApiKey "claude-oauth-token" .Values.secrets.claudeOauthToken -}}
{{- $data := dict -}}
{{- range $key, $value := $values -}}
{{- if $value -}}
{{- $_ := set $data $key (b64enc $value) -}}
{{- end -}}
{{- end -}}
{{- if $data -}}
{{- dict "data" $data | toJson -}}
{{- end -}}
{{- end -}}
{{- end }}

{{/*
Spec 051 — user-token helpers.

generateUserTokenKeys: no userToken.existingSecret, so the secret-init hook creates
<fullname>-web-user-token. Returns "true" or "".
*/}}
{{- define "coding-agent-automation.generateUserTokenKeys" -}}
{{- if not ((.Values.userToken | default dict).existingSecret) }}true{{- end }}
{{- end }}

{{/*
Name of the Secret that holds signing-key and data-protection-key.
*/}}
{{- define "coding-agent-automation.userTokenSecretName" -}}
{{- (.Values.userToken | default dict).existingSecret | default (printf "%s-web-user-token" (include "coding-agent-automation.fullname" .)) -}}
{{- end }}

{{/*
UserToken__SigningKey env entry for the two hosts that share it: the web host (signs) and the
Pipeline API (validates). No other workload receives it.

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.userTokenEnv" . | nindent 12 }}
*/}}
{{- define "coding-agent-automation.userTokenEnv" -}}
- name: UserToken__SigningKey
  valueFrom:
    secretKeyRef:
      name: {{ include "coding-agent-automation.userTokenSecretName" . }}
      key: signing-key
{{- end }}

{{/*
DataProtection__Key env entry for the web host only (spec 051 D10): the one key of its read-only
Data Protection ring, which protects the login cookie and antiforgery tokens on every replica.

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.dataProtectionKeyEnv" . | nindent 12 }}
*/}}
{{- define "coding-agent-automation.dataProtectionKeyEnv" -}}
- name: DataProtection__Key
  valueFrom:
    secretKeyRef:
      name: {{ include "coding-agent-automation.userTokenSecretName" . }}
      key: data-protection-key
{{- end }}

{{/*
The `auth.admin` values with defaults applied: enabled unless explicitly false.
*/}}
{{- define "coding-agent-automation.adminEnabled" -}}
{{- $admin := (.Values.auth | default dict).admin | default dict -}}
{{- if or (not (hasKey $admin "enabled")) $admin.enabled }}true{{- end }}
{{- end }}

{{/*
generateAdminPassword: the local admin is enabled and no existing Secret holds its password, so
the secret-init hook creates <fullname>-admin. Returns "true" or "".
*/}}
{{- define "coding-agent-automation.generateAdminPassword" -}}
{{- $admin := (.Values.auth | default dict).admin | default dict -}}
{{- if and (include "coding-agent-automation.adminEnabled" .) (not $admin.existingSecret) }}true{{- end }}
{{- end }}

{{/*
Name of the Secret that holds the local admin password.
*/}}
{{- define "coding-agent-automation.adminSecretName" -}}
{{- $admin := (.Values.auth | default dict).admin | default dict -}}
{{- $admin.existingSecret | default (printf "%s-admin" (include "coding-agent-automation.fullname" .)) -}}
{{- end }}

{{/*
Key of the admin password inside adminSecretName ("password" for the generated Secret).
*/}}
{{- define "coding-agent-automation.adminSecretKey" -}}
{{- $admin := (.Values.auth | default dict).admin | default dict -}}
{{- if $admin.existingSecret }}{{ $admin.existingSecretKey | default "password" }}{{ else }}password{{ end -}}
{{- end }}

{{/*
Spec 049: render-time validation of the auth values (the web host validates them again at startup).
*/}}
{{- define "coding-agent-automation.validateAuth" -}}
{{- $auth := .Values.auth | default dict -}}
{{- $oidc := $auth.oidc | default dict -}}
{{- $rbac := $auth.rbac | default dict -}}
{{- if and (not (include "coding-agent-automation.adminEnabled" .)) (not $oidc.enabled) }}
  {{- fail "auth: enable auth.admin or auth.oidc. The web UI requires a signed-in user and authentication cannot be turned off." }}
{{- end }}
{{- if $oidc.enabled }}
  {{- if not $oidc.issuer }}{{ fail "auth.oidc.enabled is true but auth.oidc.issuer is empty." }}{{ end }}
  {{- if not $oidc.clientId }}{{ fail "auth.oidc.enabled is true but auth.oidc.clientId is empty." }}{{ end }}
  {{- if not (($oidc.clientSecret | default dict).existingSecret) }}{{ fail "auth.oidc.enabled is true but auth.oidc.clientSecret.existingSecret is empty. Create a Secret with the client secret and reference it." }}{{ end }}
{{- end }}
{{- if ($auth.mcp | default dict).enabled }}
  {{- if not $oidc.enabled }}{{ fail "auth.mcp.enabled is true but auth.oidc.enabled is false. The MCP server signs people in through the OIDC provider; the local admin cannot use it." }}{{ end }}
  {{- $publicUrl := toString ((.Values.web | default dict).publicUrl | default "") }}
  {{- /* The web host compares the address as text and refuses an explicit default port (https :443, http :80) at startup. */}}
  {{- if or (not (regexMatch "^(https://[a-z0-9.-]+|http://(localhost|127\\.0\\.0\\.1))(:[0-9]+)?/?$" $publicUrl)) (regexMatch "^(https://.*:443|http://.*:80)/?$" $publicUrl) }}
    {{- fail (printf "auth.mcp.enabled is true but web.publicUrl is '%s'. Set it to the https address of the web UI in lower case, without a path and without the default port, for example https://caa.example.com. MCP clients and the identity provider need the exact address." $publicUrl) }}
  {{- end }}
{{- end }}
{{- range $i, $b := ($rbac.bindings | default list) }}
  {{- if $b.project }}
    {{- fail (printf "auth.rbac.bindings[%d] uses 'project', which is no longer supported. Bind the project by its ID with 'projectId'; the ID is shown on Settings → Projects → (project) → Overview." $i) }}
  {{- end }}
  {{- if $b.projectId }}
    {{- if not (regexMatch "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$" (toString $b.projectId)) }}
      {{- fail (printf "auth.rbac.bindings[%d] has projectId '%s', which is not a project ID." $i $b.projectId) }}
    {{- end }}
    {{- if eq (lower (toString $b.projectId)) "00000000-0000-0000-0000-000000000000" }}
      {{- fail (printf "auth.rbac.bindings[%d] binds the Default project. The Default project takes no project bindings; bind the role globally or move the repositories to a project." $i) }}
    {{- end }}
  {{- end }}
{{- end }}
{{- end }}

{{/*
Spec 059: render-time validation of web.publicUrl and notifications.destinations. The API checks each
destination's URL again at startup; the chart cannot, because the URL is in a Secret.
*/}}
{{- define "coding-agent-automation.validateNotifications" -}}
{{- $publicUrl := toString ((.Values.web | default dict).publicUrl | default "") -}}
{{- if and $publicUrl (not (regexMatch "^https?://[^/?#]+" $publicUrl)) }}
  {{- fail (printf "web.publicUrl '%s' is not an http(s) URL. Set the cockpit's public address, for example https://caa.example.com, or leave it empty." $publicUrl) }}
{{- end }}
{{- $known := list "run.failed" "run.needs_refinement" "run.pr_ready" "plan.ready" "triage.needs_you" "credential.paused" "credential.resumed" -}}
{{- $names := dict -}}
{{- range $i, $d := ((.Values.notifications | default dict).destinations | default list) }}
  {{- $name := toString ($d.name | default "") -}}
  {{- if not (regexMatch "^[a-z0-9][a-z0-9-]{0,39}$" $name) }}
    {{- fail (printf "notifications.destinations[%d]: name '%s' is invalid. Use 1 to 40 characters: lowercase letters, digits and '-', starting with a letter or digit." $i $name) }}
  {{- end }}
  {{- if hasKey $names $name }}
    {{- fail (printf "notifications.destinations[%d]: the name '%s' is used twice. Each destination needs its own name." $i $name) }}
  {{- end }}
  {{- $_ := set $names $name true }}
  {{- $type := toString ($d.type | default "") }}
  {{- if not (has $type (list "teams" "discord")) }}
    {{- fail (printf "notifications.destinations[%d] (%s): type '%s' is unknown. Use teams or discord." $i $name $type) }}
  {{- end }}
  {{- if not $d.existingSecret }}
    {{- fail (printf "notifications.destinations[%d] (%s): existingSecret is empty. Create a Secret that holds the webhook URL and name it here." $i $name) }}
  {{- end }}
  {{- $events := $d.events | default list }}
  {{- if not (kindIs "slice" $events) }}
    {{- fail (printf "notifications.destinations[%d] (%s): events must be a list, for example [run.failed, credential.paused]." $i $name) }}
  {{- end }}
  {{- range $e := $events }}
    {{- if not (has (toString $e) $known) }}
      {{- fail (printf "notifications.destinations[%d] (%s): event '%s' is unknown. Known events: %s." $i $name (toString $e) (join ", " $known)) }}
    {{- end }}
  {{- end }}
{{- end }}
{{- end }}

{{/*
Spec 059: notification settings for the Pipeline API pods only. WebUI__PublicUrl (when web.publicUrl is set) is
the cockpit address for "Open run" / "Open triage" links; each notifications.destinations entry becomes
Notifications__Destinations__<i>__* with the webhook URL from its Secret. Web, Scheduler and Job Controller pods
never get these.

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.notificationsEnv" . | nindent 12 }}
*/}}
{{- define "coding-agent-automation.notificationsEnv" -}}
{{- with (.Values.web | default dict).publicUrl }}
- name: WebUI__PublicUrl
  value: {{ . | quote }}
{{- end }}
{{- range $i, $d := ((.Values.notifications | default dict).destinations | default list) }}
- name: Notifications__Destinations__{{ $i }}__Name
  value: {{ $d.name | quote }}
- name: Notifications__Destinations__{{ $i }}__Type
  value: {{ $d.type | quote }}
- name: Notifications__Destinations__{{ $i }}__Url
  valueFrom:
    secretKeyRef:
      name: {{ $d.existingSecret | quote }}
      key: {{ $d.secretKey | default "url" | quote }}
{{- range $j, $e := ($d.events | default list) }}
- name: Notifications__Destinations__{{ $i }}__Events__{{ $j }}
  value: {{ $e | quote }}
{{- end }}
{{- end }}
{{- end }}

{{/*
Spec 062: the servers project admins may connect to, for the Pipeline API pods only. An entry with a scheme, a path or a
space would never match an address, so it fails the render.

Usage (inside an env: list, indented to 12):
  {{- include "coding-agent-automation.allowedServersEnv" . | nindent 12 }}
*/}}
{{- define "coding-agent-automation.allowedServersEnv" -}}
{{- $servers := (.Values.connections | default dict).allowedServers | default list -}}
{{- if not (kindIs "slice" $servers) }}
  {{- fail "connections.allowedServers must be a list, for example [gitlab.example.com]." }}
{{- end }}
{{- range $i, $server := $servers }}
{{- if not (regexMatch "^(\\[[0-9A-Fa-f:.]+\\]|[A-Za-z0-9]([A-Za-z0-9.-]*[A-Za-z0-9])?)(:[0-9]{1,5})?$" (toString $server)) }}
  {{- fail (printf "connections.allowedServers[%d]: '%s' is not a server. Use the host, or host:port, without https:// and without a path, for example gitlab.example.com." $i (toString $server)) }}
{{- end }}
- name: Connections__AllowedServers__{{ $i }}
  value: {{ $server | quote }}
{{- end }}
{{- end }}

{{/*
Where agent pods may send telemetry inside the cluster, as JSON: {"namespace":"<ns>","port":<port>},
or {} when no rule can be derived. Parsed with regexFind, not the built-in URL parser: the built-in
parser fails the render on a malformed URL, and a typo in otel.endpoint must not stop an upgrade.
agentNetworkPolicy.otel.namespace and agentNetworkPolicy.otel.port override what the URL says.
*/}}
{{- define "coding-agent-automation.agentOtelTarget" -}}
{{- $override := (.Values.agentNetworkPolicy | default dict).otel | default dict -}}
{{- $endpoint := (.Values.otel | default dict).endpoint | default "" | lower -}}
{{- $namespace := "" -}}
{{- $port := "" -}}
{{- $authority := regexFind "^https?://[a-z0-9.-]+(:[0-9]+)?(/.*)?$" $endpoint | regexFind "^https?://[^/]+" | trimPrefix "http://" | trimPrefix "https://" -}}
{{- if $authority -}}
  {{- $host := regexFind "^[^:]+" $authority -}}
  {{- $port = regexFind "[0-9]+$" (regexFind ":[0-9]+$" $authority) -}}
  {{- if not (regexMatch "^[0-9]+([.][0-9]+){3}$" $host) -}}
    {{- $labels := splitList "." $host -}}
    {{- if eq (len $labels) 1 -}}
      {{- $namespace = .Release.Namespace -}}
    {{- else if or (eq (len $labels) 2) (eq (index $labels 2) "svc") -}}
      {{- $namespace = index $labels 1 -}}
    {{- end -}}
  {{- end -}}
{{- end -}}
{{- $namespace = $override.namespace | default $namespace -}}
{{- $port = $override.port | default $port -}}
{{- if and $namespace $port -}}
{{- dict "namespace" $namespace "port" (int $port) | toJson -}}
{{- else -}}
{}
{{- end -}}
{{- end -}}
