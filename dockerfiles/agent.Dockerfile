# =============================================================================
# CodingAgent.Web Agent Dockerfile — one image per agent tool
# Runs the Agent Worker process that executes the full pipeline end-to-end.
# Every image carries every supported tech stack, so one image serves .NET, Java and Python
# repositories, polyglot ones included:
#   .NET 11 and .NET 10 SDKs, JDK 21 + Maven, Python 3.14 (pip, venv, uv), Node.js + npm, git,
#   user-apt. Base: Ubuntu 26.04 (the .NET 11 SDK image).
# Pick the agent tool with --target:
#   claude   — Claude Code CLI
#   kiro     — Kiro CLI
#   opencode — OpenCode server, started by the worker (under tini -s)
# Does NOT include Blazor UI or presentation layer.
# =============================================================================

# Routing labels of the stacks the toolchain stage installs; each target prefixes its agent
# tool. Keep in sync with the toolchain packages and docs/agent-routing.md.
ARG STACK_LABELS=dotnet,dotnet10,dotnet11,java,java21,python,python314

# Stage 1: Build
# --platform=$BUILDPLATFORM: SDK runs natively on the build host (ARM64 in CI, x64 locally).
# Cross-compiles to the target platform via -a $TARGETARCH.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:11.0.101 AS build
ARG TARGETARCH
WORKDIR /src

# Copy solution and project files first for layer caching
# Copy only the project files needed for the Agent and its dependencies (not test projects)
COPY Directory.Build.props ./
COPY Directory.Packages.props ./
COPY src/KiroCliLib/KiroCliLib.csproj src/KiroCliLib/
COPY src/CodingAgent.Pipeline/CodingAgent.Pipeline.csproj src/CodingAgent.Pipeline/
COPY src/CodingAgent.Pipeline.CodeReview/CodingAgent.Pipeline.CodeReview.csproj src/CodingAgent.Pipeline.CodeReview/
COPY src/CodingAgent.Infrastructure.Providers/CodingAgent.Infrastructure.Providers.csproj src/CodingAgent.Infrastructure.Providers/
COPY src/CodingAgent.Orchestration/CodingAgent.Orchestration.csproj src/CodingAgent.Orchestration/
COPY src/CodingAgent.Web/CodingAgent.Web.csproj src/CodingAgent.Web/
COPY src/CodingAgent.Agent/CodingAgent.Agent.csproj src/CodingAgent.Agent/
COPY src/CodingAgent.Agent.KiroCli/CodingAgent.Agent.KiroCli.csproj src/CodingAgent.Agent.KiroCli/
COPY src/CodingAgent.Agent.OpenCode/CodingAgent.Agent.OpenCode.csproj src/CodingAgent.Agent.OpenCode/
COPY src/CodingAgent.Agent.ClaudeCode/CodingAgent.Agent.ClaudeCode.csproj src/CodingAgent.Agent.ClaudeCode/
RUN dotnet restore src/CodingAgent.Agent/CodingAgent.Agent.csproj -a $TARGETARCH

# Copy everything else and publish the Agent project
COPY . .
RUN dotnet publish src/CodingAgent.Agent/CodingAgent.Agent.csproj \
    -c Release -a $TARGETARCH --self-contained false -o /app/publish

# The .NET 10 SDK and runtimes, copied into the toolchain below. Target platform, not the build
# host's: these binaries run in the agent pod.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405 AS dotnet10

# Stage 2: Toolchain shared by every agent tool. Full SDK, not the ASP.NET runtime: the quality
# gates run dotnet build/test, mvn and pytest inside the agent pod.
# Ubuntu 26.04, the only base of the .NET 11 images. Two SDKs side by side: the Agent app runs on
# .NET 11, and repositories that still target net10.0 need the .NET 10 runtime for `dotnet test`.
# A repository without a global.json is built by the newest SDK (11.0); the 10.0 SDK is used only
# when its global.json pins it. The .NET 10 directories are copied next to the 11.0 ones; the
# dotnet muxer and host/fxr stay those of .NET 11, which serve both SDKs. Not Ubuntu's
# dotnet-sdk-10.0 package: it installs to /usr/lib/dotnet, which this muxer does not search.
FROM mcr.microsoft.com/dotnet/sdk:11.0.101 AS toolchain
COPY --from=dotnet10 /usr/share/dotnet/sdk/ /usr/share/dotnet/sdk/
COPY --from=dotnet10 /usr/share/dotnet/sdk-manifests/ /usr/share/dotnet/sdk-manifests/
COPY --from=dotnet10 /usr/share/dotnet/shared/ /usr/share/dotnet/shared/
COPY --from=dotnet10 /usr/share/dotnet/packs/ /usr/share/dotnet/packs/
COPY --from=dotnet10 /usr/share/dotnet/templates/ /usr/share/dotnet/templates/

