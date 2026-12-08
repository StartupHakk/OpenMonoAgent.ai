#!/usr/bin/env bash
# Install to /usr/local/bin/openmono (or anywhere on PATH).
# This script owns all Docker flags — users never need to touch docker run directly.
set -euo pipefail

_om_wrap_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# shellcheck source=../scripts/lib/acp-token.sh
source "$_om_wrap_root/scripts/lib/acp-token.sh"

IMAGE="${OPENMONO_IMAGE:-openmono-agent:latest}"
WORKSPACE="${OPENMONO_WORKSPACE:-$(pwd)}"
CONFIG_DIR="${HOME}/.openmono"

# Ensure config dir and subdirs exist so the mount doesn't create them as
# root inside the container (which causes UnauthorizedAccessException).
mkdir -p "${CONFIG_DIR}" "${CONFIG_DIR}/sessions" "${CONFIG_DIR}/memory" "${CONFIG_DIR}/artifacts"
# The host-bridge config (daemon pair secret + host-exec policy) is shadowed
# below, as in docker-compose.yml. Seed it as {} (0600) when missing so Docker
# does not create an empty file in its place.
if [[ ! -e "${CONFIG_DIR}/host-bridge.json" ]]; then
  ( umask 077; printf '{}\n' > "${CONFIG_DIR}/host-bridge.json" ) 2>/dev/null || true
fi
# Host side: settings.json, trusted-workspaces.json, backends.json and
# backend-secrets.json live in <data-dir>-config/ (~/.openmono-config/, 0700), which agent
# sessions mount read-only as ONE directory: a host-side atomic write (temp file + rename)
# then reaches running sessions, which a single-file bind mount never shows. It sits beside
# ~/.openmono rather than inside it because sessions mount ~/.openmono read-write.
# First run: copy the files there (backup in backups/layout-<UTC>), seed settings and the
# trust store. Every run: keep each legacy name a symlink into it for older tools, and set
# aside (never read) anything that replaced one. Same steps as `config migrate --layout`.
_om_config_layout() {
    local data="${1:-$HOME/.openmono}"
    local cfg="${data%/}-config"
    local names=(settings.json trusted-workspaces.json backends.json backend-secrets.json)
    local stamp migrated=0 n target
    stamp="$(date -u +%Y%m%d%H%M%S)000"
    mkdir -p "$data" || return 1
    if [[ ! -f "$cfg/settings.json" ]]; then
        if [[ -d "$cfg" ]] && ! rmdir "$cfg" 2>/dev/null; then
            echo "openmono: $cfg exists but has no settings.json; move it aside and retry" >&2
            return 1
        fi
        local stage
        stage="$(mktemp -d "${cfg}.tmp-XXXXXX")" || return 1
        chmod 700 "$stage"
        if ! ( umask 077
               mkdir -p "$stage/backups/layout-$stamp" || exit 1
               for n in "${names[@]}"; do
                   if [[ -f "$data/$n" ]]; then
                       cp "$data/$n" "$stage/$n" && cp "$data/$n" "$stage/backups/layout-$stamp/$n" || exit 1
                       chmod 600 "$stage/$n" "$stage/backups/layout-$stamp/$n"
                   fi
               done
               [[ -f "$stage/settings.json" ]] || printf '{}\n' > "$stage/settings.json"
               [[ -f "$stage/trusted-workspaces.json" ]] \
                   || printf '{\n  "version": 1,\n  "workspaces": {}\n}\n' > "$stage/trusted-workspaces.json" ); then
            rm -rf -- "$stage"
            return 1
        fi
        if mv "$stage" "$cfg" 2>/dev/null; then
            migrated=1
            echo "openmono: moved the configuration files to $cfg (backup: backups/layout-$stamp)" >&2
        else
            rm -rf -- "$stage"
            [[ -f "$cfg/settings.json" ]] || return 1
        fi
    fi
    for n in "${names[@]}"; do
        [[ -f "$cfg/$n" ]] || continue
        target="../$(basename "$cfg")/$n"
        [[ -L "$data/$n" && "$(readlink "$data/$n")" == "$target" ]] && continue
        if [[ -d "$data/$n" && ! -L "$data/$n" ]]; then
            echo "openmono: $data/$n is a directory; it is not used (the file lives in $cfg)" >&2
            continue
        fi
        if [[ "$migrated" != 1 && ( -e "$data/$n" || -L "$data/$n" ) ]]; then
            mkdir -p "$cfg/backups" && mkdir -p -m 700 "$cfg/backups/stray-$stamp" || return 1
            mv -f "$data/$n" "$cfg/backups/stray-$stamp/$n" || return 1
            echo "openmono: $data/$n was replaced by another file; it was set aside in $cfg/backups/stray-$stamp and is not used" >&2
        fi
        ln -s "$target" "$data/.$n.lnk-$$" && mv -f "$data/.$n.lnk-$$" "$data/$n" || return 1
    done
}

