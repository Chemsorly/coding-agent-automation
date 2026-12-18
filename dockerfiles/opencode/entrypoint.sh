#!/bin/sh
# OpenCode agent container entrypoint. Lifecycle: write the OpenCode config, start the log tails
# (with the agent key removed from their environment), then exec the Agent Worker. The worker
# becomes PID 1, hardens itself, and starts the OpenCode server (localhost:4096) as its own child.
set -e

# 1. Write OPENCODE_CONFIG_CONTENT to the config file (if provided)
if [ -n "$OPENCODE_CONFIG_CONTENT" ]; then
    mkdir -p /home/ubuntu/.config/opencode
    printf '%s' "$OPENCODE_CONFIG_CONTENT" > /home/ubuntu/.config/opencode/opencode.json
    echo "Wrote OPENCODE_CONFIG_CONTENT to /home/ubuntu/.config/opencode/opencode.json"
fi

# 2. Tail the OpenCode logs to stdout. The server starts later, so wait for its log directory.
# env -u: these processes outlive this script and run as the agent user, whose tools can read
# /proc/<pid>/environ of every process that is not hardened; they must not hold the agent key.
env -u AGENT_API_KEY -u DOTNET_EnableDiagnostics sh -s <<'TAILS' &
until ls /home/ubuntu/.local/share/opencode/log/*.log >/dev/null 2>&1; do sleep 2; done
tail -F /home/ubuntu/.local/share/opencode/log/*.log 2>/dev/null \
  | grep -v -E 'message="watcher (subscribe|started|stopped)"' \
  | sed 's/^/[opencode] /' &
tail -F /home/ubuntu/.local/share/opencode/log/*.log 2>/dev/null \
  | grep -E '\bERROR\b' \
  | sed 's/^/[opencode:ERROR] /' &
wait
TAILS

# 3. The worker replaces this shell and becomes PID 1; its exit code is the container's.
exec dotnet /app/CodingAgent.Agent.dll "$@"