# Stack toolchains (JDK 21 + Maven; Python below), git, Node.js/npm for MCP servers, tini as
# the init of the OpenCode server, unzip for the Kiro CLI installer, and gpg/gpgv/jq to verify the Claude
# Code release manifest. apt-get upgrade picks up Ubuntu security fixes released after the base
# image was built (the Trivy scan in ci.yml reports them). Ubuntu's python3 (3.14 on 26.04) stays
# for system tools such as node-gyp; the agent's python3 is the uv-managed 3.14 below.
RUN apt-get update && \
    DEBIAN_FRONTEND=noninteractive apt-get upgrade -y && \
    apt-get install -y --no-install-recommends \
        curl \
        ca-certificates \
        git \
        unzip \
        tini \
        gpg \
        gpgv \
        jq \
        nodejs \
        npm \
        libasound2t64 \
        libvips42t64 \
        openjdk-21-jdk-headless \
        maven \
        python3 \
    && rm -rf /var/lib/apt/lists/*

# user-apt lets the agent, which runs as non-root with all capabilities dropped, install Ubuntu
# packages (libraries, command-line tools) at runtime. See dockerfiles/user-apt.sh.
COPY --chmod=755 dockerfiles/user-apt.sh /usr/local/bin/user-apt

# JAVA_HOME varies by architecture — set via a symlink. The JDK package installs to
# java-21-openjdk-amd64 or java-21-openjdk-arm64.
# Reuse the existing ubuntu user (UID 1000) from the base image. It owns its home and the run
# workspaces. /app itself, which holds the published Agent app, stays owned by root: the agent
# may read and run the app, not change it.
RUN JAVA_ARCH=$(dpkg --print-architecture) && \
    ln -sf /usr/lib/jvm/java-21-openjdk-${JAVA_ARCH} /usr/lib/jvm/java-21-openjdk && \
    mkdir -p /home/ubuntu/.local/bin /app/workspaces && \
    chown -R ubuntu:ubuntu /home/ubuntu /app/workspaces
ENV JAVA_HOME=/usr/lib/jvm/java-21-openjdk

# VSTest 18.12.0 (SDK 11.0.100) opens its test-session directory with the x86_64 values of
# O_NOFOLLOW|O_DIRECTORY on every Linux. On arm64 those bits mean O_LARGEFILE|O_DIRECT, the open
# fails with errno 22, and `dotnet test` exits 1 although every test passed, so the quality gate
# fails on the arm64 nodes. Upstream: microsoft/vstest#16657, fixed by microsoft/vstest#16697.
# TODO: remove once the SDK pinned above ships a VSTest release that contains microsoft/vstest#16697.
ENV VSTEST_DISABLE_ARTIFACTS_DIRECTORY_VERIFICATION=1

USER ubuntu
ENV PATH="/home/ubuntu/.local/bin:${PATH}"

# uv for MCP servers (uvx) AND Python package management (pytest, etc.), and Python 3.14 (the
# python314 label): uv-managed for a consistent toolchain; --default puts python, python3 and
# python3.14 into ~/.local/bin, shadowing Ubuntu's system 3.14. The interpreter carries pip and venv.
RUN curl -LsSf --proto '=https' --tlsv1.2 https://astral.sh/uv/install.sh | sh && \
    uv python install 3.14 --default && \
    python3 --version | grep -c '^Python 3\.14\.' >/dev/null && \
    which python3 | grep -c '\.local/bin' >/dev/null

WORKDIR /app

# --- Environment variables ---
# Required: URL of the orchestrator's SignalR hub
ENV ORCHESTRATOR_URL=""
# Optional: Agent identifier (defaults to container hostname if not set)
ENV AGENT_ID=""
# Required: Shared secret for authenticating with the orchestrator
ENV AGENT_API_KEY=""

# =============================================================================
# Target: claude — Claude Code CLI
# =============================================================================
FROM toolchain AS claude
ARG TARGETARCH
ARG STACK_LABELS

# Install the Claude Code CLI (pinned version) as non-root user, verified the way Anthropic
# documents (https://code.claude.com/docs/en/setup#binary-integrity-and-code-signing): the
# release manifest must carry a valid signature from the Claude Code release key, whose
# fingerprint is pinned here, and the binary must match the manifest's SHA256 checksum.
# `claude install` then puts the launcher at ~/.local/bin/claude. The image is the update
# channel: DISABLE_UPDATES blocks the background updater and `claude update` alike. It is set
# after the install because it would also block the `claude install` step.
# ~/.claude/rules holds the pipeline steering the agent writes before each run.
ARG CLAUDE_CODE_VERSION=2.1.296
ARG CLAUDE_CODE_SIGNER_FINGERPRINT=31DDDE24DDFAB679F42D7BD2BAA929FF1A7ECACE
RUN mkdir -p /home/ubuntu/.claude/rules && \
    CLAUDE_PLATFORM="linux-$([ "$TARGETARCH" = "arm64" ] && echo "arm64" || echo "x64")" && \
    CLAUDE_RELEASE="https://downloads.claude.ai/claude-code-releases/${CLAUDE_CODE_VERSION}" && \
    WORK="$(mktemp -d)" && \
    export GNUPGHOME="${WORK}/gnupg" && \
    mkdir -m 700 "${GNUPGHOME}" && \
    curl -fsS --proto '=https' --tlsv1.2 --retry 3 --retry-delay 5 \
        https://downloads.claude.ai/keys/claude-code.asc -o "${WORK}/claude-code.asc" && \
    curl -fsS --proto '=https' --tlsv1.2 --retry 3 --retry-delay 5 \
        "${CLAUDE_RELEASE}/manifest.json" -o "${WORK}/manifest.json" && \
    curl -fsS --proto '=https' --tlsv1.2 --retry 3 --retry-delay 5 \
        "${CLAUDE_RELEASE}/manifest.json.sig" -o "${WORK}/manifest.json.sig" && \
    curl -fsS --proto '=https' --tlsv1.2 --retry 3 --retry-delay 5 \
        "${CLAUDE_RELEASE}/${CLAUDE_PLATFORM}/claude" -o "${WORK}/claude" && \
    gpg --batch --dearmor < "${WORK}/claude-code.asc" > "${WORK}/claude-code.gpg" && \
    gpgv --status-fd 1 --keyring "${WORK}/claude-code.gpg" \
        "${WORK}/manifest.json.sig" "${WORK}/manifest.json" \
        | grep -Eq "^\[GNUPG:\] VALIDSIG (.* )?${CLAUDE_CODE_SIGNER_FINGERPRINT}( |$)" && \
    CLAUDE_SHA256="$(jq -er --arg p "${CLAUDE_PLATFORM}" '.platforms[$p].checksum' \
        "${WORK}/manifest.json")" && \
    echo "${CLAUDE_SHA256}  ${WORK}/claude" | sha256sum --check --status && \
    chmod +x "${WORK}/claude" && \
    "${WORK}/claude" install "${CLAUDE_CODE_VERSION}" && \
    rm -rf "${WORK}" && \
    claude --version
ENV DISABLE_UPDATES=1
ENV DISABLE_AUTOUPDATER=1

# No .NET diagnostics socket in the worker: attaching a profiler needs no ptrace. The worker removes this
# variable at startup, so the processes it starts, such as dotnet test in a target repository, do not get it.
ENV DOTNET_EnableDiagnostics=0

# Predefined agent labels: the agent tool and every stack in the image (overridable at runtime;
# Kubernetes Jobs set them from their job template)
ENV AGENT_LABELS=claude,${STACK_LABELS}
# Credentials arrive per Job from the agent Secret (claude-api-key / claude-oauth-token) as
# AGENT_CLAUDE_API_KEY / AGENT_CLAUDE_OAUTH_TOKEN; outside Kubernetes ANTHROPIC_API_KEY or
# CLAUDE_CODE_OAUTH_TOKEN work too. No credential volume is needed.

# Copy published Agent app (owned by root; read-only for the agent)
COPY --from=build --chown=root:root /app/publish .

# Build args for version tracking — ENV (which persists to runtime) must be set in the runtime
# stage.
ARG BUILD_COMMIT_SHA=local
ENV SERVICE_VERSION=${BUILD_COMMIT_SHA}

ENTRYPOINT ["dotnet", "CodingAgent.Agent.dll"]

# =============================================================================
# Target: kiro — Kiro CLI
# =============================================================================
FROM toolchain AS kiro
ARG TARGETARCH
ARG STACK_LABELS

# Install Kiro CLI as non-root user, with its auto-updates off (the image is the update channel).
# The installer and the settings call create the CLI database, which holds anonymous telemetry
# session credentials and a telemetry client ID. It is deleted in the same layer so no image
# ships it; the CLI recreates it on first use. The setting itself lives in ~/.kiro/settings.
ARG KIRO_CLI_VERSION=2.29.0
RUN mkdir -p /home/ubuntu/.kiro && \
    KIRO_ARCH=$([ "$TARGETARCH" = "arm64" ] && echo "aarch64" || echo "x86_64") && \
    curl --proto '=https' --tlsv1.2 -sSf \
        "https://desktop-release.q.us-east-1.amazonaws.com/${KIRO_CLI_VERSION}/kirocli-${KIRO_ARCH}-linux.zip" \
        -o /tmp/kirocli.zip && \
    unzip /tmp/kirocli.zip -d /tmp/kirocli && \
    /tmp/kirocli/kirocli/install.sh --no-confirm && \
    rm -rf /tmp/kirocli /tmp/kirocli.zip && \
    kiro-cli settings "app.disableAutoupdates" "true" && \
    rm -f /home/ubuntu/.local/share/kiro-cli/data.sqlite3*

# No .NET diagnostics socket in the worker: attaching a profiler needs no ptrace. The worker removes this
# variable at startup, so the processes it starts, such as dotnet test in a target repository, do not get it.
ENV DOTNET_EnableDiagnostics=0

# Predefined agent labels: the agent tool and every stack in the image (overridable at runtime;
# Kubernetes Jobs set them from their job template)
ENV AGENT_LABELS=kiro,${STACK_LABELS}

# Copy published Agent app (owned by root; read-only for the agent)
COPY --from=build --chown=root:root /app/publish .

# Build args for version tracking — ENV (which persists to runtime) must be set in the runtime
# stage.
ARG BUILD_COMMIT_SHA=local
ENV SERVICE_VERSION=${BUILD_COMMIT_SHA}

VOLUME ["/home/ubuntu/.local/share/kiro-cli", "/home/ubuntu/.aws"]

ENTRYPOINT ["dotnet", "CodingAgent.Agent.dll"]

# =============================================================================
# Target: opencode — the worker starts the OpenCode server (localhost:4096) inside the container
# =============================================================================
FROM toolchain AS opencode
ARG TARGETARCH
ARG STACK_LABELS

# Download and install the OpenCode binary as root (pinned version, architecture-aware)
ARG OPENCODE_VERSION=2.5.1
USER root
RUN OC_ARCH=$([ "$TARGETARCH" = "arm64" ] && echo "arm64" || echo "x64") && \
    curl -fsSL --proto '=https' --tlsv1.2 --retry 3 --retry-delay 5 --retry-all-errors \
        "https://github.com/anomalyco/opencode/releases/download/v${OPENCODE_VERSION}/opencode-linux-${OC_ARCH}.tar.gz" \
        -o /tmp/opencode.tar.gz && \
    tar -xzf /tmp/opencode.tar.gz -C /usr/local/bin && \
    chmod +x /usr/local/bin/opencode && \
    rm -f /tmp/opencode.tar.gz && \
    opencode --version

# The entrypoint script stays owned by root: ubuntu (as "other") may read and execute it, not
# write it.
COPY --chmod=755 dockerfiles/opencode/entrypoint.sh /app/entrypoint.sh

# Switch back to the non-root user (UID 1000)
USER ubuntu
RUN mkdir -p /home/ubuntu/.config/opencode /home/ubuntu/.local/share/opencode

# Predefined agent labels: the agent tool and every stack in the image (overridable at runtime;
# Kubernetes Jobs set them from their job template)
ENV AGENT_LABELS=opencode,${STACK_LABELS}

# No .NET diagnostics socket in the worker. The worker removes this variable at startup, so the OpenCode
# server it starts, and the commands OpenCode runs, do not get it.
ENV DOTNET_EnableDiagnostics=0
# The worker starts the OpenCode server itself, after removing the agent key from its environment.
ENV OPENCODE_START_SERVER=true

# LLM API keys — NOT embedded, must be provided at runtime
# ENV ANTHROPIC_API_KEY=
# ENV OPENAI_API_KEY=
# ENV OPENROUTER_API_KEY=

# Copy published Agent app (owned by root; read-only for the agent)
COPY --from=build --chown=root:root /app/publish .

# Build args for version tracking — ENV (which persists to runtime) must be set in the runtime
# stage.
ARG BUILD_COMMIT_SHA=local
ENV SERVICE_VERSION=${BUILD_COMMIT_SHA}

# Do NOT expose port 4096 — OpenCode server is container-internal only (localhost:4096)

# The entrypoint script ends in exec, so the Agent Worker is PID 1, as in the claude and kiro images. tini is
# not PID 1: it would keep the container's environment, agent key included, readable in /proc/1/environ.
# The worker runs the OpenCode server under tini -s, which reaps what the server's tools orphan.
ENTRYPOINT ["/app/entrypoint.sh"]
