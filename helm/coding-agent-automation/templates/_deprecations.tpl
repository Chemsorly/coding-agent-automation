{{- define "coding-agent-automation.deprecations" -}}
{{- if and (not .Values.api.enabled) (empty .Values.api.baseUrl) }}
  {{- fail "api.baseUrl must be set when api.enabled is false. The web service will compute an in-cluster URL pointing to a non-existent service, causing runtime failures on first HTTP call. Set api.baseUrl to the URL of an externally deployed Pipeline API, or enable api.enabled to deploy it in this release." }}
{{- end }}
{{- if hasKey (.Values.database | default dict) "enabled" }}
  {{- fail "database.enabled is no longer supported. PostgreSQL is required. Set database.host and database.auth.existingSecret, then remove database.enabled from your values." }}
{{- end }}
{{- if eq (toString (.Values.database | default dict).migrateOnStartup) "false" }}
  {{- fail "database.migrateOnStartup is removed. The Pipeline API always applies pending migrations when it starts. Remove database.migrateOnStartup from your values." }}
{{- end }}
{{- if hasKey (.Values.workDistribution | default dict) "mode" }}
  {{- fail "workDistribution.mode is removed. Only Kubernetes mode is supported. Remove workDistribution.mode from your values." }}
{{- end }}
{{- if .Values.agents }}
  {{- fail "agents[] is removed. Define agent pod specs in jobTemplates[] instead. See NOTES.txt for the migration." }}
{{- end }}
{{- if .Values.orchestrator }}
  {{- fail "The legacy orchestrator block is removed. Rename orchestrator: to web: in your values." }}
{{- end }}
{{- if (.Values.otel | default dict).orchestratorServiceName }}
  {{- fail "otel.orchestratorServiceName is removed. Rename it to otel.webServiceName in your values." }}
{{- end }}
{{- if hasKey (.Values.web | default dict) "persistence" }}
  {{- fail "web.persistence is removed. Configuration now lives in PostgreSQL. Remove it from your values." }}
{{- end }}
{{- $redis := (.Values.signalr | default dict).redis | default dict }}
{{- if and (gt (int (.Values.api.replicas | default 1)) 1) (empty $redis.connectionString) }}
  {{- fail "api.replicas is greater than 1 but signalr.redis.connectionString is empty. Without a Redis backplane the API's AgentRegistryService and OrchestratorRunService keep agent/run state in-memory per pod, so SignalR hub messages cannot be routed across replicas (split-brain state, dropped agent events). Spec 048 Phase 2 makes the API a hard dependency of the Web UI, so a multi-replica API MUST share state via Redis. Set signalr.redis.connectionString to a Redis connection string, or set api.replicas: 1 for a single-replica (in-memory) deployment." }}
{{- end }}
{{- range $component := list "web" "api" }}
  {{- $delay := (index $.Values $component).env.readinessDrainDelaySeconds }}
  {{- if gt (int $delay) 35 }}
    {{- fail (printf "%s.env.readinessDrainDelaySeconds is %v, but 35 is the maximum: the host stops 40 seconds after SIGTERM, whatever terminationGracePeriodSeconds says, and needs the last 5 seconds to shut down." $component $delay) }}
  {{- end }}
{{- end }}
{{- end -}}
