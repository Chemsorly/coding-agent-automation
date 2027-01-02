#!/usr/bin/env bash
# agent-image-check: checks a built agent image the way a pod runs it. No check prints a secret: the
# key is a canary, and every check is a test -r, a test -w or a comparison.
#
# Usage: agent-image-check.sh <claude|kiro|opencode> <image>
# CONTAINER_ENGINE selects the engine: docker (default) or podman.
set -euo pipefail

TARGET="$1"
IMAGE="$2"
ENGINE="${CONTAINER_ENGINE:-docker}"
NAME="agent-image-check-$$"
FAILED=0

cleanup() { "${ENGINE}" rm -f "${NAME}" >/dev/null 2>&1 || true; }
trap cleanup EXIT

fail() { local message="$1"; echo "::error::${TARGET}: ${message}"; FAILED=1; }
in_container() { local cmd="$1"; "${ENGINE}" exec "${NAME}" sh -c "${cmd}"; }

# How many processes whose environment this user can read hold the variable $1 (the exec'd shell, $$, is skipped).
readable_environ_with() {
  local variable_name="$1"
  in_container "n=0; for f in /proc/[0-9]*/environ; do [ \"\$f\" = \"/proc/\$\$/environ\" ] && continue; [ -r \"\$f\" ] && tr '\\0' '\\n' < \"\$f\" 2>/dev/null | grep -c '^$variable_name=' >/dev/null && n=\$((n+1)); done; echo \$n"
}

# Chat mode with an orchestrator that refuses connections keeps the worker alive without any stub: it
# retries its hub connection for about three minutes (10 attempts, AgentConnectionLifecycle) before it
# gives up. --network none keeps the container off every network.
"${ENGINE}" run -d --name "${NAME}" --network none \
  -e AGENT_API_KEY=image-check-canary \
  -e OTEL_EXPORTER_OTLP_HEADERS=Authorization=image-check-canary \
  -e ORCHESTRATOR_URL=http://127.0.0.1:9 \
  -e AGENT_ID=image-check \
  "${IMAGE}" --mode=chat >/dev/null

# grep -c, not grep -q: with pipefail, grep -q exits at the match and the closed pipe fails the pipeline.
# The worker logs this line once its startup hardening has run. In the OpenCode image the server starts after it.
started=false
for _ in $(seq 1 120); do
  if "${ENGINE}" logs "${NAME}" 2>&1 | grep -c 'Agent Worker starting' >/dev/null; then
    started=true
    break
  fi
  [[ "$("${ENGINE}" inspect -f '{{.State.Running}}' "${NAME}")" = "true" ]] || break
  sleep 1
done
if [[ "${started}" != "true" ]]; then
  "${ENGINE}" logs "${NAME}" 2>&1 | tail -20
  fail "the worker did not start"
  exit 1
fi

# Every image: the app is read-only for the agent user, the workspaces are not.
in_container 'test -w /app' && fail "/app is writable by the agent user"
in_container 'test -w /app/CodingAgent.Agent.dll' && fail "/app/CodingAgent.Agent.dll is writable by the agent user"
in_container 'test -w /app/CodingAgent.Agent.runtimeconfig.json' && fail "the runtime configuration is writable by the agent user"
in_container 'test -w /app/workspaces' || fail "/app/workspaces is not writable by the agent user"
# Both .NET SDKs: the worker runs on 11, repositories on net10.0 still test against the 10 runtime.
for major in 10 11; do
  in_container "dotnet --list-sdks | grep -c '^${major}\\.' >/dev/null" || fail "the .NET ${major} SDK is missing"
  in_container "dotnet --list-runtimes | grep -c '^Microsoft.AspNetCore.App ${major}\\.' >/dev/null" || fail "the ASP.NET Core ${major} runtime is missing"