SETTINGS_DIR="${CONFIG_DIR}-config"
if ! _om_config_layout "${CONFIG_DIR}"; then
  echo "openmono: could not prepare ${SETTINGS_DIR} (read-only settings, trust and backends for agent sessions)" >&2
  exit 1
fi
if [[ "${1:-}" == "config" && "${2:-}" == "migrate" && "${3:-}" == "--layout" && $# -eq 3 ]]; then
  echo "the configuration lives in ${SETTINGS_DIR}"
  exit 0
fi
# Writable preferences (git profiles, context thresholds): reached through the
# read-write data-dir mount, never bind-mounted on its own (a rename-based atomic
# write cannot replace a single-file bind mount).
if [[ ! -e "${CONFIG_DIR}/preferences.json" && ! -L "${CONFIG_DIR}/preferences.json" ]]; then
  ( umask 077; printf '{\n  "version": 1\n}\n' > "${CONFIG_DIR}/preferences.json" ) 2>/dev/null || true
fi

# `openmono config ...` (settings, backends, workspace trust) is a host-side write:
# run the agent binary once in a throwaway container with no network, the workspace
# read-only and the data dir writable, then exit. No tools or model run there.
if [[ "${1:-}" == "config" ]]; then
  CONFIG_TTY=(--interactive)
  [[ -t 0 && -t 1 ]] && CONFIG_TTY+=(--tty)
  exec docker run --rm "${CONFIG_TTY[@]}" --network none \
    --user "$(id -u):$(id -g)" \
    -v "${WORKSPACE}:/workspace:ro" \
    -v "${CONFIG_DIR}:/home/agent/.openmono" \
    -v "${SETTINGS_DIR}:/home/agent/.openmono-config" \
    -v "/dev/null:/home/agent/.openmono/host-bridge.json:ro" \
    -e "HOME=/home/agent" \
    -e "OPENMONO_DATA_DIR=/home/agent/.openmono" \
    -w /workspace \
    "${IMAGE}" "$@"
fi

# settings.json is read-only in the session: move git profiles and context thresholds
# to preferences.json first (host-side one-shot, only while settings.json has them).
if [[ -f "${SETTINGS_DIR}/settings.json" ]] && grep -Eq '"(git|checkpoint_pct|compact_pct)"' "${SETTINGS_DIR}/settings.json"; then
  docker run --rm --network none \
    --user "$(id -u):$(id -g)" \
    -v "${CONFIG_DIR}:/home/agent/.openmono" \
    -v "${SETTINGS_DIR}:/home/agent/.openmono-config" \
    -v "/dev/null:/home/agent/.openmono/host-bridge.json:ro" \
    -e "HOME=/home/agent" \
    -e "OPENMONO_DATA_DIR=/home/agent/.openmono" \
    "${IMAGE}" config migrate --preferences >&2 || true
fi

# Base flags always needed.
# Run as the invoking host user so files the agent creates in the
# bind-mounted workspace and ~/.openmono are owned by the user, not root
# (matches the VS Code extension's --user uid:gid behaviour).
DOCKER_ARGS=(
  --rm
  --interactive
  --tty
  --user "$(id -u):$(id -g)"
  -v "${WORKSPACE}:/workspace"
  -v "${CONFIG_DIR}:/home/agent/.openmono"
  # Host-bridge authority stays host-side: the sandbox can neither read the pair
  # secret (and pair itself without approval) nor rewrite the host-exec policy.
  -v "/dev/null:/home/agent/.openmono/host-bridge.json:ro"
  # Settings, workspace trust, backends and backend keys: one read-only directory in
  # the sandbox (host edits reach running sessions), changed on the host
  # (`openmono config ...` above runs outside the session).
  -v "${SETTINGS_DIR}:/home/agent/.openmono-config:ro"
  -e "HOME=/home/agent"
  -e "OPENMONO_DATA_DIR=/home/agent/.openmono"
  -e "OPENMONO_IN_CONTAINER=1"
  -e "OPENMONO_SETTINGS_READONLY=1"
)

# The shared ACP token from before per-container tokens (~/.openmono/acp.token) is
# no longer used but is left on disk for the user. Hide it from the sandbox the same
# way as host-bridge.json — only when it exists, so Docker never creates it.
if [[ -e "${CONFIG_DIR}/acp.token" ]]; then
  DOCKER_ARGS+=(-v "/dev/null:/home/agent/.openmono/acp.token:ro")
fi

# Docker socket is opt-in only: the default agent must NOT get the host daemon.
# Set OPENMONO_DOCKER_SOCK=1 when the task actually needs docker against the
# host. OPENMONO_NO_DOCKER_SOCK=1 remains supported as an explicit veto.
if [[ "${OPENMONO_DOCKER_SOCK:-0}" == "1" && "${OPENMONO_NO_DOCKER_SOCK:-0}" != "1" && -S /var/run/docker.sock ]]; then
  DOCKER_ARGS+=(-v /var/run/docker.sock:/var/run/docker.sock)
fi

# Git auth passthrough: surface the host's git identity + credentials read-only
# so the agent can commit/push to the user's repo. SSH agent forwarding keeps the
# private key on the host. Opt out with OPENMONO_NO_GIT_AUTH=1.
if [[ "${OPENMONO_NO_GIT_AUTH:-0}" != "1" ]]; then
  [[ -f "${HOME}/.gitconfig" ]] && DOCKER_ARGS+=(-v "${HOME}/.gitconfig:/home/agent/.gitconfig:ro")
  [[ -d "${HOME}/.ssh" ]] && DOCKER_ARGS+=(-v "${HOME}/.ssh:/home/agent/.ssh:ro")
  [[ -f "${HOME}/.git-credentials" ]] && DOCKER_ARGS+=(-v "${HOME}/.git-credentials:/home/agent/.git-credentials:ro")
  # macOS: only Docker Desktop's magic socket bridges the agent into the VM.
  # A raw $SSH_AUTH_SOCK bind only works on Linux; elsewhere fall back to the
  # mounted ~/.ssh key files.
  if [[ "$(uname)" == "Darwin" && -d "/Applications/Docker.app" ]]; then
    DOCKER_ARGS+=(-v "/run/host-services/ssh-auth.sock:/ssh-agent" -e "SSH_AUTH_SOCK=/ssh-agent")
  elif [[ "$(uname)" != "Darwin" && -n "${SSH_AUTH_SOCK:-}" && -S "${SSH_AUTH_SOCK}" ]]; then
    DOCKER_ARGS+=(-v "${SSH_AUTH_SOCK}:/ssh-agent" -e "SSH_AUTH_SOCK=/ssh-agent")
  fi
  # Batch-mode ssh + no HTTPS prompt: fail fast instead of hanging on a
  # credential/passphrase prompt the agent can't answer.
  DOCKER_ARGS+=(-e "GIT_SSH_COMMAND=ssh -o StrictHostKeyChecking=accept-new -o BatchMode=yes")
  DOCKER_ARGS+=(-e "GIT_TERMINAL_PROMPT=0")
  DOCKER_ARGS+=(-e "GIT_CONFIG_COUNT=1" -e "GIT_CONFIG_KEY_0=safe.directory" -e "GIT_CONFIG_VALUE_0=/workspace")
fi

# LLM endpoint: forward host-local inference server into the container.
# host-gateway resolves to the host's LAN IP on Linux; host.docker.internal on Mac.
if [[ "$(uname)" == "Darwin" ]]; then
  DOCKER_ARGS+=(--add-host "host.docker.internal:host-gateway")
else
  DOCKER_ARGS+=(--add-host "host.docker.internal:host-gateway")
fi

# Forward any OPENMONO_* env vars set in the shell
while IFS= read -r var; do
  DOCKER_ARGS+=(-e "${var}")
done < <(env | grep '^OPENMONO_' || true)

# --acp-only: publish the port on loopback and mount this port's token directory
# so a host client can read acp.token. The token is not an environment variable.
# Added after the OPENMONO_* forward so this directory wins over a caller value.
_acp_port=""
if ! _acp_port="$(om_acp_only_port "$@")"; then
  echo "openmono: invalid --acp-port (want a TCP port, 1-65535)" >&2
  exit 1
fi
if [[ -n "$_acp_port" ]]; then
  _acp_out="$(om_acp_docker_args "$_acp_port")" || {
    echo "openmono: could not prepare the ACP token directory for port ${_acp_port}" >&2
    exit 1
  }
  while IFS= read -r _acp_line; do
    [[ -n "$_acp_line" ]] && DOCKER_ARGS+=("$_acp_line")
  done <<< "$_acp_out"
fi

exec docker run "${DOCKER_ARGS[@]}" "${IMAGE}" "$@"