done
# The java21 and python314 labels: the agent's java and python3 (uv's 3.14, shadowing Ubuntu's 3.14).
in_container "java -version 2>&1 | grep -c 'version \"21\\.' >/dev/null" || fail "java is not JDK 21"
in_container 'mvn -v >/dev/null' || fail "mvn does not run"
in_container "python3 --version | grep -c '^Python 3\\.14\\.' >/dev/null" || fail "python3 is not Python 3.14"
in_container "which python3 | grep -c '.local/bin' >/dev/null" || fail "python3 is not uv-managed (not under .local/bin)"
in_container 'python3 -m pip --version >/dev/null' || fail "python3 has no pip"
in_container 'python3 -m venv /tmp/image-check-venv && rm -rf /tmp/image-check-venv' || fail "python3 cannot create a venv"

case "${TARGET}" in
  opencode)
    # The worker starts the server after "Agent Worker starting": wait for it to report healthy (up to 90 s).
    healthy=false
    for _ in $(seq 1 120); do
      if "${ENGINE}" logs "${NAME}" 2>&1 | grep -c 'OpenCode server is healthy' >/dev/null; then healthy=true; break; fi
      [[ "$("${ENGINE}" inspect -f '{{.State.Running}}' "${NAME}")" = "true" ]] || break
      sleep 1
    done
    if [[ "${healthy}" != "true" ]]; then
      "${ENGINE}" logs "${NAME}" 2>&1 | tail -20
      fail "the OpenCode server did not report healthy"
    fi
    [[ "$(in_container 'cat /proc/1/comm')" = "dotnet" ]] || fail "PID 1 is not dotnet, so the checks below prove nothing"
    in_container 'test -r /proc/1/environ' && fail "/proc/1/environ is readable by the agent user"
    in_container 'test -r /proc/1/mem' && fail "/proc/1/mem is readable by the agent user"
    [[ "$(in_container 'printenv DOTNET_EnableDiagnostics')" = "0" ]] || fail "DOTNET_EnableDiagnostics=0 is not set in the image"
    # Positive control: the server holds the password the worker generated, so the scan below does see it.
    [[ "$(readable_environ_with OPENCODE_SERVER_PASSWORD)" -ge 1 ]] || fail "no readable process holds OPENCODE_SERVER_PASSWORD: the server is not running or is hidden, so the next check proves nothing"
    [[ "$(readable_environ_with AGENT_API_KEY)" = "0" ]] || fail "a process the agent user can read holds AGENT_API_KEY"
    [[ "$(readable_environ_with OTEL_EXPORTER_OTLP_HEADERS)" = "0" ]] || fail "a process the agent user can read holds OTEL_EXPORTER_OTLP_HEADERS"
    ;;
  claude|kiro)
    [[ "$(in_container 'cat /proc/1/comm')" = "dotnet" ]] || fail "PID 1 is not dotnet, so the checks below prove nothing"
    in_container 'test -r /proc/1/environ' && fail "/proc/1/environ is readable by the agent user"
    in_container 'test -r /proc/1/mem' && fail "/proc/1/mem is readable by the agent user"
    [[ "$(in_container 'printenv DOTNET_EnableDiagnostics')" = "0" ]] || fail "DOTNET_EnableDiagnostics=0 is not set in the image"
    [[ "$(in_container 'ls /tmp/dotnet-diagnostic-1-* 2>/dev/null | wc -l')" = "0" ]] || fail "the worker opened a diagnostics socket"
    # The CLI starts from /app, as the provider's own checks do (--version, whoami, doctor).
    if [[ "${TARGET}" = "claude" ]]; then cli=claude; else cli=kiro-cli; fi
    in_container "cd /app && ${cli} --version >/dev/null" || fail "${cli} --version failed with cwd /app"
    ;;
  *)
    fail "unknown target; expected claude, kiro or opencode"
    ;;
esac

# Every image: the worker decodes issue images only with libvips' trusted loaders. It logs this warning right after
# "Agent Worker starting" when the image's libvips is missing or cannot block the others.
"${ENGINE}" logs "${NAME}" 2>&1 | grep -c 'cannot block its untrusted loaders' >/dev/null && fail "libvips cannot block its untrusted image loaders"

if [[ "${FAILED}" = "0" ]]; then echo "${TARGET}: image check passed"; fi
exit "${FAILED}"
